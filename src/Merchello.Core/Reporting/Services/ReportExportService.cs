using System.Globalization;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Csv;
using Merchello.Core.Reporting.Export;
using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;

namespace Merchello.Core.Reporting.Services;

public class ReportExportService(
    IReportingService reportingService,
    IFinancialReportingService financialReportingService) : IReportExportService
{
    private const string CsvContentType = "text/csv; charset=utf-8";
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public ReportExportDescriptor DescribeExport(ReportExportParameters parameters)
    {
        var slug = parameters.ReportType switch
        {
            ReportExportType.SalesBreakdown => "sales-breakdown",
            ReportExportType.BestSellers => "best-sellers",
            ReportExportType.TaxLiability => "tax-liability",
            ReportExportType.ProductPerformance => $"product-performance-{parameters.GroupBy.ToString().ToLowerInvariant()}",
            ReportExportType.SalesByDimension => $"sales-by-{parameters.Dimension.ToString().ToLowerInvariant()}",
            ReportExportType.PaymentReconciliation => "payment-reconciliation",
            ReportExportType.InventoryValuation => "inventory-valuation",
            ReportExportType.CustomerCohorts => "customer-cohorts",
            _ => "report"
        };

        var startStr = parameters.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var endStr = parameters.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var ext = parameters.Format == ReportExportFormat.Xlsx ? "xlsx" : "csv";
        var rawFileName = $"merchello-{slug}-{startStr}-to-{endStr}.{ext}";
        var safeFileName = CsvSanitizer.SanitizeFileName(rawFileName);
        var contentType = parameters.Format == ReportExportFormat.Xlsx ? XlsxContentType : CsvContentType;

        return new ReportExportDescriptor(safeFileName, contentType, parameters.Format);
    }

    public async Task WriteExportAsync(
        ReportExportParameters parameters,
        Stream outputStream,
        CancellationToken cancellationToken = default)
    {
        var sheets = await BuildWorksheetsAsync(parameters, cancellationToken);

        if (parameters.Format == ReportExportFormat.Csv)
        {
            await ReportCsvWriter.WriteCsvAsync(outputStream, sheets[0], cancellationToken);
            return;
        }

        if (outputStream.CanSeek)
        {
            OpenXmlWorkbookWriter.WriteWorkbook(outputStream, sheets);
            await outputStream.FlushAsync(cancellationToken);
            return;
        }

        // Non-seekable async-only stream (e.g. ASP.NET Core Kestrel Response.Body): buffer zip then copy asynchronously
        using var buffer = new MemoryStream();
        OpenXmlWorkbookWriter.WriteWorkbook(buffer, sheets);
        buffer.Position = 0;
        await buffer.CopyToAsync(outputStream, cancellationToken);
        await outputStream.FlushAsync(cancellationToken);
    }

    private async Task<List<OpenXmlWorksheetData>> BuildWorksheetsAsync(
        ReportExportParameters parameters,
        CancellationToken cancellationToken)
    {
        return parameters.ReportType switch
        {
            ReportExportType.SalesBreakdown => await BuildSalesBreakdownSheetsAsync(parameters, cancellationToken),
            ReportExportType.BestSellers => await BuildBestSellersSheetsAsync(parameters, cancellationToken),
            ReportExportType.TaxLiability => await BuildTaxLiabilitySheetsAsync(parameters, cancellationToken),
            ReportExportType.ProductPerformance => await BuildProductPerformanceSheetsAsync(parameters, cancellationToken),
            ReportExportType.SalesByDimension => await BuildDimensionalSalesSheetsAsync(parameters, cancellationToken),
            ReportExportType.PaymentReconciliation => await BuildPaymentReconciliationSheetsAsync(parameters, cancellationToken),
            ReportExportType.InventoryValuation => await BuildInventoryValuationSheetsAsync(parameters, cancellationToken),
            ReportExportType.CustomerCohorts => await BuildCustomerCohortSheetsAsync(parameters, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(parameters), $"Unsupported report type: {parameters.ReportType}")
        };
    }

    private async Task<List<OpenXmlWorksheetData>> BuildSalesBreakdownSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var query = new AnalyticsQueryParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            CompareMode = p.CompareMode,
            ComparisonStartDate = p.ComparisonStartDate,
            ComparisonEndDate = p.ComparisonEndDate,
            Granularity = p.Granularity ?? TimeSeriesGranularity.Auto
        };

        var breakdown = await reportingService.GetSalesBreakdownAsync(query, ct);
        var amountHeader = string.IsNullOrWhiteSpace(breakdown.CurrencyCode)
            ? "Amount"
            : $"Amount ({breakdown.CurrencyCode})";

        var breakdownSheet = new OpenXmlWorksheetData(
            "Sales Breakdown",
            ["Metric", amountHeader, "Change (%)"],
            [
                [OpenXmlCellValue.Text("Gross Sales"), OpenXmlCellValue.Currency(breakdown.GrossSales), OpenXmlCellValue.Percentage(breakdown.GrossSalesChange)],
                [OpenXmlCellValue.Text("Discounts"), OpenXmlCellValue.Currency(-Math.Abs(breakdown.Discounts)), OpenXmlCellValue.Percentage(breakdown.DiscountsChange)],
                [OpenXmlCellValue.Text("Returns"), OpenXmlCellValue.Currency(-Math.Abs(breakdown.Returns)), OpenXmlCellValue.Percentage(breakdown.ReturnsChange)],
                [OpenXmlCellValue.Text("Net Sales", isTotal: true), OpenXmlCellValue.Currency(breakdown.NetSales, isTotal: true), OpenXmlCellValue.Percentage(breakdown.NetSalesChange, isTotal: true)],
                [OpenXmlCellValue.Text("Shipping Charges"), OpenXmlCellValue.Currency(breakdown.ShippingCharges), OpenXmlCellValue.Percentage(breakdown.ShippingChargesChange)],
                [OpenXmlCellValue.Text("Payment Fees"), OpenXmlCellValue.Currency(breakdown.PaymentFees), OpenXmlCellValue.Percentage(breakdown.PaymentFeesChange)],
                [OpenXmlCellValue.Text("Return Fees"), OpenXmlCellValue.Currency(breakdown.ReturnFees), OpenXmlCellValue.Percentage(breakdown.ReturnFeesChange)],
                [OpenXmlCellValue.Text("Taxes"), OpenXmlCellValue.Currency(breakdown.Taxes), OpenXmlCellValue.Percentage(breakdown.TaxesChange)],
                [OpenXmlCellValue.Text("Total Sales", isTotal: true), OpenXmlCellValue.Currency(breakdown.TotalSales, isTotal: true), OpenXmlCellValue.Percentage(breakdown.TotalSalesChange, isTotal: true)],
                [OpenXmlCellValue.Text("Cost of Goods Sold (COGS)"), OpenXmlCellValue.Currency(-Math.Abs(breakdown.TotalCost)), OpenXmlCellValue.Percentage(breakdown.TotalCostChange)],
                [OpenXmlCellValue.Text("Gross Profit", isTotal: true), OpenXmlCellValue.Currency(breakdown.GrossProfit, isTotal: true), OpenXmlCellValue.Percentage(breakdown.GrossProfitChange, isTotal: true)],
                [OpenXmlCellValue.Text("Gross Profit Margin (%)", isTotal: true), OpenXmlCellValue.Percentage(breakdown.GrossProfitMargin, isTotal: true), OpenXmlCellValue.Percentage(breakdown.GrossProfitMarginChange, isTotal: true)],
                [OpenXmlCellValue.Text("Gift Cards Sold (Not in Sales)"), OpenXmlCellValue.Currency(breakdown.GiftCardsSold), OpenXmlCellValue.Percentage(breakdown.GiftCardsSoldChange)]
            ]);

        if (p.Format == ReportExportFormat.Csv)
        {
            return [breakdownSheet];
        }

        var timeSeries = await reportingService.GetSalesTimeSeriesWithTotalsAsync(query, ct);
        var dateFormat = timeSeries.Granularity == TimeSeriesGranularity.Hourly ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd";
        var tsRows = timeSeries.DataPoints.Select(dp => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(dp.Date.ToString(dateFormat, CultureInfo.InvariantCulture)),
            OpenXmlCellValue.Currency(dp.Value),
            OpenXmlCellValue.Currency(dp.ComparisonValue)
        ]).ToList();

        var tsCurrencySuffix = string.IsNullOrWhiteSpace(breakdown.CurrencyCode) ? string.Empty : $" ({breakdown.CurrencyCode})";
        var tsSheet = new OpenXmlWorksheetData(
            "Sales Over Time",
            ["Period", $"Current Sales{tsCurrencySuffix}", $"Comparison Sales{tsCurrencySuffix}"],
            tsRows);

        return [breakdownSheet, tsSheet];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildBestSellersSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetBestSellersReportAsync(new BestSellersReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            Take = Math.Clamp(p.Take, 1, 200)
        }, ct);

        var rows = report.Items.Select(i => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(i.Sku),
            OpenXmlCellValue.Text(i.Name),
            OpenXmlCellValue.Text(i.VariantName),
            OpenXmlCellValue.Text(i.Vendor),
            OpenXmlCellValue.Integer(i.UnitsSold),
            OpenXmlCellValue.Integer(i.OrderCount),
            OpenXmlCellValue.Currency(i.GrossRevenue),
            OpenXmlCellValue.Currency(i.Discounts),
            OpenXmlCellValue.Currency(i.NetRevenue),
            OpenXmlCellValue.Currency(i.TotalCost),
            OpenXmlCellValue.Currency(i.GrossProfit),
            OpenXmlCellValue.Percentage(i.GrossMarginPercent)
        ]).ToList();

        return
        [
            new OpenXmlWorksheetData(
                "Best Sellers",
                ["SKU", "Product", "Variant", "Vendor", "Units Sold", "Orders", $"Gross Revenue ({report.CurrencyCode})", $"Discounts ({report.CurrencyCode})", $"Net Revenue ({report.CurrencyCode})", $"COGS ({report.CurrencyCode})", $"Gross Profit ({report.CurrencyCode})", "Margin (%)"],
                rows)
        ];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildTaxLiabilitySheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            CountryCode = p.CountryCode,
            RegionCode = p.RegionCode,
            TaxGroupId = p.TaxGroupId,
            TaxStatus = p.TaxStatus,
            SortBy = p.SortBy,
            SortDir = p.SortDir,
            Page = 1,
            PageSize = 0
        }, ct);

        var rows = report.Items.Select(r => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(r.CountryCode),
            OpenXmlCellValue.Text(r.CountryName),
            OpenXmlCellValue.Text(r.RegionCode),
            OpenXmlCellValue.Text(r.RegionName),
            OpenXmlCellValue.Text(r.TaxGroupName),
            OpenXmlCellValue.Percentage(r.TaxRate),
            OpenXmlCellValue.Text(r.TaxStatus),
            OpenXmlCellValue.Text(r.IsReverseCharge ? "Yes" : "No"),
            OpenXmlCellValue.Integer(r.InvoiceCount),
            OpenXmlCellValue.Currency(r.NetSales),
            OpenXmlCellValue.Currency(r.TaxableSales),
            OpenXmlCellValue.Currency(r.ExemptSales),
            OpenXmlCellValue.Currency(r.TaxCollected),
            OpenXmlCellValue.Currency(r.GrossTotal)
        ]).ToList();

        rows.Add(
        [
            OpenXmlCellValue.Text("Total", isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Integer(report.TotalInvoiceCount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalNetSales, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalTaxableSales, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalExemptSales, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalTaxCollected, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalNetSales + report.TotalTaxCollected, isTotal: true)
        ]);

        var c = report.CurrencyCode;
        return
        [
            new OpenXmlWorksheetData(
                "Tax Liability",
                ["Country Code", "Country", "Region Code", "Region", "Tax Group", "Tax Rate (%)", "Tax Status", "VAT Reverse Charge", "Invoices", $"Net Sales ({c})", $"Taxable Sales ({c})", $"Exempt Sales ({c})", $"Tax Collected ({c})", $"Gross Total ({c})"],
                rows)
        ];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildProductPerformanceSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            GroupBy = p.GroupBy,
            Search = p.Search,
            SortBy = p.SortBy,
            SortDir = p.SortDir,
            Page = 1,
            PageSize = 0
        }, ct);

        var rows = report.Items.Select(r => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(r.GroupKey),
            OpenXmlCellValue.Text(r.Label),
            OpenXmlCellValue.Text(r.SecondaryLabel),
            OpenXmlCellValue.Text(r.Vendor),
            OpenXmlCellValue.Integer(r.UnitsSold),
            OpenXmlCellValue.Integer(r.OrderCount),
            OpenXmlCellValue.Currency(r.GrossRevenue),
            OpenXmlCellValue.Currency(r.Discounts),
            OpenXmlCellValue.Currency(r.ReturnsAmount),
            OpenXmlCellValue.Currency(r.NetRevenue),
            OpenXmlCellValue.Currency(r.TotalCost),
            OpenXmlCellValue.Currency(r.GrossProfit),
            OpenXmlCellValue.Percentage(r.GrossMarginPercent),
            OpenXmlCellValue.Integer(r.UnitsReturned),
            OpenXmlCellValue.Percentage(r.ReturnRatePercent)
        ]).ToList();

        rows.Add(
        [
            OpenXmlCellValue.Text("Total", isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Integer(report.TotalUnitsSold, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalGrossRevenue, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalDiscounts, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalReturnsAmount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalNetRevenue, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalCost, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalGrossProfit, isTotal: true),
            OpenXmlCellValue.Percentage(report.OverallGrossMarginPercent, isTotal: true),
            OpenXmlCellValue.Integer(report.TotalUnitsReturned, isTotal: true),
            OpenXmlCellValue.Percentage(report.OverallReturnRatePercent, isTotal: true)
        ]);

        var c = report.CurrencyCode;
        return
        [
            new OpenXmlWorksheetData(
                $"Products By {report.GroupBy}",
                ["Key", "Name", "Variant / Detail", "Vendor", "Units Sold", "Orders", $"Gross Revenue ({c})", $"Discounts ({c})", $"Returns ({c})", $"Net Revenue ({c})", $"COGS ({c})", $"Gross Profit ({c})", "Gross Margin (%)", "Units Returned", "Return Rate (%)"],
                rows)
        ];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildDimensionalSalesSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            Dimension = p.Dimension,
            SortBy = p.SortBy,
            SortDir = p.SortDir,
            Page = 1,
            PageSize = 0
        }, ct);

        var rows = report.Items.Select(r => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(r.Label),
            OpenXmlCellValue.Text(r.SecondaryLabel),
            OpenXmlCellValue.Integer(r.OrderCount),
            OpenXmlCellValue.Integer(r.UnitsSold),
            OpenXmlCellValue.Currency(r.GrossSales),
            OpenXmlCellValue.Currency(r.Discounts),
            OpenXmlCellValue.Currency(r.Returns),
            OpenXmlCellValue.Currency(r.NetSales),
            OpenXmlCellValue.Currency(r.Shipping),
            OpenXmlCellValue.Currency(r.Taxes),
            OpenXmlCellValue.Currency(r.TotalSales),
            OpenXmlCellValue.Currency(r.AverageOrderValue),
            OpenXmlCellValue.Percentage(r.ShareOfSalesPercent),
            OpenXmlCellValue.Currency(r.NativeTotalSales),
            OpenXmlCellValue.Text(r.NativeCurrencyCode)
        ]).ToList();

        rows.Add(
        [
            OpenXmlCellValue.Text("Total", isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Integer(report.TotalOrders, isTotal: true),
            OpenXmlCellValue.Integer(report.TotalUnitsSold, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalGrossSales, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalDiscounts, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalReturns, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalNetSales, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalShipping, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalTaxes, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalSales, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Percentage(report.Items.Count > 0 && report.TotalSales > 0m ? 100m : 0m, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true)
        ]);

        var c = report.CurrencyCode;
        var dimensionColumnHeader = report.Dimension switch
        {
            SalesDimension.PaymentProvider => "Payment Provider",
            SalesDimension.DiscountCode => "Discount Code",
            SalesDimension.UtmSource => "UTM Source",
            SalesDimension.UtmSourceMedium => "Source / Medium",
            SalesDimension.UtmCampaign => "UTM Campaign",
            SalesDimension.Referrer => "Referring Site",
            _ => report.Dimension.ToString()
        };
        return
        [
            new OpenXmlWorksheetData(
                $"Sales By {report.Dimension}",
                [dimensionColumnHeader, "Detail", "Orders", "Units", $"Gross Sales ({c})", $"Discounts ({c})", $"Returns ({c})", $"Net Sales ({c})", $"Shipping ({c})", $"Taxes ({c})", $"Total Sales ({c})", $"AOV ({c})", "Share (%)", "Native Total", "Native Currency"],
                rows)
        ];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildPaymentReconciliationSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetPaymentReconciliationReportAsync(new PaymentReconciliationReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            PaymentProviderAlias = p.PaymentProviderAlias,
            CurrencyCode = p.CurrencyCode,
            SortBy = p.SortBy,
            SortDir = p.SortDir,
            Page = 1,
            PageSize = 0
        }, ct);

        var rows = report.Items.Select(r => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(r.PaymentProviderAlias),
            OpenXmlCellValue.Text(r.CurrencyCode),
            OpenXmlCellValue.Text(r.SettlementCurrencyCode),
            OpenXmlCellValue.Integer(r.CapturedCount),
            OpenXmlCellValue.Currency(r.CapturedAmount),
            OpenXmlCellValue.Currency(r.CapturedNativeAmount),
            OpenXmlCellValue.Integer(r.AuthorizedPendingCount),
            OpenXmlCellValue.Currency(r.AuthorizedPendingAmount),
            OpenXmlCellValue.Integer(r.RefundCount),
            OpenXmlCellValue.Currency(r.RefundedAmount),
            OpenXmlCellValue.Integer(r.ChargebackCount),
            OpenXmlCellValue.Currency(r.ChargedBackAmount),
            OpenXmlCellValue.Integer(r.OpenDisputeCount),
            OpenXmlCellValue.Currency(r.OpenDisputeAmount),
            OpenXmlCellValue.Currency(r.NetCollectedAmount),
            OpenXmlCellValue.Integer(r.SettledPaymentCount),
            OpenXmlCellValue.Currency(r.ExpectedStoreAmount),
            OpenXmlCellValue.Currency(r.GrossSettledAmount),
            OpenXmlCellValue.Currency(r.SettledAmount),
            OpenXmlCellValue.Currency(r.ProviderFeesAmount),
            OpenXmlCellValue.Currency(r.RealizedFxVariance),
            OpenXmlCellValue.Decimal(r.AveragePricingRate),
            OpenXmlCellValue.Decimal(r.AverageSettlementRate),
            OpenXmlCellValue.Currency(r.GiftCardsRedeemedAmount)
        ]).ToList();

        rows.Add(
        [
            OpenXmlCellValue.Text("Total", isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalCaptured, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalAuthorizedPending, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalRefunded, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalChargedBack, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalOpenDisputes, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalNetCollected, isTotal: true),
            OpenXmlCellValue.Integer(report.SettledTransactionCount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalExpectedStoreAmount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalGrossSettledAmount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalSettledAmount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalProviderFeesAmount, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalRealizedFxVariance, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.TotalGiftCardsRedeemed, isTotal: true)
        ]);

        var c = report.CurrencyCode;
        return
        [
            new OpenXmlWorksheetData(
                "Payments & FX",
                ["Provider", "Currency", "Settlement Currency", "Captured Count", $"Captured ({c})", "Captured (Native)", "Authorized Count", $"Authorized ({c})", "Refund Count", $"Refunded ({c})", "Chargeback Count", $"Charged Back ({c})", "Open Disputes", $"Open Dispute Amount ({c})", $"Net Collected ({c})", "Settled Count", $"Expected Store ({c})", $"Gross Settled ({c})", $"Net Settled ({c})", $"Provider Fees ({c})", $"Realized FX Variance ({c})", "Avg Pricing Rate", "Avg Settlement Rate", $"Gift Cards Redeemed ({c})"],
                rows)
        ];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildInventoryValuationSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            WarehouseId = p.WarehouseId,
            Filter = p.InventoryFilter,
            DeadStockDays = p.DeadStockDays,
            Search = p.Search,
            SortBy = p.SortBy,
            SortDir = p.SortDir,
            Page = 1,
            PageSize = 0
        }, ct);

        var rows = report.Items.Select(r => (IReadOnlyList<OpenXmlCellValue>)
        [
            OpenXmlCellValue.Text(r.Sku),
            OpenXmlCellValue.Text(r.ProductName),
            OpenXmlCellValue.Text(r.VariantName),
            OpenXmlCellValue.Text(r.Vendor),
            OpenXmlCellValue.Text(r.WarehouseName),
            OpenXmlCellValue.Text(r.HealthStatus),
            OpenXmlCellValue.Text(r.TrackStock ? "Yes" : "No"),
            OpenXmlCellValue.Integer(r.OnHand),
            OpenXmlCellValue.Integer(r.Reserved),
            OpenXmlCellValue.Integer(r.Available),
            OpenXmlCellValue.Integer(r.EffectiveReorderPoint),
            OpenXmlCellValue.Currency(r.UnitCost),
            OpenXmlCellValue.Currency(r.UnitPrice),
            OpenXmlCellValue.Currency(r.InventoryCostValue),
            OpenXmlCellValue.Currency(r.InventoryRetailValue),
            OpenXmlCellValue.Integer(r.UnitsSoldInPeriod),
            OpenXmlCellValue.Percentage(r.SellThroughRatePercent),
            OpenXmlCellValue.Date(r.LastSoldUtc),
            OpenXmlCellValue.Integer(r.DaysSinceLastSale),
            OpenXmlCellValue.Integer(r.DaysOfInventoryRemaining)
        ]).ToList();

        var exportedOnHand = report.Items.Sum(i => i.TrackStock ? Math.Max(0, i.OnHand) : 0);
        var exportedReserved = report.Items.Sum(i => i.TrackStock ? i.Reserved : 0);
        var exportedAvailable = report.Items.Sum(i => i.TrackStock ? Math.Max(0, i.Available) : 0);
        var exportedSold = report.Items.Sum(i => i.UnitsSoldInPeriod);
        var exportedSellThrough = (exportedSold + exportedOnHand) > 0
            ? Math.Round((decimal)exportedSold / (exportedSold + exportedOnHand) * 100m, 2)
            : 0m;

        rows.Add(
        [
            OpenXmlCellValue.Text("Total", isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Integer(exportedOnHand, isTotal: true),
            OpenXmlCellValue.Integer(exportedReserved, isTotal: true),
            OpenXmlCellValue.Integer(exportedAvailable, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Currency(report.Items.Sum(i => i.InventoryCostValue), isTotal: true),
            OpenXmlCellValue.Currency(report.Items.Sum(i => i.InventoryRetailValue), isTotal: true),
            OpenXmlCellValue.Integer(exportedSold, isTotal: true),
            OpenXmlCellValue.Percentage(exportedSellThrough, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true),
            OpenXmlCellValue.Text(string.Empty, isTotal: true)
        ]);

        var c = report.CurrencyCode;
        return
        [
            new OpenXmlWorksheetData(
                "Inventory Valuation",
                ["SKU", "Product", "Variant", "Vendor", "Warehouse", "Health Status", "Tracked", "On Hand", "Reserved", "Available", "Reorder Point", $"Unit Cost ({c})", $"Unit Price ({c})", $"Cost Value ({c})", $"Retail Value ({c})", "Units Sold", "Sell-Through (%)", "Last Sold", "Days Since Last Sale", "Days of Stock"],
                rows)
        ];
    }

    private async Task<List<OpenXmlWorksheetData>> BuildCustomerCohortSheetsAsync(
        ReportExportParameters p,
        CancellationToken ct)
    {
        var report = await financialReportingService.GetCustomerCohortReportAsync(new CustomerCohortReportParameters
        {
            StartDate = p.StartDate,
            EndDate = p.EndDate,
            MaxCohortMonths = p.MaxCohortMonths
        }, ct);

        var c = report.CurrencyCode;
        var maxOffset = report.MaxMonthOffset;
        var cohortHeaders = new List<string> { "Cohort Month", "Cohort Size", $"Total Revenue ({c})", $"Avg LTV ({c})" };
        for (var m = 0; m <= maxOffset; m++)
        {
            cohortHeaders.Add($"Month +{m} (%)");
        }

        var cohortRows = new List<IReadOnlyList<OpenXmlCellValue>>(report.Cohorts.Count);
        foreach (var cohort in report.Cohorts)
        {
            var row = new List<OpenXmlCellValue>(cohortHeaders.Count)
            {
                OpenXmlCellValue.Text(cohort.CohortMonth),
                OpenXmlCellValue.Integer(cohort.CohortSize),
                OpenXmlCellValue.Currency(cohort.CohortTotalRevenue),
                OpenXmlCellValue.Currency(cohort.AverageCohortLtv)
            };

            var byOffset = cohort.Periods.ToDictionary(x => x.MonthOffset);
            for (var m = 0; m <= maxOffset; m++)
            {
                row.Add(byOffset.TryGetValue(m, out var cell)
                    ? OpenXmlCellValue.Percentage(cell.RetentionRatePercent)
                    : OpenXmlCellValue.Text(string.Empty));
            }

            cohortRows.Add(row);
        }

        var cohortSheet = new OpenXmlWorksheetData("Cohort Retention", cohortHeaders, cohortRows);

        var summarySheet = new OpenXmlWorksheetData(
            "LTV & Acquisition Summary",
            ["Metric", "Value"],
            [
                [OpenXmlCellValue.Text("New Customers (Period)"), OpenXmlCellValue.Integer(report.NewCustomerCount)],
                [OpenXmlCellValue.Text("Returning Customers (Period)"), OpenXmlCellValue.Integer(report.ReturningCustomerCount)],
                [OpenXmlCellValue.Text($"New Customer Revenue ({c})"), OpenXmlCellValue.Currency(report.NewCustomerRevenue)],
                [OpenXmlCellValue.Text($"Returning Customer Revenue ({c})"), OpenXmlCellValue.Currency(report.ReturningCustomerRevenue)],
                [OpenXmlCellValue.Text($"New Customer AOV ({c})"), OpenXmlCellValue.Currency(report.NewCustomerAverageOrderValue)],
                [OpenXmlCellValue.Text($"Returning Customer AOV ({c})"), OpenXmlCellValue.Currency(report.ReturningCustomerAverageOrderValue)],
                [OpenXmlCellValue.Text("Returning Customer Rate (%)"), OpenXmlCellValue.Percentage(report.ReturningCustomerRatePercent)],
                [OpenXmlCellValue.Text("Total Customers With Orders"), OpenXmlCellValue.Integer(report.TotalCustomersWithOrders)],
                [OpenXmlCellValue.Text($"Average LTV ({c})"), OpenXmlCellValue.Currency(report.AverageLtv)],
                [OpenXmlCellValue.Text($"Median LTV (P50) ({c})"), OpenXmlCellValue.Currency(report.MedianLtv)],
                [OpenXmlCellValue.Text($"75th Percentile LTV ({c})"), OpenXmlCellValue.Currency(report.P75Ltv)],
                [OpenXmlCellValue.Text($"90th Percentile LTV ({c})"), OpenXmlCellValue.Currency(report.P90Ltv)],
                [OpenXmlCellValue.Text("Avg Orders Per Customer"), OpenXmlCellValue.Decimal(report.AverageOrdersPerCustomer)],
                [OpenXmlCellValue.Text("Repeat Purchase Rate (%)"), OpenXmlCellValue.Percentage(report.RepeatPurchaseRatePercent)]
            ]);

        return [cohortSheet, summarySheet];
    }
}
