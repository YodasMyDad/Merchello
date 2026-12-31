using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Services;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.Services;

/// <summary>
/// Database-backed durable store for stateless commerce protocol sessions.
/// </summary>
public class ProtocolSessionStore(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<ProtocolSessionStore> logger) : IProtocolSessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<ProtocolSession?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var session = await scope.ExecuteWithContextAsync(async db =>
            await db.ProtocolSessions
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id, ct));
        scope.Complete();
        return session;
    }

    public async Task<ProtocolSession?> FindActiveCheckoutByCartIdAsync(
        Guid cartId,
        string agentId,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var candidates = await scope.ExecuteWithContextAsync(async db =>
            await db.ProtocolSessions
                .AsNoTracking()
                .Where(x => x.LinkedCartId == cartId && x.SessionType == "checkout")
                .ToListAsync(ct));
        scope.Complete();

        return candidates
            .Where(x =>
                string.Equals(x.AgentId, agentId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(x.Status, ProtocolSessionStatuses.Canceled, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.CreatedAtUtc)
            .FirstOrDefault();
    }

    public async Task<ProtocolSession> UpsertAsync(ProtocolSession session, CancellationToken ct = default)
    {
        session.UpdatedAtUtc = DateTimeOffset.UtcNow;
        var (status, invoiceId) = (session.Status, session.InvoiceId);

        const int maxRetries = 3;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            // The attempt before may have taken over a claim that has ended since
            (session.Status, session.InvoiceId) = (status, invoiceId);
            try
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var saved = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var existing = await db.ProtocolSessions.FirstOrDefaultAsync(x => x.Id == session.Id, ct);
                    if (existing == null)
                    {
                        session.ConcurrencyStamp = Guid.NewGuid().ToString();
                        db.ProtocolSessions.Add(session);
                        await db.SaveChangesAsync(ct);
                        return session;
                    }

                    var isClaimKept = KeepClaim(existing, session);
                    existing.StoreId ??= session.StoreId;
                    existing.Protocol = session.Protocol;
                    existing.SessionType = session.SessionType;
                    existing.AgentId = session.AgentId;
                    existing.ProfileUri = session.ProfileUri;
                    existing.Status = session.Status;
                    existing.LinkedCartId = session.LinkedCartId;
                    existing.InvoiceId = session.InvoiceId;
                    existing.StateJson = session.StateJson;
                    if (!isClaimKept)
                    {
                        existing.UpdatedAtUtc = session.UpdatedAtUtc;
                    }

                    existing.ExpiresAtUtc = session.ExpiresAtUtc;
                    existing.ConcurrencyStamp = Guid.NewGuid().ToString();

                    await db.SaveChangesAsync(ct);
                    return existing;
                });
                scope.Complete();
                return saved;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxRetries - 1)
            {
                logger.LogDebug("Concurrency retry {Attempt} upserting ProtocolSession {SessionId}", attempt + 1, session.Id);
            }
            catch (DbUpdateException) when (attempt < maxRetries - 1)
            {
                logger.LogDebug("Insert race retry {Attempt} upserting ProtocolSession {SessionId}", attempt + 1, session.Id);
            }
        }

        throw new InvalidOperationException($"Failed to persist protocol session '{session.Id}' after retries.");
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existing = await db.ProtocolSessions.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (existing != null)
            {
                db.ProtocolSessions.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            return true;
        });
        scope.Complete();
    }

    public async Task<int> PruneExpiredAsync(CancellationToken ct = default)
    {
        const int deleteChunkSize = 500;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7);

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            // SQLite does not translate DateTimeOffset '<' natively: project only what is needed
            // without tracking (skips large StateJson payloads) and delete in 500-ID chunks.
            var sessions = db.ProtocolSessions.AsNoTracking();
            var expired = (await (db.Database.IsSqlite() ? sessions : sessions.Where(x => x.ExpiresAtUtc < cutoff))
                    .Select(x => new { x.Id, x.ExpiresAtUtc, x.Status })
                    .ToListAsync(ct))
                .Where(x => x.ExpiresAtUtc < cutoff)
                .ToList();
            var kept = await GetStillBeingPaidAsync(
                db,
                expired
                    .Where(x => x.Status is ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying)
                    .Select(x => x.Id),
                ct);

            var totalDeleted = 0;
            foreach (var chunk in expired.Select(x => x.Id).Where(id => !kept.Contains(id)).Chunk(deleteChunkSize))
            {
                // A buyer who signed in and never paid must not find the basket of the agent as their own later.
                var ids = chunk.ToList();
                await db.Baskets
                    .Where(b => b.CustomerId != null && ids.Contains(b.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(b => b.CustomerId, (Guid?)null), ct);
                totalDeleted += await db.ProtocolSessions
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }

            return totalDeleted;
        });
        scope.Complete();
        return deleted;
    }

    /// <summary>
    /// The sessions whose payment may still arrive, however old they are. The agent must hear of the order then. A payment
    /// without a clear answer is waited for as long as its invoice is, see <see cref="UnpaidInvoiceExpirationService"/>.
    /// </summary>
    private static async Task<HashSet<Guid>> GetStillBeingPaidAsync(MerchelloDbContext db, IEnumerable<Guid> claimedIds, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        HashSet<Guid> stillBeingPaid = [];
        foreach (var id in claimedIds)
        {
            var invoices = await db.Invoices
                .AsNoTracking()
                .Include(i => i.Payments)
                .Where(i => i.BasketId == id && !i.IsDeleted)
                .ToListAsync(ct);
            if (invoices.Any(i =>
                    (PaymentAttempts.HasOpen(i) && UnpaidInvoiceExpirationService.IsWithinPendingAsyncPaymentWindow(i, now)) ||
                    (!i.IsCancelled && i.Payments?.Any(p => p.PaymentSuccess) != true)))
            {
                stillBeingPaid.Add(id);
            }
        }

        return stillBeingPaid;
    }

    public ProtocolSessionStateData DeserializeState(ProtocolSession? session)
    {
        if (string.IsNullOrWhiteSpace(session?.StateJson))
        {
            return new ProtocolSessionStateData();
        }

        try
        {
            return JsonSerializer.Deserialize<ProtocolSessionStateData>(session.StateJson, JsonOptions)
                   ?? new ProtocolSessionStateData();
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize ProtocolSession {SessionId} StateJson; falling back to empty state.", session.Id);
            return new ProtocolSessionStateData();
        }
    }

    public string SerializeState(ProtocolSessionStateData state)
        => JsonSerializer.Serialize(state, JsonOptions);

    /// <summary>
    /// A request that read the session before it was claimed must not undo the claim when it saves what it changed.
    /// </summary>
    /// <returns>True while somebody holds the claim. Its time must stay as it is: it shows how old the claim is.</returns>
    private static bool KeepClaim(ProtocolSession stored, ProtocolSession update)
    {
        var isKept = stored.Status switch
        {
            ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled => true,
            ProtocolSessionStatuses.CompleteInProgress =>
                update.Status is not (ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled),
            ProtocolSessionStatuses.BuyerIsPaying => update.Status != ProtocolSessionStatuses.Completed,
            _ => false
        };
        if (isKept)
        {
            update.Status = stored.Status;
            update.InvoiceId ??= stored.InvoiceId;
        }

        return isKept && stored.Status is ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying;
    }

    public async Task<bool> TryClaimForCompletionAsync(Guid id, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        var updatedRows = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == id &&
                            x.Status != ProtocolSessionStatuses.Completed &&
                            x.Status != ProtocolSessionStatuses.Canceled &&
                            x.Status != ProtocolSessionStatuses.CompleteInProgress &&
                            x.Status != ProtocolSessionStatuses.BuyerIsPaying)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ProtocolSessionStatuses.CompleteInProgress)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();

        return updatedRows == 1;
    }

    public async Task ReleaseCompletionClaimAsync(Guid id, string restoreStatus, CancellationToken ct = default)
    {
        // A request that read the session while somebody else was paying remembers that payment, which has ended since
        var effectiveStatus = string.IsNullOrWhiteSpace(restoreStatus) ||
                              restoreStatus is ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying
            ? ProtocolSessionStatuses.ReadyForComplete
            : restoreStatus;
        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == id && x.Status == ProtocolSessionStatuses.CompleteInProgress)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, effectiveStatus)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
    }

    public async Task<BuyerCheckoutClaim?> TryClaimForBuyerAsync(Guid id, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var stamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        var session = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var updatedRows = await db.ProtocolSessions
                .Where(x => x.Id == id &&
                            x.Status != ProtocolSessionStatuses.Completed &&
                            x.Status != ProtocolSessionStatuses.Canceled &&
                            x.Status != ProtocolSessionStatuses.CompleteInProgress)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ProtocolSessionStatuses.BuyerIsPaying)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, stamp), ct);
            return updatedRows == 1
                ? await db.ProtocolSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct)
                : null;
        });
        scope.Complete();

        return session == null ? null : new BuyerCheckoutClaim(id, stamp, CreateSource(session));
    }

    public async Task ReleaseBuyerClaimAsync(BuyerCheckoutClaim claim, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == claim.SessionId && x.ConcurrencyStamp == claim.Stamp && x.InvoiceId == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ProtocolSessionStatuses.Incomplete)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
    }

    public async Task SetBuyerInvoiceAsync(BuyerCheckoutClaim claim, Guid invoiceId, CancellationToken ct = default)
    {
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == claim.SessionId && x.Status == ProtocolSessionStatuses.BuyerIsPaying)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.InvoiceId, invoiceId)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
    }

    public async Task<bool> TryReleaseClaimAsync(ProtocolSession session, CancellationToken ct = default)
    {
        string? released = session.Status switch
        {
            ProtocolSessionStatuses.CompleteInProgress => ProtocolSessionStatuses.ReadyForComplete,
            ProtocolSessionStatuses.BuyerIsPaying => ProtocolSessionStatuses.Incomplete,
            _ => null
        };
        if (released == null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        var updatedRows = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == session.Id &&
                            x.Status == session.Status &&
                            x.ConcurrencyStamp == session.ConcurrencyStamp)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, released)
                    .SetProperty(x => x.InvoiceId, (Guid?)null)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
        return updatedRows == 1;
    }

    public async Task<bool> TryRenewCompletionClaimAsync(ProtocolSession claimed, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        // The time of a claim tells it from a later one: other requests may save the session meanwhile, but keep that time.
        using var scope = efCoreScopeProvider.CreateScope();
        var updatedRows = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == claimed.Id &&
                            x.Status == ProtocolSessionStatuses.CompleteInProgress &&
                            x.UpdatedAtUtc == claimed.UpdatedAtUtc)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
        if (updatedRows != 1)
        {
            return false;
        }

        claimed.UpdatedAtUtc = now;
        claimed.ConcurrencyStamp = newStamp;
        return true;
    }

    public async Task<bool> TryCancelAsync(ProtocolSession claimed, string stateJson, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        var updatedRows = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == claimed.Id &&
                            x.Status == ProtocolSessionStatuses.CompleteInProgress &&
                            x.UpdatedAtUtc == claimed.UpdatedAtUtc)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ProtocolSessionStatuses.Canceled)
                    .SetProperty(x => x.StateJson, stateJson)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
        return updatedRows == 1;
    }

    public async Task<bool> TryUpdateStateAsync(ProtocolSession read, string stateJson, CancellationToken ct = default)
    {
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        var updatedRows = await scope.ExecuteWriteWithContextAsync(async db =>
            await db.ProtocolSessions
                .Where(x => x.Id == read.Id && x.ConcurrencyStamp == read.ConcurrencyStamp)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.StateJson, stateJson)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();
        return updatedRows == 1;
    }

    public async Task<bool> TryCompleteAsync(Guid id, Guid invoiceId, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var newStamp = Guid.NewGuid().ToString();

        using var scope = efCoreScopeProvider.CreateScope();
        var updatedRows = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var rows = await db.ProtocolSessions
                .Where(x => x.Id == id && x.Status != ProtocolSessionStatuses.Completed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ProtocolSessionStatuses.Completed)
                    .SetProperty(x => x.InvoiceId, invoiceId)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct);

            if (rows == 1)
            {
                await UcpOrderEventFollowUp.StartAsync(db, invoiceId, UcpEventSource.OrderCreated, ct);
            }

            return rows;
        });
        scope.Complete();
        return updatedRows == 1;
    }

    private InvoiceSource CreateSource(ProtocolSession session)
    {
        var metadata = DeserializeState(session).SourceMetadata;
        return new InvoiceSource
        {
            Type = Constants.InvoiceSources.Ucp,
            SourceId = session.AgentId,
            DisplayName = metadata?.GetValueOrDefault(Constants.UcpMetadataKeys.AgentName)?.ToString() ?? session.AgentId,
            ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
            SessionId = session.Id.ToString(),
            ProfileUri = session.ProfileUri,
            Metadata = metadata
        };
    }
}
