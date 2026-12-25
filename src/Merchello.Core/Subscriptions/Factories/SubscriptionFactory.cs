using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Factories;

/// <summary>
/// Factory for creating <see cref="Subscription"/> and <see cref="SubscriptionInvoice"/> domain entities (P5.1).
/// </summary>
public class SubscriptionFactory
{
    public Subscription Create(
        Guid customerId,
        Guid productId,
        string planName,
        string paymentProviderAlias,
        string providerSubscriptionId,
        BillingInterval billingInterval,
        int billingIntervalCount,
        decimal amount,
        string currencyCode,
        int quantity = 1,
        Guid? storeId = null,
        string? providerCustomerId = null,
        string? providerPlanId = null,
        Guid? savedPaymentMethodId = null,
        decimal? amountInStoreCurrency = null,
        SubscriptionStatus status = SubscriptionStatus.Active,
        bool hasTrial = false,
        DateTime? trialEndsAt = null,
        DateTime? currentPeriodStart = null,
        DateTime? currentPeriodEnd = null,
        DateTime? nextBillingDate = null,
        Guid? sellingPlanId = null,
        Address? shippingAddress = null)
    {
        var now = DateTime.UtcNow;
        var intervalCount = Math.Max(1, billingIntervalCount);
        var periodStart = currentPeriodStart ?? now;
        var periodEnd = currentPeriodEnd ?? ComputeNextPeriodDate(periodStart, billingInterval, intervalCount);

        return new Subscription
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            CustomerId = customerId,
            ProductId = productId,
            SellingPlanId = sellingPlanId,
            PlanName = planName.Trim().Truncate(200),
            PaymentProviderAlias = paymentProviderAlias.Trim().ToLowerInvariant(),
            ProviderSubscriptionId = providerSubscriptionId.Trim(),
            ProviderCustomerId = string.IsNullOrWhiteSpace(providerCustomerId) ? null : providerCustomerId.Trim(),
            ProviderPlanId = string.IsNullOrWhiteSpace(providerPlanId) ? null : providerPlanId.Trim(),
            SavedPaymentMethodId = savedPaymentMethodId,
            ShippingAddress = shippingAddress,
            Status = status,
            BillingInterval = billingInterval,
            BillingIntervalCount = intervalCount,
            Amount = amount,
            CurrencyCode = string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant(),
            AmountInStoreCurrency = amountInStoreCurrency,
            Quantity = Math.Max(1, quantity),
            HasTrial = hasTrial,
            TrialEndsAt = trialEndsAt,
            CurrentPeriodStart = periodStart,
            CurrentPeriodEnd = periodEnd,
            NextBillingDate = nextBillingDate ?? (hasTrial && trialEndsAt.HasValue ? trialEndsAt : periodEnd),
            DateCreated = now,
            DateUpdated = now
        };
    }

    public SubscriptionInvoice CreateSubscriptionInvoice(
        Guid subscriptionId,
        Guid invoiceId,
        DateTime periodStart,
        DateTime periodEnd,
        string? providerInvoiceId = null) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            SubscriptionId = subscriptionId,
            InvoiceId = invoiceId,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            ProviderInvoiceId = string.IsNullOrWhiteSpace(providerInvoiceId) ? null : providerInvoiceId.Trim(),
            DateCreated = DateTime.UtcNow
        };

    public static DateTime ComputeNextPeriodDate(DateTime fromUtc, BillingInterval interval, int intervalCount)
    {
        var count = Math.Max(1, intervalCount);
        return interval switch
        {
            BillingInterval.Daily => fromUtc.AddDays(count),
            BillingInterval.Weekly => fromUtc.AddDays(7 * count),
            BillingInterval.Monthly => fromUtc.AddMonths(count),
            BillingInterval.Yearly => fromUtc.AddYears(count),
            _ => fromUtc.AddMonths(count)
        };
    }
}
