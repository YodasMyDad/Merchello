namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Single provider/currency reconciliation row covering captures, refunds, chargebacks, disputes, and settlement FX variance.
/// </summary>
public class PaymentReconciliationRowDto
{
    public string PaymentProviderAlias { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public string? SettlementCurrencyCode { get; set; }
    public int CapturedCount { get; set; }
    public decimal CapturedAmount { get; set; }
    public decimal CapturedNativeAmount { get; set; }
    public int AuthorizedPendingCount { get; set; }
    public decimal AuthorizedPendingAmount { get; set; }
    public int RefundCount { get; set; }
    public decimal RefundedAmount { get; set; }
    public int ChargebackCount { get; set; }
    public decimal ChargedBackAmount { get; set; }
    public int OpenDisputeCount { get; set; }
    public decimal OpenDisputeAmount { get; set; }
    public decimal NetCollectedAmount { get; set; }
    public int SettledPaymentCount { get; set; }
    public decimal ExpectedStoreAmount { get; set; }
    public decimal GrossSettledAmount { get; set; }
    public decimal SettledAmount { get; set; }
    public decimal ProviderFeesAmount { get; set; }
    public decimal RealizedFxVariance { get; set; }
    public decimal? AveragePricingRate { get; set; }
    public decimal? AverageSettlementRate { get; set; }
}
