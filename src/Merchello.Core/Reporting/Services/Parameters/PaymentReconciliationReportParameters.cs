namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Payment, Refund &amp; Settlement FX Reconciliation report.
/// </summary>
public class PaymentReconciliationReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public string? PaymentProviderAlias { get; init; }
    public string? CurrencyCode { get; init; }
    public string? SortBy { get; init; }
    public string? SortDir { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
