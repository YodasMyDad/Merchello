namespace Merchello.uSync.Models;

/// <summary>
/// Thrown at the end of a report or import run in which one or more files failed. The other files were processed:
/// <see cref="Summary"/> holds the result of every file.
/// </summary>
public class MerchelloUSyncException(MerchelloUSyncRunSummary summary) : InvalidOperationException(
    $"{summary.Files.Count(x => !x.Success)} of {summary.Files.Count} Merchello config files failed. " +
    string.Join(" ", summary.Files.Where(x => !x.Success).Select(x => x.Error)))
{
    public MerchelloUSyncRunSummary Summary { get; } = summary;
}
