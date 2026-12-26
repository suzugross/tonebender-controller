namespace ToneBenderController.Models;

/// <summary>
/// Represents a physical USB drive detected by the system.
/// </summary>
public class UsbDriveInfo
{
    public int DiskNumber { get; set; }
    public string FriendlyName { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool IsFixedDisk { get; set; }

    /// <summary>Device instance ID. Disk numbers are reused after a swap; this is not.</summary>
    public string PnpDeviceId { get; set; } = "";

    /// <summary>Why the drive must not be re-partitioned, or null when it may be.</summary>
    public string? ProtectionReason { get; set; }

    public bool IsProtected => ProtectionReason is not null;

    public string DisplaySize => SizeBytes switch
    {
        >= 1L * 1024 * 1024 * 1024 => $"{SizeBytes / (1024.0 * 1024 * 1024):F1} GB",
        >= 1L * 1024 * 1024        => $"{SizeBytes / (1024.0 * 1024):F1} MB",
        _                          => $"{SizeBytes} bytes"
    };

    /// <summary>Label for the partition target list (destructive operations).</summary>
    public string PartitionTargetLabel =>
        IsProtected ? $"{this}  [Protected: {ProtectionReason}]" : ToString();

    /// <summary>True when both entries refer to the same physical device at the same disk number.</summary>
    public bool IsSameDevice(UsbDriveInfo other) =>
        DiskNumber == other.DiskNumber &&
        SizeBytes == other.SizeBytes &&
        string.Equals(PnpDeviceId, other.PnpDeviceId, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => $"Disk {DiskNumber}: {FriendlyName} ({DisplaySize})";
}
