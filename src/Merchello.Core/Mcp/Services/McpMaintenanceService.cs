using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Services;

public class McpMaintenanceService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : IMcpMaintenanceService
{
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
                    .SetProperty(p => p.ErrorCode, "execution_abandoned")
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
                            p.DateUpdatedUtc <= cutoff90Days &&
                            (p.PayloadJson != null || p.PreviewJson != null))
                .ExecuteUpdateAsync(s => s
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
