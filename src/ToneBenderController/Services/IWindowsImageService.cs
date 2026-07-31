using ToneBenderController.Models;

namespace ToneBenderController.Services;

/// <summary>
/// ISO mounting and WIM edition extraction operations.
/// </summary>
public interface IWindowsImageService
{
    /// <summary>Mount a Windows ISO and return its drive letter.</summary>
    Task<char> MountIsoAsync(string isoPath);

    /// <summary>Unmount a previously mounted ISO (best-effort, no exceptions).</summary>
    Task UnmountIsoAsync(string isoPath);

    /// <summary>Enumerate editions in a WIM or ESD file.</summary>
    Task<List<WimEdition>> GetWimEditionsAsync(string wimFilePath);

    /// <summary>Export a single edition to a new WIM file.</summary>
    Task ExportEditionAsync(string sourceWimPath, int sourceIndex,
        string destinationWimPath, IProgress<int>? progress = null,
        CancellationToken ct = default);

    /// <summary>
    /// Mount a WIM, inject OEM drivers via DISM /Add-Driver /Recurse, then unmount with commit.
    /// Used for full Windows images (Image Prep) — any driver failure aborts.
    /// </summary>
    Task InjectDriversIntoWimAsync(string wimPath, string driverPath,
        IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// WinPE variant of driver injection: optionally filters INFs to
    /// WinPE-relevant device classes, injects one INF at a time, and tolerates
    /// partial failures (only throws when every INF fails). On failure,
    /// setupapi.offline.log / dism.log are copied to <paramref name="salvageLogDir"/>
    /// before unmount.
    /// </summary>
    Task<PeDriverInjectionResult> InjectPeDriversIntoWimAsync(
        string wimPath, string driverPath, bool filterForPe, string? salvageLogDir = null,
        IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Mount a WIM, inject unattend.xml and/or registry entries, then unmount with commit.
    /// Both operations share a single mount/unmount cycle for performance.
    /// </summary>
    Task CustomizeWimAsync(string wimPath, string? unattendXml, string? setupCompleteCmd,
        IProgress<string>? progress = null, CancellationToken ct = default);
}
