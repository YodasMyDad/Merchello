namespace Merchello.Core.Mcp.Protocol;

public sealed class McpToolResult
{
    public bool IsError { get; init; }

    public object? Data { get; init; }

    public string? Text { get; init; }

    public static McpToolResult Ok(object data) => new()
    {
        IsError = false,
        Data = data
    };

    public static McpToolResult Error(string code, string message, object? details = null) => new()
    {
        IsError = true,
        Data = details != null
            ? new { error = code, message, details }
            : new { error = code, message }
    };
}
