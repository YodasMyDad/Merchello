using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

public class McpMaintenanceService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IMcpIpHasher? ipHasher = null) : IMcpMaintenanceService
{
    private const int MaxIpHashesPerRun = 200;

    private static readonly string AbandonedResultJson = JsonSerializer.Serialize(new
    {
        error = "The site stopped while this proposal was applied. It is not known which of its changes were saved.\n" +
                "Check the records before you ask for a new proposal, so that nothing is created twice."
    });

    private readonly IMcpIpHasher _ipHasher = ipHasher ?? new McpIpHasher();

    public async Task<int> ReplaceUnkeyedIpHashesAsync(CancellationToken ct = default)
    {
        // The hasher may have to store its key first, which must not happen inside the scopes below.
        _ipHasher.Hash("0.0.0.0");

        List<string> unkeyed;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            unkeyed = await readScope.ExecuteWithContextAsync(async db =>
            {
                var values = new HashSet<string>(StringComparer.Ordinal);
                values.UnionWith(await db.McpApiKeys
                    .Where(k => k.LastUsedIpHash != null && !k.LastUsedIpHash.StartsWith(McpIpHasher.Prefix))
                    .Select(k => k.LastUsedIpHash!).Distinct().OrderBy(h => h).Take(MaxIpHashesPerRun).ToListAsync(ct));
                values.UnionWith(await db.McpOAuthGrants
                    .Where(g => g.LastUsedIpHash != null && !g.LastUsedIpHash.StartsWith(McpIpHasher.Prefix))
                    .Select(g => g.LastUsedIpHash!).Distinct().OrderBy(h => h).Take(MaxIpHashesPerRun).ToListAsync(ct));
                values.UnionWith(await db.McpOAuthClients
                    .Where(c => c.RegisteredIpHash != null && !c.RegisteredIpHash.StartsWith(McpIpHasher.Prefix))
                    .Select(c => c.RegisteredIpHash!).Distinct().OrderBy(h => h).Take(MaxIpHashesPerRun).ToListAsync(ct));
                values.UnionWith(await db.CommerceApiKeys
                    .Where(k => k.LastUsedIpHash != null && !k.LastUsedIpHash.StartsWith(McpIpHasher.Prefix))
                    .Select(k => k.LastUsedIpHash!).Distinct().OrderBy(h => h).Take(MaxIpHashesPerRun).ToListAsync(ct));
                values.UnionWith(await db.AuditTrailEntries
                    .Where(a => a.Source == McpAuditService.AuditSource &&
                                a.IpAddress != null && a.IpAddress.StartsWith(McpIpHasher.UnkeyedAuditPrefix))
                    .Select(a => a.IpAddress!).Distinct().OrderBy(h => h).Take(MaxIpHashesPerRun).ToListAsync(ct));
                return values.ToList();
            });
            readScope.Complete();
        }

        // One short write per value, so that a long audit trail does not block the shop.
        foreach (var value in unkeyed)
        {
            // Text that is not one of our hashes is removed: nothing can be said about it and it may be guessed.
            var keyed = _ipHasher.UpgradeUnkeyedHash(value);
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await db.McpApiKeys.Where(k => k.LastUsedIpHash == value)
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedIpHash, keyed), ct);
                await db.McpOAuthGrants.Where(g => g.LastUsedIpHash == value)
                    .ExecuteUpdateAsync(s => s.SetProperty(g => g.LastUsedIpHash, keyed), ct);
                await db.McpOAuthClients.Where(c => c.RegisteredIpHash == value)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.RegisteredIpHash, keyed), ct);
                await db.CommerceApiKeys.Where(k => k.LastUsedIpHash == value)
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedIpHash, keyed), ct);
                await db.AuditTrailEntries.Where(a => a.Source == McpAuditService.AuditSource && a.IpAddress == value)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.IpAddress, keyed), ct);
                return true;
            });
            scope.Complete();
        }

        return unkeyed.Count;
    }

    public async Task<McpMaintenanceResult> RunCleanupAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff1Hour = now.AddHours(-1);
        var cutoff24Hours = now.AddHours(-24);
        var cutoff90Days = now.AddDays(-90);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var expiredProposals = await db.McpActionProposals
                .Where(p => p.Status == McpProposalStatus.Pending && p.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, McpProposalStatus.Expired)
                    .SetProperty(p => p.DateUpdatedUtc, now), ct);

            // Reconcile proposals left stuck in Executing (e.g. abrupt host crash/disconnect) so they can also be scrubbed after 90 days.
            var abandonedExecuting = await db.McpActionProposals
                .Where(p => p.Status == McpProposalStatus.Executing && p.DateUpdatedUtc <= cutoff1Hour)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, McpProposalStatus.Failed)
                    .SetProperty(p => p.ErrorCode, McpProposalErrorCodes.ExecutionAbandoned)
                    .SetProperty(p => p.ResultJson, AbandonedResultJson)
                    .SetProperty(p => p.DateUpdatedUtc, now), ct);

            var deletedAuthRequests = await db.McpOAuthAuthorizeRequests
                .Where(r => r.ExpiresAtUtc <= cutoff24Hours)
                .ExecuteDeleteAsync(ct);

            var deletedAuthCodes = await db.McpOAuthAuthorizationCodes
                .Where(c => c.ExpiresAtUtc <= cutoff24Hours)
                .ExecuteDeleteAsync(ct);

            var scrubbedProposals = await db.McpActionProposals
                .Where(p => p.Status != McpProposalStatus.Pending &&
                            p.Status != McpProposalStatus.Executing &&
                            // The payload of an older proposal can be gone already, and that changed its date
                            (p.DateUpdatedUtc <= cutoff90Days ||
                             (p.PayloadJson == null && p.PreviewJson == null && p.DateCreatedUtc <= cutoff90Days)) &&
                            (p.PayloadJson != null || p.PreviewJson != null || p.Summary != string.Empty))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Summary, string.Empty)
                    .SetProperty(p => p.PayloadJson, (string?)null)
                    .SetProperty(p => p.PreviewJson, (string?)null)
                    .SetProperty(p => p.DateUpdatedUtc, now), ct);

            var purgedGrants = await db.McpOAuthGrants
                .Where(g => (g.RevokedAtUtc != null && g.RevokedAtUtc <= cutoff90Days) ||
                            g.RefreshTokenExpiresAtUtc <= cutoff90Days)
                .ExecuteDeleteAsync(ct);

            // Prune orphaned DCR OAuth clients older than 90 days with no active grants or live authorize requests.
            var purgedClients = await db.McpOAuthClients
                .Where(c => c.DateCreatedUtc <= cutoff90Days &&
                            !db.McpOAuthGrants.Any(g => g.ClientId == c.ClientId &&
                                                        g.RevokedAtUtc == null &&
                                                        g.RefreshTokenExpiresAtUtc > now) &&
                            !db.McpOAuthAuthorizeRequests.Any(r => r.ClientId == c.ClientId &&
                                                                   r.ExpiresAtUtc > now))
                .ExecuteDeleteAsync(ct);

            return new McpMaintenanceResult
            {
                ExpiredProposalsCount = expiredProposals,
                DeletedAuthorizeRequestsCount = deletedAuthRequests,
                DeletedAuthCodesCount = deletedAuthCodes,
                ScrubbedProposalPayloadsCount = scrubbedProposals,
                PurgedGrantsCount = purgedGrants,
                AbandonedExecutingProposalsCount = abandonedExecuting,
                PurgedClientsCount = purgedClients
            };
        });
        scope.Complete();

        return result;
    }
}
