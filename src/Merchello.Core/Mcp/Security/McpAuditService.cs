using Merchello.Core.Auditing.Factories;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Security;

public class McpAuditService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    AuditTrailEntryFactory auditTrailEntryFactory,
    ILogger<McpAuditService> logger,
    IStoreContext? storeContext = null) : IMcpAuditService
{
    public const string AuditSource = "mcp";

    public const string EntityTypeOAuthClient = "McpOAuthClient";
    public const string EntityTypeOAuthGrant = "McpOAuthGrant";
    public const string EntityTypeApiKey = "McpApiKey";
    public const string EntityTypeActionProposal = "McpActionProposal";
    public const string EntityTypeToolCall = "McpToolCall";

    // Length of the AuditTrailEntry.IpAddress column.
    private const int MaxIpAddressLength = 45;

    public Task RecordAsync(RecordMcpAuditParameters parameters, CancellationToken ct = default) =>
        TryRecordAsync(parameters, ct);

    public async Task<bool> TryRecordAsync(RecordMcpAuditParameters parameters, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        try
        {
            var sanitizedData = SanitizeExtendedData(parameters.ExtendedData);
            var entry = auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
            {
                StoreId = storeContext?.GetStampStoreId(),
                EntityType = parameters.EntityType,
                EntityId = parameters.EntityId,
                EntityReference = parameters.EntityReference != null
                    ? McpOutputFilter.RedactSecrets(parameters.EntityReference)
                    : null,
                Action = parameters.Action,
                ActionDescription = McpOutputFilter.RedactSecrets(parameters.ActionDescription),
                UserId = parameters.UserId,
                UserName = parameters.UserName,
                Source = AuditSource,
                ExtendedData = sanitizedData
            });

            if (!string.IsNullOrWhiteSpace(parameters.IpHash))
            {
                entry.IpAddress = parameters.IpHash.Length > MaxIpAddressLength
                    ? parameters.IpHash[..MaxIpAddressLength]
                    : parameters.IpHash;
            }

            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                db.AuditTrailEntries.Add(entry);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Failed to persist MCP audit event {ActionDescription} for {EntityType} ({EntityId})",
                parameters.ActionDescription,
                parameters.EntityType,
                parameters.EntityId);
            return false;
        }
    }

    private static Dictionary<string, object>? SanitizeExtendedData(Dictionary<string, object>? source)
    {
        if (source == null || source.Count == 0)
        {
            return null;
        }

        var sanitized = new Dictionary<string, object>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            if (value == null)
            {
                continue;
            }

            sanitized[key] = value is string str
                ? McpOutputFilter.RedactSecrets(str)
                : value;
        }

        return sanitized;
    }
}
