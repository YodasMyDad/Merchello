using Merchello.Core.Protocols.Models;

namespace Merchello.Core.Protocols.Services.Interfaces;

/// <summary>
/// Durable idempotency store for state-changing UCP REST operations.
/// Enforces replay protection, payload-hash conflict detection (409), and >=24h retention per UCP spec.
/// </summary>
public interface IUcpIdempotencyStore
{
    Task<IdempotencyAcquireResult> AcquireAsync(
        string protocol,
        string agentId,
        string httpMethod,
        string normalizedPath,
        string idempotencyKey,
        string requestBodySha256,
        CancellationToken ct = default);

    Task<IdempotencyAcquireResult> AcquireAsync(
        string protocol,
        string agentId,
        string httpMethod,
        string normalizedPath,
        string idempotencyKey,
        string requestBodySha256,
        Guid? storeId,
        CancellationToken ct = default) =>
        AcquireAsync(protocol, agentId, httpMethod, normalizedPath, idempotencyKey, requestBodySha256, ct);

    Task CompleteAsync(
        string compositeKeyHash,
        int statusCode,
        string? contentType,
        string? responseBody,
        CancellationToken ct = default);

    Task ReleaseInProgressAsync(
        string compositeKeyHash,
        CancellationToken ct = default);

    Task<int> PruneExpiredAsync(CancellationToken ct = default);
}
