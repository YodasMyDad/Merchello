namespace Merchello.Core.Mcp.Dtos;

public class McpSelfTestResultDto
{
    public bool Succeeded { get; set; }

    public string ProtocolVersion { get; set; } = string.Empty;

    public string ServerName { get; set; } = string.Empty;

    public string ServerVersion { get; set; } = string.Empty;

    public int ToolCount { get; set; }

    public int ResourceCount { get; set; }

    public int ResourceTemplateCount { get; set; }

    public int PromptCount { get; set; }

    public string? ErrorMessage { get; set; }

    public List<string> Steps { get; set; } = [];
}
