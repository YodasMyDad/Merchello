using System.Text.Json.Serialization;
using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services.Parameters;

/// <summary>
/// Stored in CheckoutSession to track each gift card applied during split-tender checkout.
/// </summary>
public class AppliedGiftCardSessionItem
{
    public Guid GiftCardId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string? Pin { get; set; }

    /// <summary>
    /// Set only for cards rebuilt from an invoice's reserved coverage, where the PIN is no longer available.
    /// </summary>
    [JsonIgnore]
    public bool IsPinPreVerified { get; set; }

    public string MaskedCode { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public GiftCardType CardType { get; set; } = GiftCardType.Digital;
    public decimal AppliedAmount { get; set; }
    public decimal AvailableBalance { get; set; }
    /// <summary>
    /// Optional explicit cap requested by the customer when applying the gift card.
    /// Null means the customer applied the full available balance (scales up if basket total grows).
    /// </summary>
    public decimal? MaxApplyAmount { get; set; }

    /// <summary>
    /// When applied via authenticated 1-click account Store Credit, binds the session entry to that
    /// customer ID so signing out or switching accounts automatically prunes it. Never serialized publicly.
    /// </summary>
    public Guid? OwnerCustomerId { get; set; }
}
