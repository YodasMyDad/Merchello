namespace Merchello.Core.Mcp.Dtos;

public class CompleteProviderHandoffDto
{
    /// <summary>
    /// Sensitive fields (and optional overrides) entered directly by the merchant in Umbraco Backoffice.
    /// Never stored in <c>McpActionProposal</c> or <c>AuditTrailEntries</c>.
    /// </summary>
    public Dictionary<string, string> SecretFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? TypedConfirmation { get; set; }

    public bool? EnableAfterSave { get; set; }

    public bool? IsTestMode { get; set; }
}
