using Merchello.Core.Checkout.Dtos;

namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Line item in basket with multi-currency support
/// </summary>
public class StorefrontLineItemDto
{
    public Guid Id { get; set; }
    public string Sku { get; set; } = "";

    /// <summary>
    /// The variant name (e.g., "S-Grey"). Kept for backward compatibility.
    /// For display, prefer ProductRootName with SelectedOptions.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The root product name (e.g., "Premium V-Neck").
    /// </summary>
    public string ProductRootName { get; set; } = "";

    /// <summary>
    /// Selected options for this variant (e.g., Color: Grey, Size: S).
    /// </summary>
    public List<SelectedOptionDto> SelectedOptions { get; set; } = [];

    public int Quantity { get; set; }

    // Store currency amounts
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    public string FormattedUnitPrice { get; set; } = "";
    public string FormattedLineTotal { get; set; } = "";

    // Display amounts (in customer's selected currency)
    public decimal DisplayUnitPrice { get; set; }
    public decimal DisplayLineTotal { get; set; }
    public string FormattedDisplayUnitPrice { get; set; } = "";
    public string FormattedDisplayLineTotal { get; set; } = "";
    public decimal DisplayUnitPriceWithAddons { get; set; }
    public decimal DisplayLineTotalWithAddons { get; set; }
    public string FormattedDisplayUnitPriceWithAddons { get; set; } = "";
    public string FormattedDisplayLineTotalWithAddons { get; set; } = "";

    // Tax info (for tax-inclusive display calculations)
    public decimal TaxRate { get; set; }
    public bool IsTaxable { get; set; }

    public string LineItemType { get; set; } = "";
    public string? DependentLineItemSku { get; set; }
    public string? ParentLineItemId { get; set; }

    /// <summary>
    /// True when this line item was automatically added by an upsell rule (e.g., package protection).
    /// </summary>
    public bool IsAutoAdded { get; set; }

    /// <summary>
    /// The upsell rule ID that auto-added this item, if applicable.
    /// </summary>
    public Guid? AutoAddedByUpsellRuleId { get; set; }

    /// <summary>
    /// The product in the basket that made the rule add one unit of this item. Null when the rule looks at the basket's
    /// value, or when that product is no longer in the basket.
    /// </summary>
    public string? AutoAddedForProductName { get; set; }

    /// <summary>
    /// Customer-supplied personalization properties (P5.3). Never includes server-only ProtectedExtendedData.
    /// </summary>
    public Dictionary<string, string>? CustomProperties { get; set; }

    /// <summary>True when this line item represents a recurring subscription product (P5.1).</summary>
    public bool IsSubscription { get; set; }

    /// <summary>Recurring billing interval label when IsSubscription is true (P5.1).</summary>
    public string? SubscriptionBillingInterval { get; set; }

    /// <summary>Recurring billing interval count when IsSubscription is true (P5.1).</summary>
    public int? SubscriptionBillingIntervalCount { get; set; }

    /// <summary>Optional free trial length in days when IsSubscription is true.</summary>
    public int? SubscriptionTrialDays { get; set; }

    /// <summary>Selected Subscribe &amp; Save selling plan ID when purchased via a selling plan.</summary>
    public Guid? SellingPlanId { get; set; }

    /// <summary>Selected Subscribe &amp; Save selling plan display name.</summary>
    public string? SellingPlanName { get; set; }

    /// <summary>True when this subscription line is a $0 upfront free trial requiring a vaulted payment method.</summary>
    public bool IsZeroUpfrontTrial { get; set; }

    /// <summary>Recurring unit price in display currency after trial.</summary>
    public decimal? DisplayRecurringUnitPrice { get; set; }

    /// <summary>Formatted recurring unit price in display currency.</summary>
    public string? FormattedDisplayRecurringUnitPrice { get; set; }

    /// <summary>Recurring line total in display currency after trial.</summary>
    public decimal? DisplayRecurringLineTotal { get; set; }

    /// <summary>Formatted recurring line total in display currency.</summary>
    public string? FormattedDisplayRecurringLineTotal { get; set; }

    /// <summary>
    /// How renewals of a physical product are delivered: <c>"Free"</c>, <c>"Charged"</c> on top of the recurring price, or
    /// <c>"InPlanPrice"</c>. Null for a digital product.
    /// </summary>
    public string? RenewalShipping { get; set; }

    /// <summary>Optional resolved thumbnail image URL for the product line item.</summary>
    public string? ImageUrl { get; set; }

    /// <summary>True when this line item is fulfilled via backorder capacity.</summary>
    public bool IsBackorder { get; set; }

    /// <summary>True when this line item represents a pre-order product.</summary>
    public bool IsPreOrder { get; set; }

    /// <summary>Optional expected release / ship date (UTC) for backordered or pre-order items.</summary>
    public DateTime? ExpectedReleaseDateUtc { get; set; }
}
