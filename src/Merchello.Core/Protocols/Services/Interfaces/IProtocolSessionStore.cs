using Merchello.Core.Protocols.Models;

namespace Merchello.Core.Protocols.Services.Interfaces;

/// <summary>
/// Durable persistence for stateless commerce protocol sessions (checkout sessions and carts).
/// </summary>
public interface IProtocolSessionStore
{
    Task<ProtocolSession?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<ProtocolSession?> FindActiveCheckoutByCartIdAsync(Guid cartId, string agentId, CancellationToken ct = default);

    Task<ProtocolSession> UpsertAsync(ProtocolSession session, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);

    Task<int> PruneExpiredAsync(CancellationToken ct = default);

    ProtocolSessionStateData DeserializeState(ProtocolSession? session);

    string SerializeState(ProtocolSessionStateData state);

    /// <summary>
    /// Atomically claims an active protocol session for completion by transitioning its status to
    /// <see cref="ProtocolSessionStatuses.CompleteInProgress"/> when it is not already completed,
    /// canceled, or in-progress. Returns <c>true</c> if this caller won the exclusive completion claim.
    /// </summary>
    Task<bool> TryClaimForCompletionAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult(true);

    /// <summary>
    /// Releases a previously acquired completion claim after a pre-payment failure, restoring the session
    /// from <see cref="ProtocolSessionStatuses.CompleteInProgress"/> back to <paramref name="restoreStatus"/>.
    /// </summary>
    Task ReleaseCompletionClaimAsync(Guid id, string restoreStatus, CancellationToken ct = default)
        => Task.CompletedTask;
}
