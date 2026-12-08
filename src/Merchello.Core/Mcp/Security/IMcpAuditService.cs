namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Persists structured, secret-redacted MCP audit events into <c>merchelloAuditTrailEntries</c>.
/// </summary>
public interface IMcpAuditService
{
    Task RecordAsync(RecordMcpAuditParameters parameters, CancellationToken ct = default);
}
