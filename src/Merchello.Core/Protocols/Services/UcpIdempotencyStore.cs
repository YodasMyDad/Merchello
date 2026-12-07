using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Data;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.Services;

/// <summary>
/// Database-backed durable idempotency store implementing UCP Replay Protection requirements:
/// 48-hour retention (>= 24h minimum), atomic single-flight lock via unique index,
/// cached response replay on identical body hash, and 409 conflict on payload hash mismatch.
/// </summary>
public class UcpIdempotencyStore(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ILogger<UcpIdempotencyStore> logger) : IUcpIdempotencyStore
{
    private const string StateInProgress = "in_progress";
    private const string StateCompleted = "completed";
    private static readonly TimeSpan RetentionPeriod = TimeSpan.FromHours(48);
    private static readonly TimeSpan StaleInProgressThreshold = TimeSpan.FromMinutes(2);

    public async Task<IdempotencyAcquireResult> AcquireAsync(
        string protocol,
        string agentId,
        string httpMethod,
        string normalizedPath,
        string idempotencyKey,
        string requestBodySha256,
        CancellationToken ct = default)
    {
        var compositeKeyHash = ComputeCompositeKeyHash(protocol, agentId, httpMethod, normalizedPath, idempotencyKey);
        var now = DateTimeOffset.UtcNow;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await GetByHashAsync(compositeKeyHash, ct);
            if (existing != null)
            {
                var isExpired = existing.ExpiresAtUtc <= now;
                var isStaleInProgress = string.Equals(existing.State, StateInProgress, StringComparison.Ordinal) &&
                                        existing.CreatedAtUtc.Add(StaleInProgressThreshold) <= now;

                if (isExpired || isStaleInProgress)
                {
                    await DeleteByHashAsync(compositeKeyHash, ct);
                }
                else
                {
                    if (!string.Equals(existing.RequestBodyHash, requestBodySha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new IdempotencyAcquireResult
                        {
                            Outcome = IdempotencyAcquireOutcome.PayloadMismatch,
                            CompositeKeyHash = compositeKeyHash
                        };
                    }

                    if (string.Equals(existing.State, StateCompleted, StringComparison.Ordinal))
                    {
                        return new IdempotencyAcquireResult
                        {
                            Outcome = IdempotencyAcquireOutcome.ReplayCached,
                            CompositeKeyHash = compositeKeyHash,
                            CachedStatusCode = existing.StatusCode,
                            CachedContentType = existing.ResponseContentType,
                            CachedResponseBody = existing.ResponseBody
                        };
                    }

                    return new IdempotencyAcquireResult
                    {
                        Outcome = IdempotencyAcquireOutcome.InProgress,
                        CompositeKeyHash = compositeKeyHash
                    };
                }
            }

            var record = new ProtocolIdempotencyRecord
            {
                CompositeKeyHash = compositeKeyHash,
                Protocol = protocol,
                AgentId = agentId,
                HttpMethod = httpMethod.ToUpperInvariant(),
                RequestPath = normalizedPath,
                IdempotencyKey = idempotencyKey,
                RequestBodyHash = requestBodySha256,
                State = StateInProgress,
                StatusCode = 0,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.Add(RetentionPeriod)
            };

            try
            {
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWithContextAsync<bool>(async db =>
                {
                    db.ProtocolIdempotencyRecords.Add(record);
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();

                return new IdempotencyAcquireResult
                {
                    Outcome = IdempotencyAcquireOutcome.Acquired,
                    CompositeKeyHash = compositeKeyHash
                };
            }
            catch (DbUpdateException ex)
            {
                logger.LogDebug(
                    ex,
                    "Concurrent idempotency key acquisition detected for key hash {CompositeKeyHash}",
                    compositeKeyHash);
                // Loop once more to read the winning row and return ReplayCached / PayloadMismatch / InProgress.
            }
        }

        // One final read after concurrent insert
        var finalRecord = await GetByHashAsync(compositeKeyHash, ct);
        if (finalRecord != null)
        {
            if (!string.Equals(finalRecord.RequestBodyHash, requestBodySha256, StringComparison.OrdinalIgnoreCase))
            {
                return new IdempotencyAcquireResult
                {
                    Outcome = IdempotencyAcquireOutcome.PayloadMismatch,
                    CompositeKeyHash = compositeKeyHash
                };
            }

            if (string.Equals(finalRecord.State, StateCompleted, StringComparison.Ordinal))
            {
                return new IdempotencyAcquireResult
                {
                    Outcome = IdempotencyAcquireOutcome.ReplayCached,
                    CompositeKeyHash = compositeKeyHash,
                    CachedStatusCode = finalRecord.StatusCode,
                    CachedContentType = finalRecord.ResponseContentType,
                    CachedResponseBody = finalRecord.ResponseBody
                };
            }
        }

        return new IdempotencyAcquireResult
        {
            Outcome = IdempotencyAcquireOutcome.InProgress,
            CompositeKeyHash = compositeKeyHash
        };
    }

    public async Task CompleteAsync(
        string compositeKeyHash,
        int statusCode,
        string? contentType,
        string? responseBody,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var record = await db.ProtocolIdempotencyRecords
                .FirstOrDefaultAsync(x => x.CompositeKeyHash == compositeKeyHash, ct);
            if (record == null)
            {
                return false;
            }

            record.State = StateCompleted;
            record.StatusCode = statusCode;
            record.ResponseContentType = contentType;
            record.ResponseBody = responseBody;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();
    }

    public async Task ReleaseInProgressAsync(
        string compositeKeyHash,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var record = await db.ProtocolIdempotencyRecords
                .FirstOrDefaultAsync(x => x.CompositeKeyHash == compositeKeyHash && x.State == StateInProgress, ct);
            if (record != null)
            {
                db.ProtocolIdempotencyRecords.Remove(record);
                await db.SaveChangesAsync(ct);
            }
            return true;
        });
        scope.Complete();
    }

