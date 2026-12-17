using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Dtos;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Canonical checkout state snapshot combining basket totals, shipping groups, addresses,
/// payment options, express wallet config, address lookup, and checkout upsells.
/// </summary>
public class CheckoutStateDto
{
    /// <summary>
    /// Deterministic state version hash for optimistic UI reconciliation and stale-response rejection.
    /// </summary>
    public string StateVersion { get; set; } = string.Empty;

    /// <summary>
    /// Current basket totals, line items, grouped discounts, and errors.
    /// </summary>
    public CheckoutBasketDto Basket { get; set; } = new();

    /// <summary>
    /// Shipping groups with available options, delivery-date config, and current selections.
    /// </summary>
    public List<ShippingGroupDto> ShippingGroups { get; set; } = [];

    /// <summary>
    /// Selected shipping option SelectionKeys keyed by shipping GroupId.
    /// </summary>
    public Dictionary<Guid, string> SelectedShippingOptions { get; set; } = [];

    /// <summary>
    /// Selected delivery dates keyed by shipping GroupId.
    /// </summary>
    public Dictionary<Guid, DateTime> SelectedDeliveryDates { get; set; } = [];

    /// <summary>
    /// Saved billing address (null if not yet entered).
    /// </summary>
    public AddressDto? BillingAddress { get; set; }

    /// <summary>
    /// Saved shipping address (null if not yet entered).
    /// </summary>
    public AddressDto? ShippingAddress { get; set; }

    /// <summary>
    /// Whether shipping address mirrors billing address.
    /// </summary>
    public bool ShippingSameAsBilling { get; set; } = true;

    /// <summary>
    /// Customer email address (authenticated member email when logged in).
    /// </summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Whether the customer opted into marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// Whether the store requires marketing double opt-in confirmation via email.
    /// </summary>
    public bool RequireMarketingDoubleOptIn { get; set; }

    /// <summary>
    /// Current checkout step name (e.g., "Information", "Shipping", "Payment").
    /// </summary>
    public string CurrentStep { get; set; } = "Information";

    /// <summary>
    /// Whether the basket contains any digital products (requires authenticated customer account).
    /// </summary>
    public bool HasDigitalProducts { get; set; }

    /// <summary>
    /// Whether the basket contains physical items requiring shipping.
    /// </summary>
    public bool RequiresShipping { get; set; }

    /// <summary>
    /// Whether all sellable items in the basket are digital (no shipping step required).
    /// </summary>
    public bool IsDigitalOnly { get; set; }

    /// <summary>
    /// Whether the current shopper is signed in as an Umbraco member.
    /// </summary>
    public bool IsLoggedIn { get; set; }

    /// <summary>
    /// Signed-in member email address, if authenticated.
    /// </summary>
    public string? MemberEmail { get; set; }

    /// <summary>
    /// Whether any active code-based promotional discounts exist in the store.
    /// </summary>
    public bool HasActiveCodeDiscounts { get; set; }

    /// <summary>
    /// Whether billing phone number is required during checkout.
    /// </summary>
    public bool BillingPhoneRequired { get; set; } = true;

    /// <summary>
    /// Whether the store is running in Simple Mode (hides warehouse labels and multi-warehouse jargon).
    /// </summary>
    public bool IsSimpleMode { get; set; }

    /// <summary>
    /// Effective shipping country code resolved from query, session, basket, storefront cookie, or store default.
    /// </summary>
    public string DefaultCountryCode { get; set; } = string.Empty;

    /// <summary>
    /// Effective shipping state/region code paired with DefaultCountryCode.
    /// </summary>
    public string? DefaultRegionCode { get; set; }

    /// <summary>
    /// Decimal places for the active display currency.
    /// </summary>
    public int CurrencyDecimalPlaces { get; set; } = 2;

    /// <summary>
    /// Available storefront checkout payment methods.
    /// </summary>
    public IReadOnlyCollection<PaymentMethodDto> PaymentMethods { get; set; } = [];

    /// <summary>
    /// Currently selected payment provider alias in the checkout session (if any).
    /// </summary>
    public string? SelectedPaymentProviderAlias { get; set; }

    /// <summary>
    /// Currently selected payment method alias in the checkout session (if any).
    /// </summary>
    public string? SelectedPaymentMethodAlias { get; set; }

    /// <summary>
    /// Vaulted saved payment methods for the authenticated customer.
    /// </summary>
    public List<StorefrontSavedMethodDto> SavedPaymentMethods { get; set; } = [];

    /// <summary>
    /// Whether any enabled payment provider supports saving/vaulting payment methods.
    /// </summary>
    public bool CanSavePaymentMethods { get; set; }

    /// <summary>
    /// Express checkout wallet SDK configuration (Apple Pay, Google Pay, PayPal, etc.).
    /// </summary>
    public ExpressCheckoutConfigDto? ExpressConfig { get; set; }

    /// <summary>
    /// Address lookup/autocomplete client configuration.
    /// </summary>
    public AddressLookupClientConfigDto? AddressLookup { get; set; }

    /// <summary>
    /// Checkout upsell suggestions grouped by display mode.
    /// </summary>
    public CheckoutUpsellsDto Upsells { get; set; } = new();

    /// <summary>
    /// Optional banner message shown after restoring a cart from an abandoned checkout recovery link.
    /// </summary>
    public string? RecoveryNotice { get; set; }

    /// <summary>
    /// Optional warnings surfaced during cart recovery (e.g., updated prices or unavailable items).
    /// </summary>
    public List<string> RecoveryWarnings { get; set; } = [];

    /// <summary>
    /// Gift cards applied to the active checkout session.
    /// </summary>
    public List<AppliedGiftCardDto> AppliedGiftCards { get; set; } = [];

    /// <summary>
    /// Total gift card credit applied in display currency.
    /// </summary>
    public decimal GiftCardTotal { get; set; }

    /// <summary>
    /// Formatted total gift card credit applied in display currency.
    /// </summary>
    public string FormattedGiftCardTotal { get; set; } = string.Empty;

    /// <summary>
    /// Remaining balance due after applied gift cards (in display currency).
    /// </summary>
    public decimal RemainingBalanceDue { get; set; }

    /// <summary>
    /// Formatted remaining balance due after applied gift cards.
    /// </summary>
    public string FormattedRemainingBalanceDue { get; set; } = string.Empty;

    /// <summary>
    /// True when applied gift cards cover 100% of the basket total (remaining due == 0).
    /// </summary>
    public bool IsFullyCoveredByGiftCards { get; set; }
}
