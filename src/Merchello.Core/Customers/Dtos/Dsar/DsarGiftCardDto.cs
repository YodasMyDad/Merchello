namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Gift card record in a DSAR export.
/// Omits another person's recipient email/name/message when the requesting customer was only the purchaser.
/// </summary>
public class DsarGiftCardDto
{
    public Guid Id { get; set; }

    public string Role { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public decimal InitialBalance { get; set; }

    public decimal CurrentBalance { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;

    public string? RecipientEmail { get; set; }

    public string? RecipientName { get; set; }

    public string? PersonalMessage { get; set; }

    public DateTime? ActivationDateUtc { get; set; }

    public DateTime? ExpirationDateUtc { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
