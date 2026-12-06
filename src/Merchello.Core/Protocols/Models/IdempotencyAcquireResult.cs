namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Result returned by <see cref="Services.Interfaces.IUcpIdempotencyStore.AcquireAsync"/>.
/// </summary>
public class IdempotencyAcquireResult
{
    public required IdempotencyAcquireOutcome Outcome { get; init; }

    public string? CompositeKeyHash { get; init; }

    public int CachedStatusCode { get; init; }

    public string? CachedContentType { get; init; }

    public string? CachedResponseBody { get; init; }
}
