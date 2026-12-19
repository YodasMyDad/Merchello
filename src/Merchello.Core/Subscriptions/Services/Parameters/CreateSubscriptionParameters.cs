using Merchello.Core.Locality.Models;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Services.Parameters;

public class CreateSubscriptionParameters
{
    public required Guid CustomerId { get; init; }
    public required Guid ProductId { get; init; }
    public required string PaymentProviderAlias { get; init; }
    public Guid? SellingPlanId { get; init; }
    public string? PlanName { get; init; }
    public string? ProviderPlanId { get; init; }
    public string? ProviderCustomerId { get; init; }
    public string? ProviderPaymentMethodId { get; init; }
    public Guid? SavedPaymentMethodId { get; init; }
    public BillingInterval? BillingInterval { get; init; }
    public int? BillingIntervalCount { get; init; }
    public int? TrialDays { get; init; }
    public decimal? UnitAmount { get; init; }
    public string? CurrencyCode { get; init; }
    public int Quantity { get; init; } = 1;
    public Guid? InitialInvoiceId { get; init; }
    public Guid? InitialLineItemId { get; init; }
    public Guid? StoreId { get; init; }
    public DateTime? FirstBillingDateUtc { get; init; }
    public string? ReturnUrl { get; init; }
    public string? CancelUrl { get; init; }
    public bool? TaxIncludedInRenewalAmount { get; init; }
    public Guid? WarehouseId { get; init; }
    public Guid? ShippingOptionId { get; init; }
    public string? ShippingProviderKey { get; init; }
    public string? ShippingServiceCode { get; init; }
    public string? ShippingServiceName { get; init; }
    public Address? ShippingAddress { get; init; }
    public decimal? InitialShippingCost { get; init; }
}
