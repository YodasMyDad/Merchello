using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Summary of a subscription associated with a customer for the Customer Detail workspace.
/// </summary>
public class CustomerSubscriptionSummaryDto
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public SubscriptionStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public BillingInterval BillingInterval { get; set; }
    public int BillingIntervalCount { get; set; }
    public int Quantity { get; set; }
    public DateTime? NextBillingDate { get; set; }
    public DateTime? CurrentPeriodEnd { get; set; }
    public bool IsPaused { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public string PaymentProviderAlias { get; set; } = string.Empty;
    public DateTime DateCreated { get; set; }
}
