using ToneBenderController.Models;

namespace ToneBenderController.Services;

/// <summary>
/// USB drive enumeration and partitioning operations.
/// </summary>
public interface IDiskService
{
    /// <summary>Enumerate connected USB removable drives.</summary>
    Task<List<UsbDriveInfo>> GetUsbDrivesAsync();

    /// <summary>
    /// Partition a USB drive with WINPE[/WININST]/DATA layout. Throws without touching
    /// the disk when the drive was swapped since enumeration or is protected.
    /// </summary>
    Task<UsbPartitionResult> PartitionDriveAsync(UsbDriveInfo drive, UsbPartitionConfig config, IProgress<string>? progress = null);

    /// <summary>Detect whether the system uses UEFI (true) or BIOS (false) firmware.</summary>
    Task<bool> IsUefiFirmwareAsync();

    /// <summary>Deploy WinPE workspace media files to a USB partition using robocopy.</summary>
    Task<bool> DeployWinPeAsync(string mediaSourceDir, char winPeDriveLetter, IProgress<string>? progress = null);

    /// <summary>
    /// Mirror a directory's contents onto a drive root using robocopy /MIR
    /// (existing contents of the destination volume are removed).
    /// </summary>
    Task<bool> DeployDirectoryAsync(string sourceDir, char destDriveLetter, IProgress<string>? progress = null);

    /// <summary>
    /// Copy the full contents of a drive root (e.g. a mounted ISO) into a local
    /// directory using robocopy /E, stripping read-only attributes on the way.
    /// </summary>
    Task CopyDriveContentsAsync(char sourceDriveLetter, string destinationDir, IProgress<string>? progress = null);

    /// <summary>
    /// Find the drive letter of a volume on the given disk by its label
    /// (e.g. "WININST"). Returns null when no matching volume exists.
    /// </summary>
    Task<char?> FindVolumeLetterAsync(int diskNumber, string volumeLabel);

    /// <summary>
    /// Throw unless the volume is still at the given letter on the same physical drive.
    /// Call right before mirroring onto it — /MIR deletes whatever is at that letter.
    /// </summary>
    Task EnsureVolumeOnDriveAsync(UsbDriveInfo drive, char driveLetter, string volumeLabel);
}
