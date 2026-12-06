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
}
