using System.IO;
using System.Text.Json;

namespace ToneBenderController.Services;

/// <summary>
/// Marker file handling for USB drives created by this tool. A drive carrying
/// the marker (or the pre-marker DATA template) must never be re-partitioned.
/// </summary>
internal static class UsbProtection
{
    /// <summary>
    /// Placed in the DATA root. Not used on WINPE / WININST because robocopy /MIR
    /// purges them on deploy. Detected on any volume, so dropping this file onto
    /// an arbitrary USB drive protects it as well.
    /// </summary>
    public const string MarkerFileName = "tonebender-usb.json";

    public const string ReleaseHint =
        "To reuse this drive, format its DATA volume in Explorer first " +
        "(or delete " + MarkerFileName + " if you placed it manually), then click Refresh.";

    private const string ImageDirName = "[IMAGE]";
    private const string CaptureConfigName = "capture-config.json";

    // HRESULT_FROM_WIN32(ERROR_UNRECOGNIZED_VOLUME): no known file system (RAW).
    private const int UnrecognizedVolume = unchecked((int)0x800703ED);

    public static void WriteMarker(string root)
    {
        var marker = new
        {
            createdBy = "ToneBender Controller",
            createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            machine = Environment.MachineName,
            note = "This file protects the USB drive from being re-partitioned by ToneBender Controller."
        };
        File.WriteAllText(
            Path.Combine(root, MarkerFileName),
            JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Returns why the volume must not be erased, or null when it may be.
    /// Fails closed: a volume that has contents we cannot list (BitLocker-locked,
    /// corrupt, access denied) is protected; an unformatted one is not.
    /// </summary>
    public static string? InspectVolume(string root)
    {
        try
        {
            var names = Directory.EnumerateFileSystemEntries(root)
                .Select(p => Path.GetFileName(p))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (names.Contains(MarkerFileName))
                return "ToneBender USB";

            // Drives created before the marker was introduced.
            if (names.Contains(ImageDirName) && names.Contains(CaptureConfigName))
                return "ToneBender USB, no marker";

            return null;
        }
        catch (IOException ex) when (ex.HResult == UnrecognizedVolume)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "contents could not be verified";
        }
    }
}
