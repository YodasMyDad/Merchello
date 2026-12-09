namespace Merchello.Core.Mcp.Dtos;

public class McpProposalListItemDto
{
    public Guid Id { get; set; }

    public string ActionKind { get; set; } = string.Empty;

    public string Mode { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string StatusLabel { get; set; } = string.Empty;

    public string StatusCssClass { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public int AffectedCount { get; set; }

    public bool RequiresTypedConfirm { get; set; }

    public string? ConfirmationPhrase { get; set; }

    public string ReviewPath { get; set; } = string.Empty;

    public string CredentialKind { get; set; } = string.Empty;

    public string? CreatedByUserName { get; set; }

    public string? ConfirmedByUserName { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public bool IsExpired { get; set; }

    public DateTime DateCreatedUtc { get; set; }

    public DateTime? ExecutedAtUtc { get; set; }

    public List<string> RequiredPermissions { get; set; } = [];
}
