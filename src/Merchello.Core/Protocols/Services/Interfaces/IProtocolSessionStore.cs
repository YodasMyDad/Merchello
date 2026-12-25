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

    /// <summary>
    /// Claims a session for the buyer, who starts to pay on the checkout page. The other half of
    /// <see cref="TryClaimForCompletionAsync"/>: only one of the two can win. The buyer can claim again for a next try.
    /// </summary>
    /// <returns>The claim, or null when the agent is paying or has paid, or the session was canceled.</returns>
    Task<BuyerCheckoutClaim?> TryClaimForBuyerAsync(Guid id, CancellationToken ct = default)
        => Task.FromResult<BuyerCheckoutClaim?>(null);

    /// <summary>
    /// Gives the session back to the agent, when no invoice was created and nobody claimed it again.
    /// </summary>
    Task ReleaseBuyerClaimAsync(BuyerCheckoutClaim claim, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// Remembers the invoice that the buyer is going to pay.
    /// </summary>
    Task SetBuyerInvoiceAsync(BuyerCheckoutClaim claim, Guid invoiceId, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// Ends the claim of an agent or a buyer that is known to have charged nothing, so that the session can be paid again.
    /// </summary>
    /// <param name="session">The session as it was read. Nothing changes when it was changed since.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True for the one caller that ended it.</returns>
    Task<bool> TryReleaseClaimAsync(ProtocolSession session, CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Makes sure, right before a step that cannot be undone, that a claim from
    /// <see cref="TryClaimForCompletionAsync"/> was not taken over because it looked abandoned, and starts its time again.
    /// </summary>
    /// <param name="claimed">The session as it was read after it was claimed. It gets the new time, so it can be renewed again.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> TryRenewCompletionClaimAsync(ProtocolSession claimed, CancellationToken ct = default)
        => Task.FromResult(true);

    /// <summary>
    /// Cancels a session in one step with the check that the claim from <see cref="TryClaimForCompletionAsync"/> was not
    /// taken over because it looked abandoned.
    /// </summary>
    /// <param name="claimed">The session as it was read after it was claimed.</param>
    /// <param name="stateJson">The state to store with it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False, and nothing changes, when somebody else has the session.</returns>
    async Task<bool> TryCancelAsync(ProtocolSession claimed, string stateJson, CancellationToken ct = default)
    {
        if (!await TryRenewCompletionClaimAsync(claimed, ct))
        {
            return false;
        }

        claimed.Status = ProtocolSessionStatuses.Canceled;
        claimed.StateJson = stateJson;
        await UpsertAsync(claimed, ct);
        return true;
    }

    /// <summary>
    /// Stores another state for a session, unless somebody changed the session since it was read. Its status and times stay.
    /// </summary>
    /// <param name="read">The session as it was read.</param>
    /// <param name="stateJson">The state to store.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False, and nothing changes, when the session was changed. Read it again then.</returns>
    async Task<bool> TryUpdateStateAsync(ProtocolSession read, string stateJson, CancellationToken ct = default)
    {
        read.StateJson = stateJson;
        await UpsertAsync(read, ct);
        return true;
    }

    /// <summary>
    /// Completes a session whose order was paid after the agent's last request.
    /// </summary>
    /// <returns>True for the one caller that completed it.</returns>
    Task<bool> TryCompleteAsync(Guid id, Guid invoiceId, CancellationToken ct = default)
        => Task.FromResult(false);
}
