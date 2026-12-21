using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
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

        const int maxRetries = 3;
        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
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

                    existing.StoreId ??= session.StoreId;
                    existing.Protocol = session.Protocol;
                    existing.SessionType = session.SessionType;
                    existing.AgentId = session.AgentId;
                    existing.ProfileUri = session.ProfileUri;
                    existing.Status = session.Status;
                    existing.LinkedCartId = session.LinkedCartId;
                    existing.InvoiceId = session.InvoiceId;
                    existing.StateJson = session.StateJson;
                    existing.UpdatedAtUtc = session.UpdatedAtUtc;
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
            if (!db.Database.IsSqlite())
            {
                return await db.ProtocolSessions
                    .Where(x => x.ExpiresAtUtc < cutoff)
                    .ExecuteDeleteAsync(ct);
            }

            // SQLite does not translate DateTimeOffset '<' natively: project only Id + ExpiresAtUtc
            // without tracking (skips large StateJson payloads) and delete in 500-ID chunks.
            var candidates = await db.ProtocolSessions
                .AsNoTracking()
                .Select(x => new { x.Id, x.ExpiresAtUtc })
                .ToListAsync(ct);

            var expiredIds = candidates
                .Where(x => x.ExpiresAtUtc < cutoff)
                .Select(x => x.Id)
                .ToList();

            if (expiredIds.Count == 0)
            {
                return 0;
            }

            var totalDeleted = 0;
            foreach (var chunk in expiredIds.Chunk(deleteChunkSize))
            {
                var ids = chunk.ToList();
                totalDeleted += await db.ProtocolSessions
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }

            return totalDeleted;
        });
        scope.Complete();
        return deleted;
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
                            x.Status != ProtocolSessionStatuses.CompleteInProgress)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, ProtocolSessionStatuses.CompleteInProgress)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.ConcurrencyStamp, newStamp), ct));
        scope.Complete();

        return updatedRows == 1;
    }

    public async Task ReleaseCompletionClaimAsync(Guid id, string restoreStatus, CancellationToken ct = default)
    {
        var effectiveStatus = string.IsNullOrWhiteSpace(restoreStatus)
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
}
