using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ToneBenderController.Models;
using ToneBenderController.Services;

namespace ToneBenderController.ViewModels;

/// <summary>
/// Windows installer ISO staging + WININST partition deployment.
/// Independent of the WinPE USB builder (mirrors the Image Prep tab pattern):
/// its own USB selection, driver folder and options.
/// </summary>
/// <summary>An install.wim edition with a user-facing selection flag.</summary>
public partial class SelectableWimEdition : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected = true;

    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Display => $"Index {Index}: {Name}";
}

public partial class InstallerDeployViewModel : ObservableObject
{
    private readonly IDiskService _diskService;
    private readonly IWindowsImageService _imageService;
    private CancellationTokenSource? _cts;

    public ObservableCollection<UsbDriveInfo> UsbDrives { get; } = [];
    public ObservableCollection<BuildLogEntry> DeployLog { get; } = [];

    /// <summary>
    /// Editions loaded from the ISO's install.wim. Empty = never loaded →
    /// drivers go into ALL editions (previous behavior).
    /// </summary>
    public ObservableCollection<SelectableWimEdition> InstallWimEditions { get; } = [];

    [ObservableProperty]
    private UsbDriveInfo? _selectedDrive;

    [ObservableProperty]
    private string _installerIsoPath = "";

    [ObservableProperty]
    private string _stagingDirectory = "";

    [ObservableProperty]
    private string _driverDirectory = "";

    /// <summary>Filter boot.wim drivers to WinPE-relevant device classes.</summary>
    [ObservableProperty]
    private bool _filterDriversForPe = true;

    /// <summary>
    /// Also inject drivers into every install.wim edition (strict /Recurse,
    /// no class filter — full Windows accepts all driver classes).
    /// </summary>
    [ObservableProperty]
    private bool _injectDriversIntoInstallWim;

    [ObservableProperty]
    private bool _isDeploying;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private int _progressPercent;

    public InstallerDeployViewModel(
        IDiskService diskService,
        IWindowsImageService imageService,
        IPowerShellService psService)
    {
        _diskService = diskService;
        _imageService = imageService;

        // Default staging: <repo>\Output\InstallerMedia (kept across runs
        // so additional USBs can be deployed without re-staging).
        StagingDirectory = Path.Combine(psService.ScriptDir, "Output", "InstallerMedia");

        _ = RefreshDrivesAsync();
    }

    // ── Commands ──

    [RelayCommand]
    private async Task RefreshDrivesAsync()
    {
        UsbDrives.Clear();
        var drives = await _diskService.GetUsbDrivesAsync();
        foreach (var drive in drives)
            UsbDrives.Add(drive);
    }

    [RelayCommand]
    private void BrowseInstallerIso()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Windows Installer ISO",
            Filter = "ISO images (*.iso)|*.iso|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
            InstallerIsoPath = dialog.FileName;
    }

    // ISO changed → any loaded edition list belongs to the old ISO.
    partial void OnInstallerIsoPathChanged(string value)
    {
        InstallWimEditions.Clear();
    }

    /// <summary>
    /// Read the edition list from the ISO's install.wim (read-only /Get-WimInfo —
    /// the image is never modified here). All editions start selected.
    /// </summary>
    [RelayCommand]
    private async Task LoadInstallWimEditionsAsync()
    {
        if (string.IsNullOrEmpty(InstallerIsoPath) || !File.Exists(InstallerIsoPath))
        {
            StatusText = "Select an installer ISO first.";
            return;
        }

        try
        {
            StatusText = "Loading install.wim editions...";
            char letter = await _imageService.MountIsoAsync(InstallerIsoPath);
            try
            {
                string sourcesDir = $"{letter}:\\sources";
                string imageFile = Path.Combine(sourcesDir, "install.wim");
                if (!File.Exists(imageFile))
                    imageFile = Path.Combine(sourcesDir, "install.esd");
                if (!File.Exists(imageFile))
                {
                    StatusText = "install.wim / install.esd not found in the ISO.";
                    return;
                }

                var editions = await _imageService.GetWimEditionsAsync(imageFile);
                InstallWimEditions.Clear();
                foreach (var edition in editions)
                {
                    InstallWimEditions.Add(new SelectableWimEdition
                    {
                        Index = edition.Index,
                        Name = edition.Name,
                        IsSelected = true
                    });
                }
                StatusText = $"{editions.Count} edition(s) loaded — uncheck the ones to skip.";
            }
            finally
            {
                await _imageService.UnmountIsoAsync(InstallerIsoPath);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to load editions: {ex.Message}";
        }
    }

    [RelayCommand]
    private void BrowseStagingDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Staging Directory (NTFS, cleared on each run)"
        };
        if (dialog.ShowDialog() == true)
            StagingDirectory = dialog.FolderName;
    }

    [RelayCommand]
    private void BrowseDriverDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select OEM Driver Directory"
        };
        if (dialog.ShowDialog() == true)
            DriverDirectory = dialog.FolderName;
    }

    [RelayCommand]
    private void ClearDriverDirectory()
    {
        DriverDirectory = "";
    }

    // ── Operation lifecycle (driven by MainViewModel) ──

    public CancellationToken BeginExternalOperation()
    {
        IsDeploying = true;
        ProgressPercent = 0;
        DeployLog.Clear();
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    public void EndExternalOperation()
    {
        IsDeploying = false;
        _cts?.Dispose();
        _cts = null;
    }

    public void ReportExternalProgress(string message, string status, int? progressPercent = null)
    {
        StatusText = message;
        if (progressPercent.HasValue) ProgressPercent = progressPercent.Value;
        DeployLog.Add(new BuildLogEntry(
            DateTime.Now.ToString("HH:mm:ss"), message, status));
    }

    public void CancelDeploy()
    {
        _cts?.Cancel();
    }
}