    public async Task<int> PruneExpiredAsync(CancellationToken ct = default)
    {
        const int deleteChunkSize = 500;
        var now = DateTimeOffset.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWithContextAsync(async db =>
        {
            // Project only Id + ExpiresAtUtc without tracking (skips ResponseBodyJson payloads),
            // filter DateTimeOffset in memory for SQLite provider compatibility,
            // and delete in 500-ID chunks via ExecuteDeleteAsync.
            var candidates = await db.ProtocolIdempotencyRecords
                .AsNoTracking()
                .Select(x => new { x.Id, x.ExpiresAtUtc })
                .ToListAsync(ct);

            var expiredIds = candidates
                .Where(x => x.ExpiresAtUtc <= now)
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
                totalDeleted += await db.ProtocolIdempotencyRecords
                    .Where(x => ids.Contains(x.Id))
                    .ExecuteDeleteAsync(ct);
            }

            return totalDeleted;
        });
        scope.Complete();
        return deleted;
    }

    private async Task<ProtocolIdempotencyRecord?> GetByHashAsync(string compositeKeyHash, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var record = await scope.ExecuteWithContextAsync(async db =>
            await db.ProtocolIdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.CompositeKeyHash == compositeKeyHash, ct));
        scope.Complete();
        return record;
    }

    private async Task DeleteByHashAsync(string compositeKeyHash, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var record = await db.ProtocolIdempotencyRecords
                .FirstOrDefaultAsync(x => x.CompositeKeyHash == compositeKeyHash, ct);
            if (record != null)
            {
                db.ProtocolIdempotencyRecords.Remove(record);
                await db.SaveChangesAsync(ct);
            }
            return true;
        });
        scope.Complete();
    }

    public static string ComputeCompositeKeyHash(
        string protocol,
        string agentId,
        string httpMethod,
        string normalizedPath,
        string idempotencyKey)
    {
        var raw = $"{protocol.Trim().ToLowerInvariant()}|{agentId.Trim().ToLowerInvariant()}|{httpMethod.Trim().ToUpperInvariant()}|{normalizedPath.Trim().ToLowerInvariant()}|{idempotencyKey.Trim()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public static string ComputeBodySha256(ReadOnlySpan<byte> bodyBytes)
        => Convert.ToHexString(SHA256.HashData(bodyBytes)).ToLowerInvariant();
}
