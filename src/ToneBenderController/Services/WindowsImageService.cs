using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ToneBenderController.Models;

namespace ToneBenderController.Services;

public class WindowsImageService : IWindowsImageService
{
    public async Task<char> MountIsoAsync(string isoPath)
    {
        if (!File.Exists(isoPath))
            throw new FileNotFoundException("ISO file not found.", isoPath);

        // Mount ISO and get drive letter via PowerShell
        string psCommand = $"(Mount-DiskImage -ImagePath '{isoPath.Replace("'", "''")}' -PassThru | Get-Volume).DriveLetter";

        var (exitCode, stdout, stderr) = await RunProcessAsync(
            "powershell.exe",
            $"-NoProfile -Command \"{psCommand}\"",
            timeoutMs: 30_000);

        if (exitCode != 0)
            throw new InvalidOperationException(
                $"Failed to mount ISO (exit code {exitCode}):\n{stderr}");

        string letter = stdout.Trim();
        if (letter.Length == 1 && char.IsLetter(letter[0]))
            return letter[0];

        throw new InvalidOperationException(
            $"Unexpected drive letter from Mount-DiskImage: \"{stdout.Trim()}\"");
    }

    public async Task UnmountIsoAsync(string isoPath)
    {
        // Best-effort unmount — swallow all exceptions
        try
        {
            string psCommand = $"Dismount-DiskImage -ImagePath '{isoPath.Replace("'", "''")}'";
            await RunProcessAsync(
                "powershell.exe",
                $"-NoProfile -Command \"{psCommand}\"",
                timeoutMs: 15_000);
        }
        catch
        {
            // Intentionally swallowed
        }
    }

    public async Task<List<WimEdition>> GetWimEditionsAsync(string wimFilePath)
    {
        if (!File.Exists(wimFilePath))
            throw new FileNotFoundException("WIM/ESD file not found.", wimFilePath);

        var (exitCode, stdout, _) = await RunProcessAsync(
            "dism.exe",
            $"/Get-WimInfo /WimFile:\"{wimFilePath}\"",
            timeoutMs: 60_000);

        if (exitCode != 0)
            throw new InvalidOperationException(
                $"DISM /Get-WimInfo failed (exit code {exitCode}):\n{stdout}");

        return ParseWimInfo(stdout);
    }

    public async Task ExportEditionAsync(
        string sourceWimPath, int sourceIndex, string destinationWimPath,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        // Ensure destination directory exists
        string? destDir = Path.GetDirectoryName(destinationWimPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        await RunDismWithProgressAsync(
            $"/Export-Image /SourceImageFile:\"{sourceWimPath}\" " +
            $"/SourceIndex:{sourceIndex} " +
            $"/DestinationImageFile:\"{destinationWimPath}\" " +
            $"/Compress:max",
            "/Export-Image", progress, ct);
    }

    public async Task SplitImageAsync(
        string wimPath, string swmPath, int fileSizeMB,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(wimPath))
            throw new FileNotFoundException("WIM file not found.", wimPath);

        await RunDismWithProgressAsync(
            $"/Split-Image /ImageFile:\"{wimPath}\" " +
            $"/SWMFile:\"{swmPath}\" /FileSize:{fileSizeMB}",
            "/Split-Image", progress, ct);
    }

    /// <summary>Run DISM, reporting "[ 58.3% ]"-style stdout progress as 0-100.</summary>
    private static async Task RunDismWithProgressAsync(
        string arguments, string operationName,
        IProgress<int>? progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dism.exe",
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start dism.exe.");

        // Read stdout line-by-line for progress parsing
        // NOTE: Do NOT use EndOfStream — it is a synchronous blocking property
        // that freezes the UI thread when DISM output is infrequent (e.g. USB writes).
        int lastReported = -1;
        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync()) != null)
        {
            ct.ThrowIfCancellationRequested();

            // Parse progress: "[ 58.3% ]" or "[==== 58.3% ====]"
            var match = Regex.Match(line, @"\[\s*=*\s*(\d+[\.,]\d+)\s*%\s*=*\s*\]");
            if (match.Success)
            {
                string numStr = match.Groups[1].Value.Replace(',', '.');
                if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                {
                    int percent = (int)pct;
                    if (percent != lastReported)
                    {
                        lastReported = percent;
                        progress?.Report(percent);
                    }
                }
            }
        }

        // Wait for exit with cancellation support
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"DISM {operationName} failed (exit code {process.ExitCode}).");

        progress?.Report(100);
    }

    public async Task InjectDriversIntoWimAsync(
        string wimPath, string driverPath,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(wimPath))
            throw new FileNotFoundException("WIM file not found.", wimPath);
        if (!Directory.Exists(driverPath))
            throw new DirectoryNotFoundException($"Driver directory not found: {driverPath}");

        // Create temporary mount directory on LOCAL disk (not next to WIM —
        // DISM /Mount-Wim requires a local NTFS path; fails on USB/removable media).
        string mountDir = Path.Combine(
            Path.GetTempPath(),
            "_drvmount_" + Path.GetRandomFileName());
        Directory.CreateDirectory(mountDir);

        try
        {
            // Clean up any stale DISM mounts before proceeding
            await RunProcessAsync("dism.exe", "/Cleanup-Wim", timeoutMs: 30_000);

            // Mount WIM (index 1 — exported WIM always has a single index)
            progress?.Report("Mounting WIM for driver injection...");
            ct.ThrowIfCancellationRequested();

            var (mountExit, mountOut, mountErr) = await RunProcessAsync(
                "dism.exe",
                $"/Mount-Wim /WimFile:\"{wimPath}\" /Index:1 /MountDir:\"{mountDir}\"",
                timeoutMs: 120_000);

            if (mountExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Mount-Wim failed (exit code {mountExit}):\n{mountOut}\n{mountErr}");

            // Inject drivers
            progress?.Report("Injecting OEM drivers...");
            ct.ThrowIfCancellationRequested();

            var (drvExit, drvOut, drvErr) = await RunProcessAsync(
                "dism.exe",
                $"/Image:\"{mountDir}\" /Add-Driver /Driver:\"{driverPath}\" /Recurse",
                timeoutMs: 300_000);

            if (drvExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Add-Driver failed (exit code {drvExit}):\n{drvOut}\n{drvErr}");

            // Unmount with commit
            progress?.Report("Unmounting WIM (commit)...");
            ct.ThrowIfCancellationRequested();

            var (unmountExit, unmountOut, unmountErr) = await RunProcessAsync(
                "dism.exe",
                $"/Unmount-Wim /MountDir:\"{mountDir}\" /Commit",
                timeoutMs: 600_000);

            if (unmountExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Unmount-Wim failed (exit code {unmountExit}):\n{unmountOut}\n{unmountErr}");

            progress?.Report("Driver injection complete.");
        }
        catch
        {
            // Best-effort discard unmount on failure
            try
            {
                await RunProcessAsync(
                    "dism.exe",
                    $"/Unmount-Wim /MountDir:\"{mountDir}\" /Discard",
                    timeoutMs: 60_000);
            }
            catch { /* swallow */ }

            throw;
        }
        finally
        {
            // Clean up temp mount directory
            try { if (Directory.Exists(mountDir)) Directory.Delete(mountDir, true); }
            catch { /* swallow */ }
        }
    }

    public async Task<PeDriverInjectionResult> InjectPeDriversIntoWimAsync(
        string wimPath, string driverPath, bool filterForPe, int imageIndex = 1,
        string? salvageLogDir = null,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(wimPath))
            throw new FileNotFoundException("WIM file not found.", wimPath);
        if (!Directory.Exists(driverPath))
            throw new DirectoryNotFoundException($"Driver directory not found: {driverPath}");

        var allInfs = Directory.GetFiles(driverPath, "*.inf", SearchOption.AllDirectories);
        if (allInfs.Length == 0)
            throw new InvalidOperationException($"No .inf files found under: {driverPath}");

        // ── Classify (before mounting — no point mounting for an empty set) ──
        var targets = new List<string>();
        int filteredOut = 0;
        if (filterForPe)
        {
            foreach (var inf in allInfs)
            {
                if (PeDriverFilter.GetExclusionReason(inf) is null)
                    targets.Add(inf);
                else
                    filteredOut++;
            }
            progress?.Report($"Driver filter: {targets.Count}/{allInfs.Length} INFs kept for WinPE.");
        }
        else
        {
            targets.AddRange(allInfs);
        }

        if (targets.Count == 0)
        {
            progress?.Report("No WinPE-relevant drivers found — nothing to inject.");
            return new PeDriverInjectionResult
            {
                Total = allInfs.Length,
                FilteredOut = filteredOut,
                Attempted = 0,
                Injected = 0
            };
        }

        // Temporary mount directory on LOCAL disk (DISM requires local NTFS).
        string mountDir = Path.Combine(
            Path.GetTempPath(),
            "_drvmount_" + Path.GetRandomFileName());
        Directory.CreateDirectory(mountDir);

        try
        {
            await RunProcessAsync("dism.exe", "/Cleanup-Wim", timeoutMs: 30_000);

            progress?.Report($"Mounting WIM (index {imageIndex}) for driver injection...");
            ct.ThrowIfCancellationRequested();

            var (mountExit, mountOut, mountErr) = await RunProcessAsync(
                "dism.exe",
                $"/Mount-Wim /WimFile:\"{wimPath}\" /Index:{imageIndex} /MountDir:\"{mountDir}\"",
                timeoutMs: 120_000);

            if (mountExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Mount-Wim failed (exit code {mountExit}):\n{mountOut}\n{mountErr}");

            // ── Inject per INF (continue on failure) ──
            var failedInfs = new List<string>();
            int injected = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string infName = Path.GetFileName(targets[i]);
                progress?.Report($"[{i + 1}/{targets.Count}] Adding driver (index {imageIndex}): {infName}");

                var (drvExit, _, _) = await RunProcessAsync(
                    "dism.exe",
                    $"/Image:\"{mountDir}\" /Add-Driver /Driver:\"{targets[i]}\"",
                    timeoutMs: 300_000);

                if (drvExit != 0)
                    failedInfs.Add(infName);
                else
                    injected++;
            }

            // ── Salvage DISM logs before unmount deletes setupapi.offline.log ──
            string? salvaged = null;
            if (failedInfs.Count > 0 && !string.IsNullOrEmpty(salvageLogDir))
            {
                try
                {
                    Directory.CreateDirectory(salvageLogDir);
                    string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

                    string setupApiLog = Path.Combine(mountDir, "Windows", "inf", "setupapi.offline.log");
                    if (File.Exists(setupApiLog))
                        File.Copy(setupApiLog,
                            Path.Combine(salvageLogDir, $"setupapi.offline_{stamp}.log"), overwrite: true);

                    string dismLog = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "Logs", "DISM", "dism.log");
                    if (File.Exists(dismLog))
                        File.Copy(dismLog,
                            Path.Combine(salvageLogDir, $"dism_{stamp}.log"), overwrite: true);

                    salvaged = salvageLogDir;
                    progress?.Report($"DISM logs saved to: {salvageLogDir}");
                }
                catch { /* salvage is best-effort */ }
            }

            if (injected == 0)
                throw new InvalidOperationException(
                    $"All driver INFs failed to inject ({failedInfs.Count} failures)." +
                    (salvaged is not null ? $"\nLogs: {salvaged}" : ""));

            // ── Unmount with commit ──
            progress?.Report("Unmounting WIM (commit)...");
            ct.ThrowIfCancellationRequested();

            var (unmountExit, unmountOut, unmountErr) = await RunProcessAsync(
                "dism.exe",
                $"/Unmount-Wim /MountDir:\"{mountDir}\" /Commit",
                timeoutMs: 600_000);

            if (unmountExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Unmount-Wim failed (exit code {unmountExit}):\n{unmountOut}\n{unmountErr}");

            progress?.Report("Driver injection complete.");

            return new PeDriverInjectionResult
            {
                Total = allInfs.Length,
                FilteredOut = filteredOut,
                Attempted = targets.Count,
                Injected = injected,
                FailedInfs = failedInfs,
                SalvagedLogDir = salvaged
            };
        }
        catch
        {
            // Best-effort discard unmount on failure
            try
            {
                await RunProcessAsync(
                    "dism.exe",
                    $"/Unmount-Wim /MountDir:\"{mountDir}\" /Discard",
                    timeoutMs: 60_000);
            }
            catch { /* swallow */ }

            throw;
        }
        finally
        {
            try { if (Directory.Exists(mountDir)) Directory.Delete(mountDir, true); }
            catch { /* swallow */ }
        }
    }

    public async Task CustomizeWimAsync(
        string wimPath, string? unattendXml, string? setupCompleteCmd,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(wimPath))
            throw new FileNotFoundException("WIM file not found.", wimPath);

        string mountDir = Path.Combine(
            Path.GetTempPath(),
            "_custmount_" + Path.GetRandomFileName());
        Directory.CreateDirectory(mountDir);

        try
        {
            await RunProcessAsync("dism.exe", "/Cleanup-Wim", timeoutMs: 30_000);

            progress?.Report("Mounting WIM for customization...");
            ct.ThrowIfCancellationRequested();

            var (mountExit, mountOut, mountErr) = await RunProcessAsync(
                "dism.exe",
                $"/Mount-Wim /WimFile:\"{wimPath}\" /Index:1 /MountDir:\"{mountDir}\"",
                timeoutMs: 120_000);

            if (mountExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Mount-Wim failed (exit code {mountExit}):\n{mountOut}\n{mountErr}");

            // ── Unattend.xml ──
            if (unattendXml is not null)
            {
                progress?.Report("Injecting unattend.xml...");
                ct.ThrowIfCancellationRequested();

                string pantherDir = Path.Combine(mountDir, "Windows", "Panther");
                Directory.CreateDirectory(pantherDir);
                await File.WriteAllTextAsync(
                    Path.Combine(pantherDir, "unattend.xml"),
                    unattendXml,
                    System.Text.Encoding.UTF8,
                    ct);
            }

            // ── SetupComplete.cmd ──
            if (setupCompleteCmd is not null)
            {
                progress?.Report("Injecting SetupComplete.cmd...");
                ct.ThrowIfCancellationRequested();

                string scriptsDir = Path.Combine(mountDir, "Windows", "Setup", "Scripts");
                Directory.CreateDirectory(scriptsDir);
                await File.WriteAllTextAsync(
                    Path.Combine(scriptsDir, "SetupComplete.cmd"),
                    setupCompleteCmd,
                    System.Text.Encoding.Default, // CMD files use system default encoding (Shift-JIS on Japanese Windows)
                    ct);
            }

            // ── Unmount with commit ──
            progress?.Report("Unmounting WIM (commit)...");
            ct.ThrowIfCancellationRequested();

            var (unmountExit, unmountOut, unmountErr) = await RunProcessAsync(
                "dism.exe",
                $"/Unmount-Wim /MountDir:\"{mountDir}\" /Commit",
                timeoutMs: 600_000);

            if (unmountExit != 0)
                throw new InvalidOperationException(
                    $"DISM /Unmount-Wim failed (exit code {unmountExit}):\n{unmountOut}\n{unmountErr}");

            progress?.Report("WIM customization complete.");
        }
        catch
        {
            try
            {
                await RunProcessAsync(
                    "dism.exe",
                    $"/Unmount-Wim /MountDir:\"{mountDir}\" /Discard",
                    timeoutMs: 60_000);
            }
            catch { /* swallow */ }

            throw;
        }
        finally
        {
            try { if (Directory.Exists(mountDir)) Directory.Delete(mountDir, true); }
            catch { /* swallow */ }
        }
    }

    // ── Private helpers ──────────────────────────────────────────

    private static List<WimEdition> ParseWimInfo(string output)
    {
        var editions = new List<WimEdition>();
        WimEdition? current = null;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();

            // Match both English and Japanese DISM output
            if (TryMatchField(line, "Index", "インデックス", out string? indexVal))
            {
                if (int.TryParse(indexVal, out int idx))
                {
                    current = new WimEdition { Index = idx };
                    editions.Add(current);
                }
            }
            else if (current != null && TryMatchField(line, "Name", "名前", out string? nameVal))
            {
                current.Name = nameVal!;
            }
            else if (current != null && TryMatchField(line, "Description", "説明", out string? descVal))
            {
                current.Description = descVal!;
            }
            else if (current != null && TryMatchField(line, "Size", "サイズ", out string? sizeVal))
            {
                current.SizeBytes = ParseSizeString(sizeVal!);
            }
        }

        return editions;
    }

    private static bool TryMatchField(string line, string enKey, string jaKey, out string? value)
    {
        // Format: "Key : Value" or "Key：Value"
        foreach (string key in new[] { enKey, jaKey })
        {
            string prefix1 = key + " : ";
            string prefix2 = key + "：";
            string prefix3 = key + ": ";

            if (line.StartsWith(prefix1, StringComparison.OrdinalIgnoreCase))
            {
                value = line[prefix1.Length..].Trim();
                return true;
            }
            if (line.StartsWith(prefix2, StringComparison.OrdinalIgnoreCase))
            {
                value = line[prefix2.Length..].Trim();
                return true;
            }
            if (line.StartsWith(prefix3, StringComparison.OrdinalIgnoreCase))
            {
                value = line[prefix3.Length..].Trim();
                return true;
            }
        }

        value = null;
        return false;
    }

    private static long ParseSizeString(string sizeStr)
    {
        // DISM outputs size like "4,123,456,789 bytes" or "4.123.456.789 バイト"
        // Remove all non-digit characters except for the number
        string digits = Regex.Replace(sizeStr, @"[^\d]", "");
        return long.TryParse(digits, out long bytes) ? bytes : 0;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName, string arguments, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {fileName}.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var exitTask = process.WaitForExitAsync();

        if (await Task.WhenAny(exitTask, Task.Delay(timeoutMs)) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            return (-1, "", $"{fileName} timed out after {timeoutMs / 1000} seconds.");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr);
    }
}
