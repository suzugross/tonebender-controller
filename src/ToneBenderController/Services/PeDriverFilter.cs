using System.IO;
using System.Text.RegularExpressions;

namespace ToneBenderController.Services;

/// <summary>
/// Classifies driver INFs for WinPE relevance using the ClassGuid in the
/// [Version] section. Class= may be a %Token% requiring string resolution,
/// so it is not used. Mirrors the class list in Modules\Packages.psm1.
/// </summary>
internal static partial class PeDriverFilter
{
    // WinPE-relevant device setup classes (storage/network/USB/input/chipset).
    // System (chipset/ACPI) is included: it can be required for storage
    // controller enumeration on some machines.
    private static readonly HashSet<string> AllowedClassGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "{4d36e97b-e325-11ce-bfc1-08002be10318}", // SCSIAdapter (RAID/NVMe/VMD)
        "{4d36e96a-e325-11ce-bfc1-08002be10318}", // HDC (IDE/AHCI)
        "{4d36e972-e325-11ce-bfc1-08002be10318}", // Net (NIC)
        "{36fc9e60-c465-11cf-8056-444553540000}", // USB controller
        "{88bae032-5a81-49f0-bc3d-a4ff138216d6}", // USBDevice
        "{745a17a0-74d3-11d0-b6fe-00a0c90f57da}", // HIDClass
        "{4d36e96b-e325-11ce-bfc1-08002be10318}", // Keyboard
        "{4d36e96f-e325-11ce-bfc1-08002be10318}", // Mouse
        "{71a27cdd-812a-11d0-bec7-08002be2092f}", // Volume
        "{a0a588a4-c46f-4b37-b7ea-c82fe89870c6}", // SDHost (SD card reader)
        "{4d36e97d-e325-11ce-bfc1-08002be10318}", // System (chipset/ACPI)
    };

    [GeneratedRegex(@"^[ \t]*ClassGuid[ \t]*=[ \t]*(\{[0-9A-Fa-f-]{36}\})",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ClassGuidRegex();

    [GeneratedRegex(@"^[ \t]*ExtensionId[ \t]*=",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ExtensionIdRegex();

    /// <summary>
    /// Returns null if the INF should be injected into WinPE,
    /// otherwise a short reason for skipping it.
    /// </summary>
    public static string? GetExclusionReason(string infPath)
    {
        string text;
        try
        {
            // ReadAllText auto-detects UTF-16 BOMs; the keys we match are ASCII,
            // so ANSI-encoded INFs also parse correctly.
            text = File.ReadAllText(infPath);
        }
        catch
        {
            return "unreadable";
        }

        // Extension INFs only add settings on top of a base driver — useless in WinPE.
        if (ExtensionIdRegex().IsMatch(text))
            return "extension INF";

        var match = ClassGuidRegex().Match(text);
        if (!match.Success)
            return "no ClassGuid";

        return AllowedClassGuids.Contains(match.Groups[1].Value)
            ? null
            : "class not needed in WinPE";
    }
}
