namespace ToneBenderController.Models;

/// <summary>
/// Configuration for USB drive partitioning.
/// Layout: WINPE (FAT32) [+ WININST (FAT32)] + DATA (NTFS).
/// </summary>
public class UsbPartitionConfig
{
    /// <summary>WINPE partition size in MB (FAT32, WinPE boot).</summary>
    public int WinPeSizeMB { get; set; } = 4096;

    /// <summary>Create a WININST partition (FAT32, Windows install media) between WINPE and DATA.</summary>
    public bool IncludeWinInst { get; set; }

    /// <summary>
    /// WININST partition size in MB (FAT32). Must be ≤ 32768 —
    /// Windows cannot natively format FAT32 volumes larger than 32 GB.
    /// </summary>
    public int WinInstSizeMB { get; set; } = 8192;

    /// <summary>DATA partition uses remaining space (NTFS, image/data storage).</summary>
    public bool DataUsesRemainingSpace { get; set; } = true;
}
