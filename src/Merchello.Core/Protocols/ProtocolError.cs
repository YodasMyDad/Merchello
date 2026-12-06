namespace Merchello.Core.Protocols;

/// <summary>
/// Error details for protocol responses (maps to UCP REST protocol error envelope { code, content, continue_url? }).
/// </summary>
public class ProtocolError
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? ContinueUrl { get; init; }
    public IReadOnlyDictionary<string, string[]>? Details { get; init; }
}
