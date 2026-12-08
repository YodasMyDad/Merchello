using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services.Parameters;

public class BulkGenerateGiftCardsParameters
{
    public int Count { get; set; } = 10;
    public decimal InitialBalance { get; set; }
    public string? CurrencyCode { get; set; }
    public GiftCardType CardType { get; set; } = GiftCardType.Digital;
    public bool IsReloadable { get; set; }
    public bool ActivateImmediately { get; set; } = true;
    public bool GeneratePin { get; set; }
    public string? CodePrefix { get; set; } = "GC-";
    public string? BatchNumber { get; set; }
    public DateTime? ExpirationDate { get; set; }
    public string? PerformedBy { get; set; }
}
