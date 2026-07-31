namespace ToneBenderController.Models;

/// <summary>
/// Outcome of a per-INF WinPE driver injection run (partial failures tolerated).
/// </summary>
public sealed class PeDriverInjectionResult
{
    /// <summary>All .inf files found under the driver directory.</summary>
    public int Total { get; init; }

    /// <summary>INFs skipped by the WinPE class filter.</summary>
    public int FilteredOut { get; init; }

    /// <summary>INFs actually passed to DISM.</summary>
    public int Attempted { get; init; }

    /// <summary>INFs successfully added to the image.</summary>
    public int Injected { get; init; }

    /// <summary>File names of INFs DISM rejected.</summary>
    public List<string> FailedInfs { get; init; } = [];

    /// <summary>Directory holding salvaged setupapi.offline.log / dism.log, if any INF failed.</summary>
    public string? SalvagedLogDir { get; init; }

    public int Failed => FailedInfs.Count;
}
