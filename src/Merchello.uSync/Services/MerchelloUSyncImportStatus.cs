using Merchello.uSync.Models;

namespace Merchello.uSync.Services;

/// <summary>
/// Remembers, for this server and until it restarts, whether a start-up import still has to be handled and how the last
/// import ended.
/// </summary>
public sealed class MerchelloUSyncImportStatus
{
    private int _pendingStartupImport;
    private volatile bool _hasStarted;
    private volatile IReadOnlyList<MerchelloUSyncFileResult> _lastFailures = [];
    private volatile MerchelloUSyncStartupImport _skippedStartupImport;

    /// <summary>False while Umbraco is starting. An import in that time is not one that a person asked for.</summary>
    public bool HasStarted => _hasStarted;

    /// <summary>Files that the last import refused. Empty when it succeeded or when there was none.</summary>
    public IReadOnlyList<MerchelloUSyncFileResult> LastFailures => _lastFailures;

    /// <summary>The start-up import that left Merchello's files out while they differed. None after any later import.</summary>
    public MerchelloUSyncStartupImport SkippedStartupImport => _skippedStartupImport;

    public void MarkStarting() => _hasStarted = false;

    public void MarkStarted() => _hasStarted = true;

    /// <summary>Records the result of an import.</summary>
    public void SetImported(IReadOnlyList<MerchelloUSyncFileResult> failures)
    {
        _lastFailures = failures;
        _skippedStartupImport = MerchelloUSyncStartupImport.None;
    }

    /// <summary>Records that the start-up import left Merchello's files out.</summary>
    public void SetSkipped(MerchelloUSyncStartupImport startupImport) => _skippedStartupImport = startupImport;

    /// <summary>Records that uSync has imported during start-up.</summary>
    public void RequestStartupImport(MerchelloUSyncStartupImport startupImport) =>
        Interlocked.Or(ref _pendingStartupImport, (int)startupImport);

    /// <summary>Returns the start-up import that has to be handled, to one caller only.</summary>
    public MerchelloUSyncStartupImport TakeStartupImport() =>
        (MerchelloUSyncStartupImport)Interlocked.Exchange(ref _pendingStartupImport, 0);
}
