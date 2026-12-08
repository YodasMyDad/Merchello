namespace Merchello.Core.Mcp.Protocol;

public sealed class McpDispatchResult
{
    public int HttpStatusCode { get; init; } = 200;

    public string? JsonBody { get; init; }

    public string NegotiatedProtocolVersion { get; init; } = McpProtocolConstants.DefaultProtocolVersion;

    public int? RetryAfterSeconds { get; init; }
}
