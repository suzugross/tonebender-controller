using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using ToneBenderController.Models;

namespace ToneBenderController.Services;

public class DiskService : IDiskService
{
    public async Task<List<UsbDriveInfo>> GetUsbDrivesAsync()
    {
        return await Task.Run(() =>
        {
            var results = new List<UsbDriveInfo>();

            using var searcher = new ManagementObjectSearcher(
                "SELECT Index, Model, Size, InterfaceType, PNPDeviceID, MediaType FROM Win32_DiskDrive");

            foreach (ManagementObject disk in searcher.Get())
            {
                int diskNumber = Convert.ToInt32(disk["Index"]);

                // System disk protection: skip disk 0
                if (diskNumber == 0) continue;

                string interfaceType = (disk["InterfaceType"]?.ToString() ?? "").ToLowerInvariant();
                string pnpDeviceId = (disk["PNPDeviceID"]?.ToString() ?? "").ToLowerInvariant();
                string mediaType = (disk["MediaType"]?.ToString() ?? "").ToLowerInvariant();

                // USB detection: bus type, PnP device ID, or external media type
                // USB flash drives: InterfaceType=USB or PNPDeviceID contains USBSTOR
                // USB portable SSDs: InterfaceType=SCSI (USB-NVMe bridge) but MediaType=External
                bool isBusUsb = interfaceType == "usb" || interfaceType == "sd";
                bool isPnpUsb = pnpDeviceId.Contains("usbstor") || pnpDeviceId.Contains("usb\\");
                bool isExternal = mediaType.Contains("external");

                if (!isBusUsb && !isPnpUsb && !isExternal) continue;

                long sizeBytes = 0;
                if (disk["Size"] != null)
                    long.TryParse(disk["Size"].ToString(), out sizeBytes);

                if (sizeBytes <= 0) continue;

                results.Add(new UsbDriveInfo
                {
                    DiskNumber = diskNumber,
                    FriendlyName = disk["Model"]?.ToString() ?? "Unknown USB Drive",
                    SizeBytes = sizeBytes,
                    IsFixedDisk = mediaType.Contains("fixed") || mediaType.Contains("external"),
                    PnpDeviceId = disk["PNPDeviceID"]?.ToString() ?? "",
                    ProtectionReason = GetProtectionReason(diskNumber)
                });
            }

            return results;
        });
    }

