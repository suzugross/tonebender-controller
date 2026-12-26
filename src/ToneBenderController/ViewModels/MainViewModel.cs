using System.ComponentModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ToneBenderController.Models;
using ToneBenderController.Services;

namespace ToneBenderController.ViewModels;

/// <summary>
/// Tab navigation and build execution management.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly WinPeBuildViewModel _winPeVm;
    private readonly ToneBenderConfigViewModel _configVm;
    private readonly ImagePrepViewModel _imagePrepVm;
    private readonly InstallerDeployViewModel _installerDeployVm;
    private readonly IDiskService _diskService;
    private readonly IPowerShellService _psService;
    private readonly IWindowsImageService _imageService;

    [ObservableProperty]
    private object _currentPage;

    [ObservableProperty]
    private string _statusText = "Ready";

    [ObservableProperty]
    private string _executeButtonText = "Execute";

    public MainViewModel(
        WinPeBuildViewModel winPeVm,
        ToneBenderConfigViewModel configVm,
        ImagePrepViewModel imagePrepVm,
        InstallerDeployViewModel installerDeployVm,
        IDiskService diskService,
        IPowerShellService psService,
        IWindowsImageService imageService)
    {
        _winPeVm = winPeVm;
        _configVm = configVm;
        _imagePrepVm = imagePrepVm;
        _installerDeployVm = installerDeployVm;
        _diskService = diskService;
        _psService = psService;
        _imageService = imageService;

        _currentPage = _winPeVm;

        _winPeVm.PropertyChanged += OnChildVmPropertyChanged;
        _imagePrepVm.PropertyChanged += OnChildVmPropertyChanged;
        _installerDeployVm.PropertyChanged += OnChildVmPropertyChanged;
    }

    private void OnChildVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WinPeBuildViewModel.IsBuilding)
                           or nameof(WinPeBuildViewModel.Mode)
                           or nameof(ImagePrepViewModel.IsExporting)
                           or nameof(InstallerDeployViewModel.IsDeploying))
            UpdateExecuteButtonText();
    }

    partial void OnCurrentPageChanged(object? oldValue, object newValue)
    {
        UpdateExecuteButtonText();

        // Unmount ISO when navigating away from Image Prep
        if (oldValue is ImagePrepViewModel && _imagePrepVm.IsMounted)
            _ = _imagePrepVm.UnmountAsync();
    }

    private void UpdateExecuteButtonText()
    {
        ExecuteButtonText = CurrentPage switch
        {
            WinPeBuildViewModel { IsBuilding: true } => "Cancel",
            WinPeBuildViewModel vm => vm.Mode switch
            {
                BuildMode.Full          => "Execute Pipeline",
                BuildMode.PartitionOnly => "Partition USB",
                BuildMode.BuildOnly     => "Build PE",
                BuildMode.DriverOnly    => "Apply Drivers",
                _                       => "Execute"
            },
            ToneBenderConfigViewModel => "Save Config",
            ImagePrepViewModel { IsExporting: true } => "Cancel",
            ImagePrepViewModel { IsExporting: false } => "Export WIM",
            InstallerDeployViewModel { IsDeploying: true } => "Cancel",
            InstallerDeployViewModel { IsDeploying: false } => "Deploy Installer",
            _ => "Execute"
        };
    }

    [RelayCommand]
    private void Navigate(string? page)
    {
        CurrentPage = page switch
        {
            "WinPeBuild"       => _winPeVm,
            "ToneBenderConfig" => _configVm,
            "ImagePrep"        => _imagePrepVm,
            "InstallerDeploy"  => _installerDeployVm,
            _                  => CurrentPage
        };
    }

    [RelayCommand]
    private async Task ExecuteAsync()
    {
        switch (CurrentPage)
        {
            case WinPeBuildViewModel winPeVm:
                await DispatchWinPeAsync(winPeVm);
                break;
            case ToneBenderConfigViewModel configVm:
                await ExecuteConfigSaveAsync(configVm);
                break;
            case ImagePrepViewModel imagePrepVm:
                await ExecuteImagePrepAsync(imagePrepVm);
                break;
            case InstallerDeployViewModel installerVm:
                await ExecuteInstallerDeployAsync(installerVm);
                break;
        }
    }

    private async Task DispatchWinPeAsync(WinPeBuildViewModel vm)
    {
        if (vm.IsBuilding)
        {
            vm.CancelBuild();
            StatusText = "Cancelling...";
            return;
        }

        switch (vm.Mode)
        {
            case BuildMode.Full:
                await RunFullPipelineAsync(vm);
                break;
            case BuildMode.PartitionOnly:
                await RunPartitionOnlyAsync(vm);
                break;
            case BuildMode.BuildOnly:
                await RunBuildOnlyAsync(vm);
                break;
            case BuildMode.DriverOnly:
                await RunDriverOnlyAsync(vm);
                break;
        }
    }

    private async Task ExecuteConfigSaveAsync(ToneBenderConfigViewModel configVm)
    {
        if (string.IsNullOrEmpty(configVm.ConfigFilePath))
        {
            StatusText = "No image selected. Use Browse to select an image file.";
            return;
        }

        try
        {
            await configVm.SaveConfigAsync();
            StatusText = $"Config saved: {configVm.ConfigFilePath}";
            MessageBox.Show(
                $"Config saved successfully.\n\n{configVm.ConfigFilePath}",
                "Save Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText = "Failed to save config.";
            MessageBox.Show(
                ex.Message,
                "Save Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task ExecuteImagePrepAsync(ImagePrepViewModel imagePrepVm)
    {
        if (imagePrepVm.IsExporting)
        {
            imagePrepVm.CancelExport();
            StatusText = "Cancelling export...";
            return;
        }

        if (imagePrepVm.SelectedEdition is null)
        {
            StatusText = "No edition selected. Load editions from an ISO first.";
            return;
        }

        if (string.IsNullOrEmpty(imagePrepVm.OutputDirectory))
        {
            StatusText = "No output directory selected.";
            return;
        }

        StatusText = "Exporting WIM...";
        bool ok = await imagePrepVm.ExportAsync();
        StatusText = imagePrepVm.StatusText;

        if (ok)
            MessageBox.Show(
                $"WIM export completed successfully.\n\n{imagePrepVm.StatusText}",
                "Export Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
    }

    public async Task CleanupAsync()
    {
        if (_imagePrepVm.IsMounted)
            await _imagePrepVm.UnmountAsync();
    }

    // ─────────────────────────────────────────────────────────────────
    // Mode handlers
    // ─────────────────────────────────────────────────────────────────

    private async Task RunFullPipelineAsync(WinPeBuildViewModel vm)
    {
        // ── Validation ──
        if (vm.SelectedDrive == null)
        {
            StatusText = "No USB drive selected.";
            return;
        }

        if (vm.SelectedProfile is null)
        {
            StatusText = "No build profile selected.";
            return;
        }

        var targetDrive = vm.SelectedDrive;
        if (!await ValidatePartitionTargetAsync(targetDrive)) return;

        if (!ValidateWinInstSize(vm)) return;

        long requiredBytes = ((long)vm.WinPeSizeMB
            + (vm.IncludeWinInst ? vm.WinInstSizeMB : 0) + 1024) * 1024 * 1024;
        if (targetDrive.SizeBytes < requiredBytes)
        {
            StatusText = $"Drive too small. Need at least {requiredBytes / (1024 * 1024 * 1024)} GB.";
            return;
        }

        string profileName = vm.SelectedProfile;
        var profile = vm.CurrentProfile;
        if (profile == null)
        {
            StatusText = "No WinPE build profile loaded. Check Profiles directory.";
            return;
        }

        string workDir = Path.IsPathRooted(profile.WorkDir)
            ? profile.WorkDir
            : Path.Combine(_psService.ScriptDir, profile.WorkDir);
        string mediaDir = Path.Combine(workDir, "media");

        var result = MessageBox.Show(
            $"WARNING: All data on Disk {targetDrive.DiskNumber} " +
            $"({targetDrive.FriendlyName}, {targetDrive.DisplaySize}) " +
            $"will be permanently erased.\n\n" +
            $"Pipeline:\n" +
            $"  1. Partition USB drive\n" +
            $"  2. Build WinPE (profile: {profileName})\n" +
            $"  3. Deploy WinPE to USB\n\n" +
            $"Partition layout:\n" +
            $"  WINPE (FAT32): {vm.WinPeSizeMB} MB\n" +
            WinInstLayoutLine(vm) +
            $"  DATA (NTFS): Remaining space\n\n" +
            $"Continue?",
            "Confirm USB Pipeline",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var config = new UsbPartitionConfig
        {
            WinPeSizeMB = vm.WinPeSizeMB,
            IncludeWinInst = vm.IncludeWinInst,
            WinInstSizeMB = vm.WinInstSizeMB,
            DataUsesRemainingSpace = true
        };

        var progress = new Progress<string>(msg => StatusText = msg);

        try
        {
            // ── Phase 1: Partition USB ──
            StatusText = "[1/3] Partitioning USB drive...";
            var partResult = await _diskService.PartitionDriveAsync(
                targetDrive, config, progress);

            if (!partResult.Success)
            {
                StatusText = "[1/3] Partitioning failed.";
                MessageBox.Show(
                    partResult.ErrorMessage ?? "Unknown error",
                    "Partitioning Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            // ── Phase 2: Build WinPE ──
            StatusText = "[2/3] Building WinPE...";
            bool buildOk = await vm.RunBuildAsync();

            if (!buildOk)
            {
                StatusText = "[2/3] WinPE build failed.";
                MessageBox.Show(
                    vm.BuildStatus,
                    "WinPE Build Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            if (!Directory.Exists(mediaDir))
            {
                StatusText = "[2/3] Build completed but media directory not found.";
                MessageBox.Show(
                    $"Expected media directory not found:\n{mediaDir}",
                    "Deploy Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            // ── Phase 3: Deploy WinPE to USB ──
            StatusText = "[3/3] Deploying WinPE to USB...";
            await _diskService.EnsureVolumeOnDriveAsync(
                targetDrive, partResult.WinPeLetter, "WINPE");
            await _diskService.DeployWinPeAsync(
                mediaDir, partResult.WinPeLetter, progress);

            string completeMsg = $"WINPE={partResult.WinPeLetter}:, " +
                (partResult.WinInstLetter is not null ? $"WININST={partResult.WinInstLetter}:, " : "") +
                $"DATA={partResult.DataLetter}:";
            StatusText = $"Pipeline complete! {completeMsg}";
            MessageBox.Show(
                $"USB pipeline completed successfully.\n\n{completeMsg}",
                "Pipeline Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText = "Pipeline error.";
            MessageBox.Show(
                ex.Message,
                "Pipeline Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            // The drive is protected from here on — reflect that in the list.
            await vm.RefreshDrivesCommand.ExecuteAsync(null);
        }
    }

    private async Task RunPartitionOnlyAsync(WinPeBuildViewModel vm)
    {
        if (vm.SelectedDrive == null)
        {
            StatusText = "No USB drive selected.";
            return;
        }

        var targetDrive = vm.SelectedDrive;
        if (!await ValidatePartitionTargetAsync(targetDrive)) return;

        if (!ValidateWinInstSize(vm)) return;

        long requiredBytes = ((long)vm.WinPeSizeMB
            + (vm.IncludeWinInst ? vm.WinInstSizeMB : 0) + 1024) * 1024 * 1024;
        if (targetDrive.SizeBytes < requiredBytes)
        {
            StatusText = $"Drive too small. Need at least {requiredBytes / (1024 * 1024 * 1024)} GB.";
            return;
        }

        var result = MessageBox.Show(
            $"WARNING: All data on Disk {targetDrive.DiskNumber} " +
            $"({targetDrive.FriendlyName}, {targetDrive.DisplaySize}) " +
            $"will be permanently erased.\n\n" +
            $"Partition layout:\n" +
            $"  WINPE (FAT32): {vm.WinPeSizeMB} MB\n" +
            WinInstLayoutLine(vm) +
            $"  DATA (NTFS): Remaining space\n\n" +
            $"DATA will be initialized with [IMAGE]\\ and capture-config.json.\n\n" +
            $"Continue?",
            "Confirm USB Partition",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var config = new UsbPartitionConfig
        {
            WinPeSizeMB = vm.WinPeSizeMB,
            IncludeWinInst = vm.IncludeWinInst,
            WinInstSizeMB = vm.WinInstSizeMB,
            DataUsesRemainingSpace = true
        };

        var progress = new Progress<string>(msg => StatusText = msg);

        try
        {
            StatusText = "Partitioning USB drive...";
            var partResult = await _diskService.PartitionDriveAsync(
                targetDrive, config, progress);

            if (!partResult.Success)
            {
                StatusText = "Partitioning failed.";
                MessageBox.Show(
                    partResult.ErrorMessage ?? "Unknown error",
                    "Partitioning Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            string completeMsg = $"WINPE={partResult.WinPeLetter}:, " +
                (partResult.WinInstLetter is not null ? $"WININST={partResult.WinInstLetter}:, " : "") +
                $"DATA={partResult.DataLetter}:";
            StatusText = $"Partitioning complete. {completeMsg}";
            MessageBox.Show(
                $"USB partitioning completed successfully.\n\n{completeMsg}",
                "Partition Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText = "Partitioning error.";
            MessageBox.Show(
                ex.Message,
                "Partitioning Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            // The drive is protected from here on — reflect that in the list.
            await vm.RefreshDrivesCommand.ExecuteAsync(null);
        }
    }

    private async Task RunBuildOnlyAsync(WinPeBuildViewModel vm)
    {
        if (vm.SelectedProfile is null)
        {
            StatusText = "No build profile selected.";
            return;
        }

        if (string.IsNullOrEmpty(vm.BuildOutputDirectory))
        {
            StatusText = "No build output directory selected.";
            return;
        }

        string outDir = Path.GetFullPath(vm.BuildOutputDirectory);

        // Safety: refuse drive roots — the engine recreates the workspace via
        // Remove-Item -Recurse -Force which would wipe an entire drive.
        if (string.Equals(Path.GetPathRoot(outDir), outDir, StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "Drive root cannot be used as build output. Pick a subfolder.";
            MessageBox.Show(
                $"The build output directory cannot be a drive root ({outDir}).\n\n" +
                $"Pick a subfolder — the engine clears this directory before building.",
                "Invalid Output Directory",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        string outDirName = new DirectoryInfo(outDir).Name;
        string parentDir = Directory.GetParent(outDir)?.FullName ?? outDir;
        string isoPath = Path.Combine(parentDir, $"{outDirName}.iso");

        string isoLine = vm.BuildGenerateIso ? $"  ISO: {isoPath}\n" : "  ISO: (skipped)\n";
        string driverLine = string.IsNullOrEmpty(vm.DriverDirectory)
            ? "  Drivers: (none)\n"
            : $"  Drivers: {vm.DriverDirectory}\n";

        var result = MessageBox.Show(
            $"Build PE workspace into:\n  {outDir}\n\n" +
            $"WARNING: Existing contents of this directory will be DELETED.\n\n" +
            $"Profile: {vm.SelectedProfile}\n" +
            driverLine +
            isoLine +
            $"\nContinue?",
            "Confirm Build PE",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var overrides = new BuildOverrides
        {
            WorkDir = outDir,
            IsoPath = isoPath,
            GenerateIso = vm.BuildGenerateIso
        };

        StatusText = "Building PE...";
        bool ok = await vm.RunBuildAsync(overrides);

        if (!ok)
        {
            StatusText = "Build failed.";
            MessageBox.Show(
                vm.BuildStatus,
                "Build Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        StatusText = $"Build complete. Workspace at {outDir}";
        string isoMsg = vm.BuildGenerateIso ? $"\n\nISO: {isoPath}" : "";
        MessageBox.Show(
            $"PE build completed successfully.\n\nWorkspace: {outDir}{isoMsg}",
            "Build Complete",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async Task RunDriverOnlyAsync(WinPeBuildViewModel vm)
    {
        if (string.IsNullOrEmpty(vm.WorkspacePath))
        {
            StatusText = "No workspace selected.";
            return;
        }

        if (string.IsNullOrEmpty(vm.DriverDirectory))
        {
            StatusText = "No driver directory selected.";
            return;
        }

        string bootWim = Path.Combine(vm.WorkspacePath, "media", "sources", "boot.wim");
        if (!File.Exists(bootWim))
        {
            StatusText = "boot.wim not found in workspace.";
            MessageBox.Show(
                $"Expected file not found:\n{bootWim}\n\n" +
                $"The selected directory must be a copype workspace " +
                $"(produced by Build-only mode or the full pipeline).",
                "Invalid Workspace",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        string workspaceName = new DirectoryInfo(vm.WorkspacePath).Name;
        string parentDir = Directory.GetParent(vm.WorkspacePath)?.FullName ?? vm.WorkspacePath;
        string isoPath = Path.Combine(parentDir, $"{workspaceName}.iso");
        string isoLine = vm.DriverRegenerateIso
            ? $"  ISO will be regenerated at: {isoPath}\n"
            : "  ISO: (not regenerated)\n";

        string filterLine = vm.FilterDriversForPe
            ? "  Filter:    WinPE-relevant classes only\n"
            : "  Filter:    (off — all drivers)\n";

        var result = MessageBox.Show(
            $"Apply OEM drivers to existing PE:\n" +
            $"  Workspace: {vm.WorkspacePath}\n" +
            $"  boot.wim:  {bootWim}\n" +
            $"  Drivers:   {vm.DriverDirectory}\n" +
            filterLine +
            isoLine +
            $"\nContinue?",
            "Confirm Driver Injection",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var ct = vm.BeginExternalOperation();
        try
        {
            vm.ReportExternalProgress("Injecting OEM drivers into boot.wim...", "info", 10);
            StatusText = "Injecting OEM drivers...";

            var driverProgress = new Progress<string>(msg =>
            {
                StatusText = msg;
                vm.ReportExternalProgress(msg, "info");
            });

            var injection = await _imageService.InjectPeDriversIntoWimAsync(
                bootWim, vm.DriverDirectory, vm.FilterDriversForPe,
                imageIndex: 1,
                salvageLogDir: Path.Combine(vm.WorkspacePath, "logs"),
                driverProgress, ct);

            string summary = $"Drivers: {injection.Injected}/{injection.Attempted} added";
            if (injection.FilteredOut > 0)
                summary += $", {injection.FilteredOut} filtered out";
            if (injection.Failed > 0)
            {
                summary += $", {injection.Failed} failed: {string.Join(", ", injection.FailedInfs)}";
                vm.ReportExternalProgress(summary, "warn", 60);
                if (injection.SalvagedLogDir is not null)
                    vm.ReportExternalProgress($"DISM logs saved to: {injection.SalvagedLogDir}", "warn");
            }
            else
            {
                vm.ReportExternalProgress(summary, "success", 60);
            }

            if (vm.DriverRegenerateIso)
            {
                vm.ReportExternalProgress("Regenerating ISO...", "info", 70);
                StatusText = "Regenerating ISO...";

                var psProgress = new Progress<BuildProgress>(bp =>
                {
                    StatusText = $"[{bp.Step}/{bp.Total}] {bp.Message}";
                    vm.ReportExternalProgress(bp.Message, bp.Status);
                });

                await _psService.RunRegenerateIsoAsync(
                    vm.WorkspacePath, isoPath, psProgress, ct);

                vm.ReportExternalProgress($"ISO regenerated: {isoPath}", "success", 100);
            }
            else
            {
                vm.ReportExternalProgress("Done.", "success", 100);
            }

            StatusText = vm.DriverRegenerateIso
                ? $"Drivers applied. ISO: {isoPath}"
                : "Drivers applied.";

            string isoMsg = vm.DriverRegenerateIso ? $"\n\nISO: {isoPath}" : "";
            if (injection.Failed > 0)
            {
                MessageBox.Show(
                    $"Drivers applied to boot.wim with partial failures.\n\n{summary}\n\n" +
                    $"DISM logs: {injection.SalvagedLogDir ?? "(not saved)"}{isoMsg}",
                    "Driver Injection Complete (with warnings)",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(
                    $"OEM drivers applied to boot.wim successfully.\n\n{summary}{isoMsg}",
                    "Driver Injection Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Driver injection cancelled.";
            vm.ReportExternalProgress("Cancelled.", "warn");
        }
        catch (Exception ex)
        {
            StatusText = "Driver injection error.";
            vm.ReportExternalProgress($"Error: {ex.Message}", "error");
            MessageBox.Show(
                ex.Message,
                "Driver Injection Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            vm.EndExternalOperation();
        }
    }

    private async Task ExecuteInstallerDeployAsync(InstallerDeployViewModel vm)
    {
        if (vm.IsDeploying)
        {
            vm.CancelDeploy();
            StatusText = "Cancelling...";
            return;
        }

        // ── Validation ──
        if (vm.SelectedDrive == null)
        {
            StatusText = "No USB drive selected.";
            return;
        }

        if (string.IsNullOrEmpty(vm.InstallerIsoPath) || !File.Exists(vm.InstallerIsoPath))
        {
            StatusText = "Installer ISO not found.";
            return;
        }

        if (string.IsNullOrEmpty(vm.StagingDirectory))
        {
            StatusText = "No staging directory selected.";
            return;
        }

        string staging = Path.GetFullPath(vm.StagingDirectory);

        // Safety: refuse drive roots — staging is cleared with a recursive delete.
        if (string.Equals(Path.GetPathRoot(staging), staging, StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "Drive root cannot be used as staging. Pick a subfolder.";
            MessageBox.Show(
                $"The staging directory cannot be a drive root ({staging}).\n\n" +
                $"Pick a subfolder — this directory is cleared before staging.",
                "Invalid Staging Directory",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        // DISM mount and WIM rewrites need a local NTFS volume.
        var stagingDrive = new DriveInfo(Path.GetPathRoot(staging)!);
        if (!string.Equals(stagingDrive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            StatusText = $"Staging volume must be NTFS (found {stagingDrive.DriveFormat}).";
            return;
        }

        // Peak usage ≈ ISO contents + a second copy of install.wim during split.
        long isoSize = new FileInfo(vm.InstallerIsoPath).Length;
        if (stagingDrive.AvailableFreeSpace < isoSize * 2)
        {
            StatusText = $"Not enough space on {stagingDrive.Name} — need about " +
                         $"{isoSize * 2 / (1024 * 1024 * 1024)} GB free for staging.";
            return;
        }

        var targetDrive = vm.SelectedDrive;
        var currentDrives = await _diskService.GetUsbDrivesAsync();
        if (!currentDrives.Any(d => d.IsSameDevice(targetDrive)))
        {
            StatusText = "Selected drive was disconnected or replaced. Please refresh.";
            return;
        }

        char? winInstLetter = await _diskService.FindVolumeLetterAsync(
            targetDrive.DiskNumber, "WININST");
        if (winInstLetter is null)
        {
            StatusText = "No WININST partition found on the selected drive.";
            MessageBox.Show(
                $"No WININST volume was found on Disk {targetDrive.DiskNumber}.\n\n" +
                $"Create it first on the WinPE USB Builder tab — run \"Partition USB only\" " +
                $"(or the full pipeline) with the WININST (FAT32) option enabled.",
                "WININST Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        // install.wim edition selection: empty list = never loaded = all editions.
        var selectedEditionIndexes = vm.InstallWimEditions.Count > 0
            ? vm.InstallWimEditions.Where(e => e.IsSelected).Select(e => e.Index).ToHashSet()
            : null;

        if (!string.IsNullOrEmpty(vm.DriverDirectory) && vm.InjectDriversIntoInstallWim
            && selectedEditionIndexes is { Count: 0 })
        {
            StatusText = "No install.wim editions selected for driver injection.";
            return;
        }

        string editionLabel = selectedEditionIndexes is null
            ? "all editions"
            : $"index {string.Join(", ", selectedEditionIndexes.OrderBy(i => i))}";

        string driverLine = string.IsNullOrEmpty(vm.DriverDirectory)
            ? "  Drivers:  (none)\n"
            : $"  Drivers:  {vm.DriverDirectory} -> boot.wim index 1+2 " +
              $"({(vm.FilterDriversForPe ? "WinPE-relevant classes only" : "all classes")})\n" +
              (vm.InjectDriversIntoInstallWim
                  ? $"            + install.wim {editionLabel} (strict, no filter)\n"
                  : "");

        var result = MessageBox.Show(
            $"Deploy Windows installer to WININST ({winInstLetter}:) on " +
            $"Disk {targetDrive.DiskNumber} ({targetDrive.FriendlyName}):\n" +
            $"  ISO:      {vm.InstallerIsoPath}\n" +
            $"  Staging:  {staging}\n" +
            driverLine +
            $"  install.wim over 4 GB is split into .swm files.\n\n" +
            $"WARNING: existing contents of {winInstLetter}:\\ and the staging " +
            $"folder will be replaced.\n\n" +
            $"Continue?",
            "Confirm Installer Deploy",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var ct = vm.BeginExternalOperation();
        bool isoMounted = false;
        try
        {
            var progress = new Progress<string>(msg =>
            {
                StatusText = msg;
                vm.ReportExternalProgress(msg, "info");
            });

            // ── Mount ISO ──
            vm.ReportExternalProgress("Mounting installer ISO...", "info", 2);
            char isoLetter = await _imageService.MountIsoAsync(vm.InstallerIsoPath);
            isoMounted = true;

            // ── Stage ISO contents locally ──
            vm.ReportExternalProgress($"Staging installer files to {staging}...", "info", 5);
            await Task.Run(() =>
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, true);
            }, ct);
            await _diskService.CopyDriveContentsAsync(isoLetter, staging, progress);
            ct.ThrowIfCancellationRequested();

            string sourcesDir = Path.Combine(staging, "sources");
            string bootWim = Path.Combine(sourcesDir, "boot.wim");
            if (!File.Exists(bootWim))
                throw new InvalidOperationException(
                    $"boot.wim not found in the ISO ({bootWim}) — not a Windows installer ISO?");

            // ── Inject drivers into boot.wim index 1 (WinPE) + 2 (Setup) ──
            var summaries = new List<string>();
            if (!string.IsNullOrEmpty(vm.DriverDirectory))
            {
                foreach (int index in new[] { 1, 2 })
                {
                    vm.ReportExternalProgress(
                        $"Injecting drivers into boot.wim (index {index})...", "info",
                        index == 1 ? 25 : 40);

                    var injection = await _imageService.InjectPeDriversIntoWimAsync(
                        bootWim, vm.DriverDirectory, vm.FilterDriversForPe,
                        imageIndex: index,
                        salvageLogDir: Path.Combine(staging, "logs"),
                        progress, ct);

                    string summary = $"boot.wim index {index}: " +
                        $"{injection.Injected}/{injection.Attempted} added";
                    if (injection.FilteredOut > 0)
                        summary += $", {injection.FilteredOut} filtered out";
                    if (injection.Failed > 0)
                    {
                        summary += $", {injection.Failed} failed: " +
                                   string.Join(", ", injection.FailedInfs);
                        vm.ReportExternalProgress(summary, "warn");
                        if (injection.SalvagedLogDir is not null)
                            vm.ReportExternalProgress(
                                $"DISM logs saved to: {injection.SalvagedLogDir}", "warn");
                    }
                    else
                    {
                        vm.ReportExternalProgress(summary, "success");
                    }
                    summaries.Add(summary);
                }
            }

            const long Fat32MaxFile = 4294967295; // 4 GiB - 1
            string installWim = Path.Combine(sourcesDir, "install.wim");
            string installEsd = Path.Combine(sourcesDir, "install.esd");

            // ── Optional: inject drivers into install.wim (before split) ──
            // Full Windows accepts all driver classes → strict /Recurse, no filter.
            if (!string.IsNullOrEmpty(vm.DriverDirectory) && vm.InjectDriversIntoInstallWim)
            {
                if (!File.Exists(installWim))
                    throw new InvalidOperationException(
                        File.Exists(installEsd)
                            ? "install.esd cannot be DISM-serviced for driver injection. " +
                              "Use a WIM-based installer ISO or uncheck the install.wim option."
                            : $"install.wim not found: {installWim}");

                // Restrict to the user's edition selection (null = all).
                // Only mount + /Add-Driver + commit per index — the WIM structure
                // (index order, other editions) is never touched.
                var editions = await _imageService.GetWimEditionsAsync(installWim);
                var targetEditions = selectedEditionIndexes is null
                    ? editions
                    : editions.Where(e => selectedEditionIndexes.Contains(e.Index)).ToList();

                if (targetEditions.Count == 0)
                    throw new InvalidOperationException(
                        "None of the selected edition indexes exist in install.wim. " +
                        "Reload the edition list (the ISO may have changed).");

                for (int i = 0; i < targetEditions.Count; i++)
                {
                    var edition = targetEditions[i];
                    vm.ReportExternalProgress(
                        $"Injecting drivers into install.wim index {edition.Index} " +
                        $"({edition.Name}) [{i + 1}/{targetEditions.Count}]...", "info",
                        45 + 10 * i / Math.Max(1, targetEditions.Count));

                    await _imageService.InjectDriversIntoWimAsync(
                        installWim, vm.DriverDirectory, progress, ct,
                        imageIndex: edition.Index);
                }
                vm.ReportExternalProgress(
                    $"install.wim: drivers injected into {targetEditions.Count} edition(s).",
                    "success", 55);
                summaries.Add(
                    $"install.wim: drivers injected into {targetEditions.Count} edition(s) " +
                    $"(index {string.Join(", ", targetEditions.Select(e => e.Index))})");
            }

            // ── Split install.wim if it exceeds the FAT32 file limit ──
            if (File.Exists(installWim))
            {
                if (new FileInfo(installWim).Length > Fat32MaxFile)
                {
                    vm.ReportExternalProgress("Splitting install.wim into .swm files...", "info", 55);
                    var splitProgress = new Progress<int>(p =>
                        StatusText = $"Splitting install.wim... {p}%");
                    await _imageService.SplitImageAsync(
                        installWim, Path.Combine(sourcesDir, "install.swm"), 3200,
                        splitProgress, ct);
                    File.Delete(installWim);
                    vm.ReportExternalProgress("install.wim split into .swm files.", "success", 70);
                    summaries.Add("install.wim split into .swm (3200 MB chunks)");
                }
                else
                {
                    summaries.Add("install.wim under 4 GB — no split needed");
                }
            }
            else if (File.Exists(installEsd))
            {
                if (new FileInfo(installEsd).Length > Fat32MaxFile)
                    throw new InvalidOperationException(
                        "install.esd exceeds the FAT32 4 GB file limit and cannot be split " +
                        "by DISM. Use a WIM-based installer ISO.");
                summaries.Add("install.esd under 4 GB — deployed as-is");
            }
            else
            {
                throw new InvalidOperationException(
                    "Neither install.wim nor install.esd found under sources\\ — " +
                    "not a Windows installer ISO?");
            }

            // ── Capacity check, then deploy to WININST ──
            long stagedBytes = await Task.Run(() =>
                new DirectoryInfo(staging).EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(f => f.Length), ct);
            var winInstDrive = new DriveInfo($"{winInstLetter}:\\");
            if (stagedBytes > winInstDrive.TotalSize - 64L * 1024 * 1024)
                throw new InvalidOperationException(
                    $"WININST partition is too small: staged contents are " +
                    $"{stagedBytes / (1024 * 1024)} MB but the partition holds only " +
                    $"{winInstDrive.TotalSize / (1024 * 1024)} MB.");

            vm.ReportExternalProgress($"Deploying installer to {winInstLetter}:\\...", "info", 80);
            await _diskService.EnsureVolumeOnDriveAsync(targetDrive, winInstLetter.Value, "WININST");
            await _diskService.DeployDirectoryAsync(staging, winInstLetter.Value, progress);

            vm.ReportExternalProgress("Installer deployed.", "success", 100);
            StatusText = $"Installer deployed to {winInstLetter}:\\.";

            MessageBox.Show(
                $"Windows installer deployed to {winInstLetter}:\\ successfully.\n\n" +
                (summaries.Count > 0 ? string.Join("\n", summaries) + "\n\n" : "") +
                $"Staging kept for redeploys: {staging}",
                "Installer Deploy Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Installer deploy cancelled.";
            vm.ReportExternalProgress("Cancelled.", "warn");
        }
        catch (Exception ex)
        {
            StatusText = "Installer deploy error.";
            vm.ReportExternalProgress($"Error: {ex.Message}", "error");
            MessageBox.Show(
                ex.Message,
                "Installer Deploy Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            if (isoMounted)
                await _imageService.UnmountIsoAsync(vm.InstallerIsoPath);
            vm.EndExternalOperation();
        }
    }

    // ─────────────────────────────────────────────────────────────────
    // Shared helpers
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Refuse a swapped or protected drive before asking for confirmation.
    /// DiskService.PartitionDriveAsync repeats both checks right before erasing.
    /// </summary>
    private async Task<bool> ValidatePartitionTargetAsync(UsbDriveInfo target)
    {
        var current = (await _diskService.GetUsbDrivesAsync())
            .FirstOrDefault(d => d.IsSameDevice(target));
        if (current is null)
        {
            StatusText = "Selected drive was disconnected or replaced. Please refresh.";
            return false;
        }

        if (current.IsProtected)
        {
            StatusText = "Selected drive is protected and cannot be partitioned.";
            MessageBox.Show(
                $"{current} is protected ({current.ProtectionReason}).\n\n" +
                UsbProtection.ReleaseHint,
                "Protected USB Drive",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
        return true;
    }

    /// <summary>FAT32 cannot be natively formatted above 32 GB.</summary>
    private bool ValidateWinInstSize(WinPeBuildViewModel vm)
    {
        if (!vm.IncludeWinInst) return true;

        if (vm.WinInstSizeMB is < 512 or > 32768)
        {
            StatusText = "WININST size must be between 512 and 32768 MB (FAT32 format limit).";
            return false;
        }
        return true;
    }

    private static string WinInstLayoutLine(WinPeBuildViewModel vm)
        => vm.IncludeWinInst ? $"  WININST (FAT32): {vm.WinInstSizeMB} MB\n" : "";
}
