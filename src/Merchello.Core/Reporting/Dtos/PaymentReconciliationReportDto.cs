namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete paged report DTO for Payment, Refund, Chargeback &amp; Settlement FX Reconciliation.
/// </summary>
public class PaymentReconciliationReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public decimal TotalCaptured { get; set; }
    public decimal TotalAuthorizedPending { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal TotalChargedBack { get; set; }
    public decimal TotalOpenDisputes { get; set; }

    /// <summary>
    /// What was collected, less refunds and chargebacks. Gift cards are not in it: the shop got that money when it sold the card.
    /// </summary>
    public decimal TotalNetCollected { get; set; }

    /// <summary>
    /// What customers paid with gift cards, less what was put back on them.
    /// </summary>
    public decimal TotalGiftCardsRedeemed { get; set; }
    public decimal TotalExpectedStoreAmount { get; set; }
    public decimal TotalGrossSettledAmount { get; set; }
    public decimal TotalSettledAmount { get; set; }
    public decimal TotalProviderFeesAmount { get; set; }
    public decimal TotalRealizedFxVariance { get; set; }
    public int TotalTransactions { get; set; }
    public int SettledTransactionCount { get; set; }
    public List<ReportFilterOptionDto> AvailableProviders { get; set; } = [];
    public List<ReportFilterOptionDto> AvailableCurrencies { get; set; } = [];
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public List<PaymentReconciliationRowDto> Items { get; set; } = [];
}
