namespace Merchello.Core.Mcp.Protocol;

public static class McpProtocolConstants
{
    public const string DefaultProtocolVersion = "2025-03-26";
    public const string ProtocolVersion20250618 = "2025-06-18";
    public const string LatestProtocolVersion = "2025-11-25";
    public const string ServerName = "merchello";

    public static IReadOnlyList<string> SupportedProtocolVersions { get; } =
    [
        LatestProtocolVersion,
        ProtocolVersion20250618,
        DefaultProtocolVersion
    ];

    public static bool SupportsStructuredContent(string? protocolVersion) =>
        !string.IsNullOrWhiteSpace(protocolVersion) &&
        !string.Equals(protocolVersion.Trim(), DefaultProtocolVersion, StringComparison.Ordinal);

    public static string ServerVersion { get; } =
        typeof(McpProtocolConstants).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";

    // JSON-RPC 2.0 Error Codes
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int QuotaExceeded = -32001;
    public const int Forbidden = -32003;
}
