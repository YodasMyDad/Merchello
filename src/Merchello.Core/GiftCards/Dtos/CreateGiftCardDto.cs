using System.ComponentModel.DataAnnotations;
using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Dtos;

public class CreateGiftCardDto
{
    [Range(0.01, 1000000)]
    public decimal InitialBalance { get; set; }

    public string? CurrencyCode { get; set; }
    public GiftCardType CardType { get; set; } = GiftCardType.Digital;
    public bool IsReloadable { get; set; }
    public bool ActivateImmediately { get; set; } = true;
    public bool GeneratePin { get; set; }
    public string? CustomCode { get; set; }
    public string? CodePrefix { get; set; }
    public string? Pin { get; set; }
    public Guid? IssuedToCustomerId { get; set; }
    public string? RecipientEmail { get; set; }
    public string? RecipientName { get; set; }
    public string? PersonalMessage { get; set; }
    public DateTime? ExpirationDate { get; set; }
    public string? PhysicalCardNumber { get; set; }
    public string? BatchNumber { get; set; }
}
