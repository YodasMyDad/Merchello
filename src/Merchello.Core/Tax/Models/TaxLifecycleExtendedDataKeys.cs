namespace Merchello.Core.Tax.Models;

/// <summary>
/// Internal extended-data keys used to snapshot external tax provider totals and shipping taxability
/// on an invoice so <see cref="Handlers.TaxTransactionLifecycleHandler"/> can reconcile commits and
/// refunds accurately across gross pricing, dynamic VAT, gift cards, payment fees, and post-tax adjusters.
/// </summary>
internal static class TaxLifecycleExtendedDataKeys
{
    public const string ShippingPricesIncludeTax = "ShippingPricesIncludeTax";
    public const string ProviderTotalTax = "TaxProviderTotalTax";
    public const string ProviderShippingTax = "TaxProviderShippingTax";
    public const string ProviderNetShipping = "TaxProviderNetShipping";
    public const string ProviderCoveredTotal = "TaxProviderCoveredTotal";
    public const string TaxJarExemptionType = "taxjar:exemption_type";
    public const string CommittedFingerprint = "TaxProviderCommittedFingerprint";
    public const string CommittedAmounts = "TaxProviderCommittedAmounts";
    public const string ReturnedTotal = "TaxProviderReturnedTotal";
    public const string PaidInPart = "TaxProviderPaidInPart";
    public const string AmendmentSequence = "TaxProviderAmendmentSequence";
    public const string ReconciliationRequired = "TaxProviderReconciliationRequired";
    public const string RetryAtUtc = "TaxProviderRetryAtUtc";
    public const string RetryAttempts = "TaxProviderRetryAttempts";
    public const string OpenRequest = "TaxProviderOpenRequest";
    public const string NotRecordedByProvider = "TaxProviderNotRecorded";
    /// <summary>The tax was charged without asking the provider, as for a subscription renewal.</summary>
    public const string CollectedWithoutProvider = "TaxProviderDidNotCalculate";

    /// <summary>The payment gateway reports the tax of this invoice itself, so the tax provider is not told.</summary>
    public const string FiledByGateway = "TaxFiledByPaymentGateway";

    public const string AmendmentVoidedTransactionId = "TaxProviderAmendmentVoidedTransactionId";
}
