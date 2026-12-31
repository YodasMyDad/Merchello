namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Persists structured, secret-redacted MCP audit events into <c>merchelloAuditTrailEntries</c>.
/// </summary>
public interface IMcpAuditService
{
    Task RecordAsync(RecordMcpAuditParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Persists the event like <see cref="RecordAsync"/> and tells whether it was saved, for actions that may
    /// only start once their audit entry exists.
    /// </summary>
    async Task<bool> TryRecordAsync(RecordMcpAuditParameters parameters, CancellationToken ct = default)
    {
        await RecordAsync(parameters, ct);
        return true;
    }
}
