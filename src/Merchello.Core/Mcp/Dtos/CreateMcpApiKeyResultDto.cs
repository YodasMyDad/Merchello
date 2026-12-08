namespace Merchello.Core.Mcp.Dtos;

public class CreateMcpApiKeyResultDto
{
    public McpApiKeyDto ApiKey { get; set; } = new();

    /// <summary>
    /// One-time plaintext API key (<c>mch_live_...</c>). Never retrievable again after creation.
    /// </summary>
    public string PlaintextKey { get; set; } = string.Empty;
}
