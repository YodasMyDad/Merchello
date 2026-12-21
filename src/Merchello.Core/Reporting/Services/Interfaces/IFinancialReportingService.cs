using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Services.Interfaces;

/// <summary>
/// Enterprise financial and operational reporting service covering tax liability,
/// product/SKU performance, dimensional sales, payment &amp; FX reconciliation,
/// inventory valuation/health, best sellers, and customer LTV/cohorts.
/// </summary>
public interface IFinancialReportingService
{
    /// <summary>
    /// Gets top-selling products with revenue, cost, and profit margin metrics.
    /// </summary>
    Task<BestSellersReportDto> GetBestSellersReportAsync(
        BestSellersReportParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets net, taxable, exempt, and reverse-charge sales and tax collected by jurisdiction, tax group, and rate.
    /// </summary>
    Task<TaxLiabilityReportDto> GetTaxLiabilityReportAsync(
        TaxLiabilityReportParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets product performance (units, gross/net revenue, discounts, COGS, profit, margin, return rate)
    /// grouped by SKU, Product, Collection, or Vendor.
    /// </summary>
    Task<ProductPerformanceReportDto> GetProductPerformanceReportAsync(
        ProductPerformanceReportParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets sales metrics sliced by Channel, Store, Market, Country, Currency, Payment Provider, Discount Code, or Vendor.
    /// </summary>
    Task<DimensionalSalesReportDto> GetDimensionalSalesReportAsync(
        DimensionalSalesReportParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets payment, refund, chargeback, dispute, settlement, and realized FX variance reconciliation by provider and currency.
    /// </summary>
    Task<PaymentReconciliationReportDto> GetPaymentReconciliationReportAsync(
        PaymentReconciliationReportParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets inventory valuation, sell-through rate, low stock, out of stock, and dead stock analytics per warehouse/SKU.
    /// </summary>
    Task<InventoryValuationReportDto> GetInventoryValuationReportAsync(
        InventoryValuationReportParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets first-time vs returning customer metrics, LTV percentiles, and monthly cohort retention matrix.
    /// </summary>
    Task<CustomerCohortReportDto> GetCustomerCohortReportAsync(
        CustomerCohortReportParameters parameters,
        CancellationToken cancellationToken = default);
}
