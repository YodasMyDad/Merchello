using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Periodically purges stale anonymous baskets so bots and abandoned browsing sessions
/// do not grow <c>merchelloBaskets</c> indefinitely.
/// </summary>
public class BasketCleanupService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<BasketCleanupService> logger) : IBasketCleanupService
{
    private const int BatchSize = 500;

    /// <inheritdoc />
    public async Task<int> CleanupExpiredAnonymousBasketsAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken = default)
    {
        if (maxAge <= TimeSpan.Zero)
        {
            return 0;
        }

        var utcNow = DateTime.UtcNow;
        var cutoffUtc = utcNow - maxAge;
        var totalDeleted = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            int deletedInBatch;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                deletedInBatch = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var candidateIds = await db.Baskets
                        .AsNoTracking()
                        .Where(b => b.CustomerId == null && b.DateUpdated < cutoffUtc)
                        // Preserve baskets referenced by active/unexpired abandoned checkout recovery links
                        .Where(b => !db.AbandonedCheckouts.Any(ac =>
                            ac.BasketId == b.Id &&
                            (ac.Status == AbandonedCheckoutStatus.Active ||
                             ac.Status == AbandonedCheckoutStatus.Abandoned ||
                             ac.Status == AbandonedCheckoutStatus.Recovered) &&
                            (!ac.RecoveryTokenExpiresUtc.HasValue || ac.RecoveryTokenExpiresUtc.Value > utcNow)))
                        // Preserve baskets referenced by live unpaid checkout invoices
                        .Where(b => !db.Invoices.Any(i =>
                            i.BasketId == b.Id &&
                            !i.IsDeleted &&
                            !i.IsCancelled &&
                            !db.Payments.Any(p => p.InvoiceId == i.Id && p.PaymentSuccess)))
                        .OrderBy(b => b.DateUpdated)
                        .Select(b => b.Id)
                        .Take(BatchSize)
                        .ToListAsync(cancellationToken);

                    if (candidateIds.Count == 0)
                    {
                        return 0;
                    }

                    // Detach any historical/expired AbandonedCheckout rows explicitly for providers
                    // where ExecuteDelete may not trigger EF client-side SetNull fixups.
                    await db.AbandonedCheckouts
                        .Where(ac => ac.BasketId.HasValue && candidateIds.Contains(ac.BasketId.Value))
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(ac => ac.BasketId, (Guid?)null),
                            cancellationToken);

                    return await db.Baskets
                        .Where(b => candidateIds.Contains(b.Id))
                        .ExecuteDeleteAsync(cancellationToken);
                });
                scope.Complete();
            }

            totalDeleted += deletedInBatch;
            if (deletedInBatch < BatchSize)
            {
                break;
            }
        }

        if (totalDeleted > 0)
        {
            logger.LogInformation(
                "Purged {DeletedCount} expired anonymous basket(s) older than {CutoffUtc:O}.",
                totalDeleted,
                cutoffUtc);
        }

        return totalDeleted;
    }
}
