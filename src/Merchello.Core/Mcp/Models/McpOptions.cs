namespace Merchello.Core.Mcp.Models;

/// <summary>
/// Infrastructure-level MCP options bound from <c>Merchello:Mcp</c> in appsettings.json.
/// </summary>
public class McpOptions
{
    /// <summary>
    /// Host-level kill switch. When <see langword="false"/>, MCP and MCP OAuth endpoints
    /// stay disabled regardless of the Backoffice store toggle.
    /// </summary>
    public bool AllowEnable { get; set; } = true;

    /// <summary>
    /// Explicit host opt-in allowing in-process Backoffice AI Copilot (<c>Merchello.AI</c>) tools
    /// to stage and execute write proposals even when external MCP HTTP endpoints are disabled for the store.
    /// Defaults to <see langword="false"/> so Copilot write proposals follow the store's MCP enablement
    /// and <c>AllowWriteProposals</c> policy unless explicitly enabled by the host.
    /// </summary>
    public bool AllowCopilotWriteProposals { get; set; }

    public int ProposalTtlMinutes { get; set; } = 15;

    public int AuthorizeRequestTtlMinutes { get; set; } = 5;

    public int AuthCodeTtlSeconds { get; set; } = 60;

    public int AccessTokenTtlMinutes { get; set; } = 60;

    public int RefreshTokenTtlDays { get; set; } = 30;

    public int MaxPayloadBytes { get; set; } = 524_288;

    public int MaxImportCsvBytes { get; set; } = 5_242_880;

    public int MaxExecutionsPerHour { get; set; } = 20;

    public int MaxAffectedRecordsPerDay { get; set; } = 500;
}
