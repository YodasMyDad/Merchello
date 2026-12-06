namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Outcome of attempting to acquire an idempotency key slot for a state-changing protocol request.
/// </summary>
public enum IdempotencyAcquireOutcome
{
    /// <summary>
    /// Caller acquired the key and should execute the request, then persist the response.
    /// </summary>
    Acquired,

    /// <summary>
    /// A completed response already exists for this key with a matching request body hash; replay it.
    /// </summary>
    ReplayCached,

    /// <summary>
    /// The idempotency key was already used with a different request payload (HTTP 409 idempotency_conflict).
    /// </summary>
    PayloadMismatch,

    /// <summary>
    /// Another request with the same key and matching payload is currently executing (HTTP 409).
    /// </summary>
    InProgress
}
