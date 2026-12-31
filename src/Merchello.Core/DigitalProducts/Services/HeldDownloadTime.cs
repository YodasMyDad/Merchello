using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.DigitalProducts.Services;

/// <summary>
/// Gives download links back the time during which a hold on their order blocked them.
/// </summary>
internal static class HeldDownloadTime
{
    /// <summary>
    /// Moves the expiry of the order's links by the time they were blocked. A link that had already expired when the hold
    /// began stays expired, and one that was issued during the hold only gets the time since then. Call it in the write
    /// scope that ends the hold.
    /// </summary>
    public static async Task GiveBackAsync(MerchelloDbContext db, Guid orderId, DateTime blockedSinceUtc, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var links = await db.DownloadLinks
            .AsNoTracking()
            .Where(l => l.ExpiresUtc > blockedSinceUtc &&
                        db.LineItems.Any(li => li.Id == l.LineItemId && li.OrderId == orderId))
            .Select(l => new { l.Id, l.ExpiresUtc, l.DateCreated })
            .ToListAsync(ct);

        foreach (var link in links)
        {
            var blockedFrom = link.DateCreated > blockedSinceUtc ? link.DateCreated : blockedSinceUtc;
            if (blockedFrom >= now)
            {
                continue;
            }

            // Not through a tracked entity: links can be reissued at the same moment, and a link that is gone must not
            // stop the release.
            var newExpiry = link.ExpiresUtc!.Value + (now - blockedFrom);
            await db.DownloadLinks
                .Where(l => l.Id == link.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresUtc, newExpiry), ct);
        }
    }
}