    public async Task<bool> IsUefiFirmwareAsync()
    {
        return await Task.Run(() =>
        {
            // Primary: GetFirmwareType API (Windows 8+)
            try
            {
                GetFirmwareType(out var firmwareType);
                return firmwareType == FirmwareType.Uefi;
            }
            catch
            {
                // Fallback: registry check
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(
                        @"System\CurrentControlSet\Control\SecureBoot\State");
                    return key != null;
                }
                catch
                {
                    return true; // Default to UEFI on modern hardware
                }
            }
        });
    }

    public async Task<UsbPartitionResult> PartitionDriveAsync(
        UsbDriveInfo drive, UsbPartitionConfig config, IProgress<string>? progress = null)
    {
        int diskNumber = drive.DiskNumber;
        bool isFixedDisk = drive.IsFixedDisk;

        // Safety: refuse disk 0
        if (diskNumber == 0)
            throw new InvalidOperationException("Cannot partition system disk (Disk 0).");

        // FAT32 native format limit: Windows cannot format FAT32 volumes > 32 GB.
        if (config.IncludeWinInst && config.WinInstSizeMB is < 512 or > 32768)
            throw new ArgumentOutOfRangeException(nameof(config),
                "WININST size must be between 512 and 32768 MB (FAT32 format limit).");

        // Safety: re-read the hardware right before erasing. The caller's entry may be
        // stale — disk numbers are reused, so a swapped drive can sit at the same number.
        var current = (await GetUsbDrivesAsync()).FirstOrDefault(d => d.IsSameDevice(drive))
            ?? throw new InvalidOperationException(
                $"{drive} is no longer connected or was replaced by another drive. Please refresh.");
        if (current.IsProtected)
            throw new InvalidOperationException(
                $"{current} is protected ({current.ProtectionReason}) and will not be erased.\n\n" +
                UsbProtection.ReleaseHint);

        progress?.Report("Finding available drive letters...");
        var usedLetters = new HashSet<char>(
            DriveInfo.GetDrives().Select(d => d.Name[0]));

        char winPeLetter = FindAvailableLetter(['P', 'S', 'T', 'U'], usedLetters);
        usedLetters.Add(winPeLetter);
        char? winInstLetter = null;
        if (config.IncludeWinInst)
        {
            winInstLetter = FindAvailableLetter(['Q', 'V', 'W', 'X'], usedLetters);
            usedLetters.Add(winInstLetter.Value);
        }
        char dataLetter = FindAvailableLetter(['R', 'Y', 'Z', 'N'], usedLetters);

        // Disable automount to prevent Windows from locking partitions during format
        await RunDiskpartCommandAsync("automount disable");
        try
        {
            progress?.Report("Partitioning USB drive...");

            if (isFixedDisk)
            {
                // Fixed disks (portable SSDs): diskpart format often fails due to
                // sector size issues. Use diskpart only for partitioning + letter assignment,
                // then format via PowerShell Format-Volume which handles 4Kn/512e properly.
                string script = BuildPartitionScriptNoFormat(diskNumber, config,
                    winPeLetter, winInstLetter, dataLetter);

                var (exitCode, output) = await RunDiskpartScriptAsync(script);
                if (exitCode != 0 || HasDiskpartError(output))
                {
                    return new UsbPartitionResult
                    {
                        Success = false,
                        ErrorMessage = $"Partitioning failed:\n{output}"
                    };
                }

                // Format via PowerShell (handles 4Kn SSDs correctly)
                progress?.Report("Formatting WINPE (FAT32)...");
                await FormatVolumeAsync(winPeLetter, "FAT32", "WINPE");

                if (winInstLetter is not null)
                {
                    progress?.Report("Formatting WININST (FAT32)...");
                    await FormatVolumeAsync(winInstLetter.Value, "FAT32", "WININST");
                }

                progress?.Report("Formatting DATA (NTFS)...");
                await FormatVolumeAsync(dataLetter, "NTFS", "DATA");
            }
            else
            {
                // Removable disks (USB flash): diskpart format works fine.
                string script = BuildPartitionScript(diskNumber, config,
                    winPeLetter, winInstLetter, dataLetter);

                var (exitCode, output) = await RunDiskpartScriptAsync(script);
                if (exitCode != 0 || HasDiskpartError(output))
                {
                    return new UsbPartitionResult
                    {
                        Success = false,
                        ErrorMessage = $"Partitioning failed:\n{output}"
                    };
                }

                // Best-effort: set WINPE partition as active for Legacy BIOS/CSM boot.
                try
                {
                    await RunDiskpartScriptAsync(
                        $"select disk {diskNumber}\r\nselect partition 1\r\nactive\r\nexit\r\n");
                }
                catch { /* swallow — UEFI doesn't need active flag */ }
            }
        }
        finally
        {
            await RunDiskpartCommandAsync("automount enable");
        }

        // ── Create template directories ──
        progress?.Report("Creating directory structure...");
        await Task.Delay(2000); // Let Windows detect the new partitions
        CreateTemplateDirectories(dataLetter);

        progress?.Report("USB drive ready.");

        return new UsbPartitionResult
        {
            Success = true,
            WinPeLetter = winPeLetter,
            WinInstLetter = winInstLetter,
            DataLetter = dataLetter
        };
    }

    // ── Private helpers ──────────────────────────────────────────

    /// <summary>Inspect every volume on the disk, including those without a drive letter.</summary>
    private static string? GetProtectionReason(int diskNumber)
    {
        try
        {
            foreach (string root in GetVolumeRoots(diskNumber))
            {
                if (UsbProtection.InspectVolume(root) is { } reason)
                    return reason;
            }
            return null;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            return "contents could not be verified"; // fail closed
        }
    }

    private static HashSet<string> GetVolumeRoots(int diskNumber)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Storage API: also reports volume GUID paths for partitions without a letter.
        using var searcher = new ManagementObjectSearcher(
            @"root\Microsoft\Windows\Storage",
            $"SELECT AccessPaths FROM MSFT_Partition WHERE DiskNumber = {diskNumber}");
        foreach (ManagementObject partition in searcher.Get())
        {
            if (partition["AccessPaths"] is not string[] { Length: > 0 } paths) continue;
            roots.Add(paths.FirstOrDefault(p => p.StartsWith(@"\\?\Volume")) ?? paths[0]);
        }

        // Lettered volumes via Win32, in case the Storage API does not list the partition.
        foreach (var (letter, _) in GetLetteredVolumes(diskNumber))
            roots.Add($@"{letter}:\");

        return roots;
    }

    private static List<(char Letter, string Label)> GetLetteredVolumes(int diskNumber)
    {
        var volumes = new List<(char, string)>();

        using var partSearcher = new ManagementObjectSearcher(
            $"SELECT DeviceID FROM Win32_DiskPartition WHERE DiskIndex = {diskNumber}");

        foreach (ManagementObject partition in partSearcher.Get())
        {
            string deviceId = partition["DeviceID"]?.ToString() ?? "";
            if (deviceId.Length == 0) continue;

            using var logicalSearcher = new ManagementObjectSearcher(
                $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{deviceId}'}} " +
                "WHERE AssocClass = Win32_LogicalDiskToPartition");

            foreach (ManagementObject logical in logicalSearcher.Get())
            {
                string name = logical["Name"]?.ToString() ?? "";   // e.g. "Q:"
                if (name.Length >= 1)
                    volumes.Add((name[0], logical["VolumeName"]?.ToString() ?? ""));
            }
        }

        return volumes;
    }

    private static bool HasDiskpartError(string output)
    {
        return output.Contains("Virtual Disk Service error", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("The request could not be performed", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("仮想ディスク サービス エラー") ||
               output.Contains("要求を実行できませんでした");
    }

    private static async Task RunDiskpartCommandAsync(string command)
    {
        await RunDiskpartScriptAsync(command + "\r\nexit\r\n");
    }

    private static async Task<(int ExitCode, string Output)> RunDiskpartScriptAsync(string script)
    {
        string tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, script);

            var psi = new ProcessStartInfo
            {
                FileName = "diskpart",
                Arguments = $"/s \"{tempFile}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi)!;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var exitTask = process.WaitForExitAsync();

            // Timeout: 120 seconds
            if (await Task.WhenAny(exitTask, Task.Delay(120_000)) != exitTask)
            {
                process.Kill();
                return (-1, "diskpart timed out after 120 seconds.");
            }

            string stdout = await stdoutTask;
            return (process.ExitCode, stdout);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    private static string BuildPartitionScript(
        int diskNumber, UsbPartitionConfig config,
        char winPeLetter, char? winInstLetter, char dataLetter)
    {
        // Removable media (USB flash): MBR, auto-initialized by "create partition".
        // diskpart format works reliably on removable media.
        // Partition order: WINPE → [WININST] → DATA (WINPE stays partition 1 = active).
        var lines = new List<string>
        {
            $"select disk {diskNumber}",
            "attributes disk clear readonly noerr",
            "clean",
            $"create partition primary size={config.WinPeSizeMB}",
            "format quick fs=fat32 label=WINPE",
            $"assign letter={winPeLetter}",
        };

        if (winInstLetter is not null)
        {
            lines.Add($"create partition primary size={config.WinInstSizeMB}");
            lines.Add("format quick fs=fat32 label=WININST");
            lines.Add($"assign letter={winInstLetter}");
        }

        lines.AddRange(
        [
            "create partition primary",
            "format quick fs=ntfs label=DATA",
            $"assign letter={dataLetter}",
            "exit",
            ""
        ]);

        return string.Join("\r\n", lines);
    }

    private static string BuildPartitionScriptNoFormat(
        int diskNumber, UsbPartitionConfig config,
        char winPeLetter, char? winInstLetter, char dataLetter)
    {
        // Fixed media (portable SSD): GPT + create/assign only (no format).
        // Format is handled separately via PowerShell Format-Volume.
        var lines = new List<string>
        {
            $"select disk {diskNumber}",
            "attributes disk clear readonly noerr",
            "clean",
            "convert gpt",
            $"create partition primary size={config.WinPeSizeMB}",
            $"assign letter={winPeLetter}",
        };

        if (winInstLetter is not null)
        {
            lines.Add($"create partition primary size={config.WinInstSizeMB}");
            lines.Add($"assign letter={winInstLetter}");
        }

        lines.AddRange(
        [
            "create partition primary",
            $"assign letter={dataLetter}",
            "exit",
            ""
        ]);

        return string.Join("\r\n", lines);
    }

    private static async Task FormatVolumeAsync(char driveLetter, string fileSystem, string label)
    {
        string psCommand = $"Format-Volume -DriveLetter {driveLetter} -FileSystem {fileSystem} -NewFileSystemLabel '{label}' -Force -Confirm:$false";

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -Command \"{psCommand}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start powershell.exe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var exitTask = process.WaitForExitAsync();

        if (await Task.WhenAny(exitTask, Task.Delay(120_000)) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"Format-Volume {driveLetter}: timed out.");
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Format-Volume {driveLetter}: failed (exit code {process.ExitCode}):\n{stdout}\n{stderr}");
    }

    private static char FindAvailableLetter(char[] candidates, HashSet<char> usedLetters)
    {
        foreach (char c in candidates)
        {
            if (!usedLetters.Contains(c))
                return c;
        }

        // Fallback: search from Z downward
        for (char c = 'Z'; c >= 'D'; c--)
        {
            if (!usedLetters.Contains(c))
                return c;
        }

        throw new InvalidOperationException("No available drive letters.");
    }

    private static void CreateTemplateDirectories(char dataLetter)
    {
        string root = $"{dataLetter}:\\";

        // First: mark the drive so this tool never erases it again.
        UsbProtection.WriteMarker(root);

        // Create [IMAGE] directory — ToneBender scans for this
        string imageDir = Path.Combine(root, "[IMAGE]");
        Directory.CreateDirectory(imageDir);

        // Create default capture-config.json
        string configPath = Path.Combine(root, "capture-config.json");
        var defaultConfig = new
        {
            captureFormat = "ffu",
            wimCompression = "fast",
            outputDir = "[IMAGE]",
            powerPlan = "high-performance",
            postCapture = "shutdown"
        };
        string json = JsonSerializer.Serialize(defaultConfig,
            new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(configPath, json);
    }

    public Task<bool> DeployWinPeAsync(
        string mediaSourceDir, char winPeDriveLetter, IProgress<string>? progress = null)
        => DeployDirectoryAsync(mediaSourceDir, winPeDriveLetter, progress);

    public async Task<bool> DeployDirectoryAsync(
        string sourceDir, char destDriveLetter, IProgress<string>? progress = null)
    {
        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException(
                $"Source directory not found: {sourceDir}");

        progress?.Report($"Deploying to {destDriveLetter}:\\...");

        // Note: destination must NOT be wrapped in quotes — "P:\" causes \"
        // to be parsed as an escaped quote, breaking the entire argument list.
        var (exitCode, stdout) = await RunRobocopyAsync(
            $"\"{sourceDir}\" {destDriveLetter}:\\ /MIR /NP /R:3 /W:2");

        // robocopy exit codes: 0-7 = success, >=8 = error
        if (exitCode >= 8)
        {
            progress?.Report($"Deploy failed (robocopy exit code {exitCode}).");
            throw new InvalidOperationException(
                $"robocopy failed (exit code {exitCode}):\n{stdout}");
        }

        progress?.Report($"Deployed to {destDriveLetter}:\\.");
        return true;
    }

    public async Task CopyDriveContentsAsync(
        char sourceDriveLetter, string destinationDir, IProgress<string>? progress = null)
    {
        Directory.CreateDirectory(destinationDir);

        progress?.Report($"Copying {sourceDriveLetter}:\\ to {destinationDir}...");

        // Source is a bare drive root (no quotes — same escaping issue as above).
        // /A-:RSH strips read-only/system/hidden attributes so staged ISO files
        // (read-only by nature) can be modified and deleted afterwards.
        var (exitCode, stdout) = await RunRobocopyAsync(
            $"{sourceDriveLetter}:\\ \"{destinationDir}\" /E /A-:RSH /NP /R:3 /W:2");

        if (exitCode >= 8)
            throw new InvalidOperationException(
                $"robocopy failed (exit code {exitCode}):\n{stdout}");

        progress?.Report("Copy complete.");
    }

    private static async Task<(int ExitCode, string Stdout)> RunRobocopyAsync(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "robocopy",
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start robocopy.");

        string stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        return (process.ExitCode, stdout);
    }

    public async Task<char?> FindVolumeLetterAsync(int diskNumber, string volumeLabel)
    {
        return await Task.Run(() =>
        {
            foreach (var (letter, label) in GetLetteredVolumes(diskNumber))
            {
                if (string.Equals(label, volumeLabel, StringComparison.OrdinalIgnoreCase))
                    return (char?)letter;
            }

            return (char?)null;
        });
    }

    public async Task EnsureVolumeOnDriveAsync(UsbDriveInfo drive, char driveLetter, string volumeLabel)
    {
        bool connected = (await GetUsbDrivesAsync()).Any(d => d.IsSameDevice(drive));
        char? letter = connected ? await FindVolumeLetterAsync(drive.DiskNumber, volumeLabel) : null;

        if (letter != driveLetter)
            throw new InvalidOperationException(
                $"{volumeLabel} ({driveLetter}:) is no longer on {drive}. " +
                "The drive was disconnected or replaced — nothing was copied.");
    }

    // ── P/Invoke ─────────────────────────────────────────────────

    private enum FirmwareType
    {
        Unknown = 0,
        Bios = 1,
        Uefi = 2,
        Max = 3
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFirmwareType(out FirmwareType firmwareType);
}
