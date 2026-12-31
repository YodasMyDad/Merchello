namespace Merchello.Core.Protocols.UCP.Handlers;

/// <summary>
/// An event that could not be stored: the ID of its last try, and the time of its first.
/// </summary>
internal sealed record UnstoredUcpEvent(Guid EventId, DateTimeOffset FirstTry);
