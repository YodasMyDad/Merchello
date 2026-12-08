namespace Merchello.Automate.Actions.GiftCards;

public sealed class IssueGiftCardActionOutput
{
    public Guid GiftCardId { get; init; }
    public string MaskedCode { get; init; } = string.Empty;
    public decimal InitialBalance { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string? RecipientEmail { get; init; }
    public DateTime? ExpirationDateUtc { get; init; }
}
