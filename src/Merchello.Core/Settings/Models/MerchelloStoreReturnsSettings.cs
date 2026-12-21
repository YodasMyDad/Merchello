namespace Merchello.Core.Settings.Models;

/// <summary>
/// Store-scoped settings for Returns, Exchanges, and Item-Level Refunds (RMA).
/// </summary>
public class MerchelloStoreReturnsSettings
{
    /// <summary>
    /// Enables customer self-service return requests in the Account Portal.
    /// </summary>
    public bool EnableCustomerSelfServiceReturns { get; set; } = true;

    /// <summary>
    /// Number of days after order/delivery that a customer can request a return. Set to 0 for no time limit.
    /// </summary>
    public int ReturnWindowDays { get; set; } = 30;

    /// <summary>
    /// When true, customer self-service returns require the order to be shipped or completed.
    /// </summary>
    public bool RequireShippedForSelfService { get; set; } = true;

    /// <summary>
    /// Default restocking fee percentage (0-100) pre-filled during backoffice refund settlement.
    /// </summary>
    public decimal DefaultRestockingFeePercentage { get; set; }

    /// <summary>
    /// Allows refund to original payment method as a return resolution option.
    /// </summary>
    public bool AllowRefundResolution { get; set; } = true;

    /// <summary>
    /// Allows Store Credit (reloadable gift card) as a return resolution option.
    /// </summary>
    public bool AllowStoreCreditResolution { get; set; } = true;

    /// <summary>
    /// Allows Exchange as a return resolution option.
    /// </summary>
    public bool AllowExchangeResolution { get; set; } = true;

    /// <summary>
    /// Default state for automatic restocking of resellable items during inspection/receipt.
    /// </summary>
    public bool AutoRestockResellableByDefault { get; set; } = true;

    /// <summary>
    /// Optional return warehouse/shipping address included in Return Approved emails (falls back to StoreAddress).
    /// </summary>
    public string? ReturnAddressOverride { get; set; }
}
