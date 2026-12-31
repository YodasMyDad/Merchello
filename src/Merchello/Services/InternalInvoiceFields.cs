using System.Collections.Frozen;
using Merchello.Core;
using Merchello.Core.Payments.Services;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Tax.Models;
using Merchello.Core.Upsells.Services;

namespace Merchello.Services;

/// <summary>
/// The fields in an invoice's ExtendedData in which Merchello keeps its own records: payments, refunds and links that are
/// under way, gift card coverage, tax and unfinished work. Staff edit the fields that a shop adds itself in the same place,
/// so this list decides which ones are not theirs to change.
/// </summary>
internal static class InternalInvoiceFields
{
    private static readonly string[] Prefixes = ["Merchello:", "PaymentLink:", "InvoiceReminder:", "DataSync:"];

    /// <summary>The single fields. Everything that starts with one of a few prefixes, such as "Merchello:", comes on top.</summary>
    internal static readonly FrozenSet<string> Names = new[]
    {
        // Payments, refunds and orders that are under way
        RefundAttempts.Key,
        PaymentAttempts.Key,
        PaymentAccounts.Key,
        PaymentGatewayReferences.Key,
        CaptureAttempts.Key,
        CancelledAuthorizations.Key,
        TestModePayments.Key,
        InFlightPayment.FailureKey,
        InFlightPayment.SessionsKey,
        CheckoutPaymentStateFingerprint.ExtendedDataKey,
        Constants.ExtendedDataKeys.AcceptedWithoutPayment,
        Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc,
        Constants.ExtendedDataKeys.PendingPaymentProviderAlias,
        Constants.ExtendedDataKeys.PendingPaymentTransactionId,
        Constants.ExtendedDataKeys.PendingGiftCardCoverage,
        Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias,
        Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias,
        Constants.ExtendedDataKeys.CheckoutBasketHash,
        Constants.ExtendedDataKeys.CancelledByExpirationJob,
        Constants.ExtendedDataKeys.LatePaymentAfterExpiration,
        Constants.ExtendedDataKeys.LatePaymentReceivedUtc,
        Constants.ExtendedDataKeys.NotificationsPublished,
        ProviderInvoiceId,

        // Whose order it is and where it comes from
        Constants.ExtendedDataKeys.AssignedToCustomerByStaff,
        Constants.ExtendedDataKeys.PlacedWithoutAccount,
        Constants.ExtendedDataKeys.PlacedWithOtherAddress,
        Constants.ExtendedDataKeys.DraftOrderId,
        Constants.ExtendedDataKeys.DraftOrderNumber,

        // Amounts and tax
        AppliedPriceAdjustments,
        Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount,
        Constants.ExtendedDataKeys.HomeTaxRates,
        Constants.ExtendedDataKeys.IsTaxExempt,
        Constants.ExtendedDataKeys.TaxExemptionNumber,
        Constants.ExtendedDataKeys.EffectiveShippingTaxRate,
        Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride,
        Constants.ExtendedDataKeys.TaxIsEstimated,
        Constants.ExtendedDataKeys.TaxEstimationReason,
        Constants.ExtendedDataKeys.TaxProviderAlias,
        Constants.ExtendedDataKeys.TaxProviderTransactionId,
        Constants.ExtendedDataKeys.TaxProviderRecordedTransactionId,
        Constants.ExtendedDataKeys.TaxProviderCommittedAtUtc,
        Constants.ExtendedDataKeys.TaxProviderVoidedAtUtc,
        Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds,
        TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax,
        TaxLifecycleExtendedDataKeys.ProviderTotalTax,
        TaxLifecycleExtendedDataKeys.ProviderShippingTax,
        TaxLifecycleExtendedDataKeys.ProviderNetShipping,
        TaxLifecycleExtendedDataKeys.ProviderCoveredTotal,
        TaxLifecycleExtendedDataKeys.CommittedFingerprint,
        TaxLifecycleExtendedDataKeys.CommittedAmounts,
        TaxLifecycleExtendedDataKeys.ReturnedTotal,
        TaxLifecycleExtendedDataKeys.PaidInPart,
        TaxLifecycleExtendedDataKeys.AmendmentSequence,
        TaxLifecycleExtendedDataKeys.ReconciliationRequired,
        TaxLifecycleExtendedDataKeys.RetryAtUtc,
        TaxLifecycleExtendedDataKeys.RetryAttempts,
        TaxLifecycleExtendedDataKeys.OpenRequest,
        TaxLifecycleExtendedDataKeys.NotRecordedByProvider,
        TaxLifecycleExtendedDataKeys.CollectedWithoutProvider,
        TaxLifecycleExtendedDataKeys.FiledByGateway,
        TaxLifecycleExtendedDataKeys.AmendmentVoidedTransactionId,

        // Subscriptions and offers after the purchase
        Constants.ExtendedDataKeys.SubscriptionSetUp,
        SubscriptionSetUpService.HeldVaultedMethodKey,
        Constants.ExtendedDataKeys.UpsellImpressions,
        PostPurchaseInvoiceState.HeldOrdersKey,
        PostPurchaseInvoiceState.EligibleKey,
        PostPurchaseInvoiceState.PendingChargeKey,
        PostPurchaseInvoiceState.NeedsReviewKey,
        PostPurchaseInvoiceState.EarlyFailuresKey,
        PostPurchaseUpsellService.PostPurchaseWindowStartKey,
        PostPurchaseUpsellService.PostPurchaseWindowEndsKey,
        PostPurchaseUpsellService.PostPurchaseProviderAliasKey,
        PostPurchaseUpsellService.PostPurchaseSavedMethodIdKey,
        PostPurchaseUpsellService.PostPurchasePendingVaultProviderKey
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private const string AppliedPriceAdjustments = "AppliedPriceAdjustments";
    private const string ProviderInvoiceId = "ProviderInvoiceId";

    /// <summary>Whether this field belongs to Merchello. Letter case makes no difference.</summary>
    internal static bool Contains(string name)
    {
        var trimmed = name.Trim();
        return Names.Contains(trimmed) || Prefixes.Any(prefix => trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}
