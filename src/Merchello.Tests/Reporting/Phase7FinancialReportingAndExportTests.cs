using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

[Collection("Integration Tests")]
public class Phase7FinancialReportingAndExportTests
{
    private readonly ServiceTestFixture _fixture;

    public Phase7FinancialReportingAndExportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private ReportingService CreateReportingService(string currency = "USD", IStoreContext? storeContext = null) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = currency }),
            storeSettingsService: null,
            storeContext: storeContext);

    private FinancialReportingService CreateFinancialReportingService(
        string currency = "USD",
        int lowStockThreshold = 5,
        IStoreContext? storeContext = null) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = currency,
                LowStockThreshold = lowStockThreshold
            }),
            storeSettingsService: null,
            storeContext: storeContext);

    private static Invoice CreateUsdInvoice(
        TestDataBuilder builder,
        string? customerEmail = null,
        decimal total = 100m,
        Customer? customer = null)
    {
        var inv = builder.CreateInvoice(customerEmail: customerEmail, total: total, customer: customer);
        inv.CurrencyCode = "USD";
        inv.StoreCurrencyCode = "USD";
        inv.SubTotal = total;
        inv.AdjustedSubTotal = total;
        inv.Tax = 0m;
        inv.Total = total;
        return inv;
    }

    #region Time-Series Granularity

    [Fact]
    public async Task TimeSeries_AutoOnSingleDay_Produces24HourlyBucketsAndHourlySparklines()
    {
        var day = new DateTime(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        var inv1 = CreateUsdInvoice(builder, customerEmail: "a@test.com", total: 100m);
        inv1.DateCreated = day.AddHours(9).AddMinutes(15);

        var inv2 = CreateUsdInvoice(builder, customerEmail: "b@test.com", total: 250m);
        inv2.DateCreated = day.AddHours(14).AddMinutes(45);

        var prevInv = CreateUsdInvoice(builder, customerEmail: "c@test.com", total: 50m);
        prevInv.DateCreated = day.AddDays(-1).AddHours(9).AddMinutes(10);

        await builder.SaveChangesAsync();

        var svc = CreateReportingService("USD");

        var ts = await svc.GetSalesTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = day,
            EndDate = day,
            CompareMode = CompareMode.Previous,
            Granularity = TimeSeriesGranularity.Auto
        });

        ts.Granularity.ShouldBe(TimeSeriesGranularity.Hourly);
        JsonSerializer.Serialize(ts).ShouldContain("\"Granularity\":\"Hourly\"");
        ts.DataPoints.Count.ShouldBe(24);
        ts.DataPoints[9].Value.ShouldBe(100m);
        ts.DataPoints[9].ComparisonValue.ShouldBe(50m);
        ts.DataPoints[14].Value.ShouldBe(250m);
        ts.PeriodTotal.ShouldBe(350m);
        ts.ComparisonTotal.ShouldBe(50m);

        var summary = await svc.GetAnalyticsSummaryAsync(new AnalyticsQueryParameters
        {
            StartDate = day,
            EndDate = day,
            CompareMode = CompareMode.Previous,
            Granularity = TimeSeriesGranularity.Auto
        });

        summary.GrossSalesSparkline.Count.ShouldBe(24);
        summary.GrossSalesSparkline[9].ShouldBe(100m);
        summary.GrossSalesSparkline[14].ShouldBe(250m);

        // Legacy call without Granularity keeps Daily single-point behavior
        var legacyTs = await svc.GetSalesTimeSeriesWithTotalsAsync(day, day);
        legacyTs.Granularity.ShouldBe(TimeSeriesGranularity.Daily);
        legacyTs.DataPoints.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TimeSeries_WeeklyAndMonthlyGranularity_BucketsCorrectly()
    {
        var builder = _fixture.CreateDataBuilder();
        var inv1 = CreateUsdInvoice(builder, customerEmail: "w1@test.com", total: 100m);
        inv1.DateCreated = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var inv2 = CreateUsdInvoice(builder, customerEmail: "w2@test.com", total: 200m);
        inv2.DateCreated = new DateTime(2026, 2, 15, 12, 0, 0, DateTimeKind.Utc);
        await builder.SaveChangesAsync();

        var svc = CreateReportingService("USD");

        var monthly = await svc.GetSalesTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            CompareMode = CompareMode.None,
            Granularity = TimeSeriesGranularity.Monthly
        });

        monthly.Granularity.ShouldBe(TimeSeriesGranularity.Monthly);
        monthly.DataPoints.Count.ShouldBe(3);
        monthly.DataPoints[0].Value.ShouldBe(100m);
        monthly.DataPoints[1].Value.ShouldBe(200m);
        monthly.DataPoints[2].Value.ShouldBe(0m);
        monthly.PeriodTotal.ShouldBe(300m);

        var weekly = await svc.GetSalesTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), // Monday
            EndDate = new DateTime(2026, 1, 18, 0, 0, 0, DateTimeKind.Utc), // 2 full weeks
            CompareMode = CompareMode.None,
            Granularity = TimeSeriesGranularity.Weekly
        });

        weekly.Granularity.ShouldBe(TimeSeriesGranularity.Weekly);
        weekly.DataPoints.Count.ShouldBe(2);
        weekly.DataPoints[0].Value.ShouldBe(100m);
        weekly.DataPoints[1].Value.ShouldBe(0m);
    }

    #endregion

    #region Tax Liability Report & Upgrade Compatibility

    [Fact]
    public async Task TaxLiabilityReport_SplitsTaxableReverseChargeExemptZeroRatedAndShipping()
    {
        var now = new DateTime(2026, 9, 15, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var stdTax = builder.CreateTaxGroup("UK Standard VAT", 20m);
        var zeroTax = builder.CreateTaxGroup("Zero Rated Books", 0m);

        // 1. Standard taxable UK order (£100 product + £10 shipping @ 20% = £22 tax)
        var ukInv = builder.CreateInvoice(customerEmail: "uk@test.com", total: 132m);
        ukInv.DateCreated = now;
        ukInv.CurrencyCode = "GBP";
        ukInv.StoreCurrencyCode = "GBP";
        ukInv.SubTotal = 100m;
        ukInv.AdjustedSubTotal = 100m;
        ukInv.Tax = 22m;
        ukInv.Total = 132m;
        ukInv.ShippingAddress.CountryCode = "GB";
        ukInv.ShippingAddress.Country = "United Kingdom";
        ukInv.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;

        var ukOrder = builder.CreateOrder(invoice: ukInv, status: OrderStatus.Completed);
        ukOrder.ShippingCost = 10m;
        var ukLine = builder.CreateLineItem(ukOrder, name: "Jacket", quantity: 1, amount: 100m, cost: 40m, isTaxable: true, taxRate: 20m);
        ukLine.TaxGroupId = stdTax.Id;

        // 2. EU B2B Reverse Charge (IsTaxExempt + TaxExemptionNumber VAT ID)
        var euInv = builder.CreateInvoice(customerEmail: "b2b@de-corp.de", total: 500m);
        euInv.DateCreated = now;
        euInv.CurrencyCode = "GBP";
        euInv.StoreCurrencyCode = "GBP";
        euInv.SubTotal = 500m;
        euInv.AdjustedSubTotal = 500m;
        euInv.Tax = 0m;
        euInv.Total = 500m;
        euInv.ShippingAddress.CountryCode = "DE";
        euInv.ShippingAddress.Country = "Germany";
        euInv.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        euInv.ExtendedData[Constants.ExtendedDataKeys.TaxExemptionNumber] = "DE123456789";

        var euOrder = builder.CreateOrder(invoice: euInv, status: OrderStatus.Completed);
        var euLine = builder.CreateLineItem(euOrder, name: "Bulk Equipment", quantity: 5, amount: 100m, cost: 50m, isTaxable: true, taxRate: 19m);
        euLine.TaxGroupId = stdTax.Id;

        // 3. Zero-rated product in UK
        var zeroInv = builder.CreateInvoice(customerEmail: "reader@test.com", total: 30m);
        zeroInv.DateCreated = now;
        zeroInv.CurrencyCode = "GBP";
        zeroInv.StoreCurrencyCode = "GBP";
        zeroInv.SubTotal = 30m;
        zeroInv.AdjustedSubTotal = 30m;
        zeroInv.Tax = 0m;
        zeroInv.Total = 30m;
        zeroInv.ShippingAddress.CountryCode = "GB";
        zeroInv.ShippingAddress.Country = "United Kingdom";

        var zeroOrder = builder.CreateOrder(invoice: zeroInv, status: OrderStatus.Completed);
        var zeroLine = builder.CreateLineItem(zeroOrder, name: "Handbook", quantity: 1, amount: 30m, cost: 10m, isTaxable: false, taxRate: 0m);
        zeroLine.TaxGroupId = zeroTax.Id;

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("GBP");
        var report = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1)
        });

        report.TotalInvoiceCount.ShouldBe(3);
        report.TotalTaxCollected.ShouldBe(22m);
        report.TotalTaxableSales.ShouldBe(110m); // £100 product + £10 shipping
        report.TotalReverseChargeSales.ShouldBe(500m);
        report.TotalZeroRatedSales.ShouldBe(30m);
        report.TotalExemptSales.ShouldBe(530m);
        report.TotalNetSales.ShouldBe(640m);
        report.AvailableCountries.ShouldContain("GB");
        report.AvailableCountries.ShouldContain("DE");

        var rcRow = report.Items.Single(r => r.CountryCode == "DE");
        rcRow.TaxStatus.ShouldBe("ReverseCharge");
        rcRow.IsReverseCharge.ShouldBeTrue();
        rcRow.ExemptSales.ShouldBe(500m);
        rcRow.TaxCollected.ShouldBe(0m);

        // Filter by ReverseCharge returns only DE row
        var rcFiltered = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            TaxStatus = "ReverseCharge"
        });
        rcFiltered.Items.Count.ShouldBe(1);
        rcFiltered.Items[0].CountryCode.ShouldBe("DE");
    }

    [Fact]
    public async Task LegacyUpgradeCompatibility_NullStoreIdMissingLineItemsAndNullCurrencyFields_ReportsCleanly()
    {
        var now = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        // Simulate legacy v1/v2 upgraded invoice with no LineItems, null StoreId, empty StoreCurrencyCode, null *InStoreCurrency, empty ShippingAddress
        var legacyInv = CreateUsdInvoice(builder, customerEmail: "legacy@test.com", total: 110m);
        legacyInv.StoreId = null;
        legacyInv.StoreCurrencyCode = string.Empty;
        legacyInv.DateCreated = now;
        legacyInv.SubTotal = 100m;
        legacyInv.AdjustedSubTotal = 100m;
        legacyInv.Tax = 10m;
        legacyInv.Total = 110m;
        legacyInv.SubTotalInStoreCurrency = null;
        legacyInv.TaxInStoreCurrency = null;
        legacyInv.TotalInStoreCurrency = null;
        legacyInv.PricingExchangeRate = null;
        legacyInv.Source = null;
        legacyInv.ShippingAddress.CountryCode = null;
        legacyInv.BillingAddress.CountryCode = "US";
        legacyInv.BillingAddress.Country = "United States";

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD");

        var taxReport = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1)
        });
        taxReport.TotalInvoiceCount.ShouldBe(1);
        taxReport.TotalTaxCollected.ShouldBe(10m);
        taxReport.Items.Single().CountryCode.ShouldBe("US");

        var channelReport = await svc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            Dimension = SalesDimension.Channel
        });
        channelReport.TotalOrders.ShouldBe(1);
        channelReport.TotalSales.ShouldBe(110m);
    }

    #endregion

    #region Product Performance, Best Sellers & Returns Attribution

    [Fact]
    public async Task ProductPerformanceAndBestSellers_GroupsBySkuProductCollectionVendorAndIncludesReturns()
    {
        var now = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        var colOuterwear = builder.CreateProductCollection("Outerwear");
        var rootJacket = builder.CreateProductRoot("Alpine Jacket");
        rootJacket.Collections.Add(colOuterwear);
        rootJacket.ShoppingFeedBrand = "Nordic Peak";
        var jacketM = builder.CreateProduct("Alpine Jacket - M", rootJacket, price: 200m);
        jacketM.Sku = "JKT-M";
        jacketM.CostOfGoods = 80m;
        var jacketL = builder.CreateProduct("Alpine Jacket - L", rootJacket, price: 200m);
        jacketL.Sku = "JKT-L";
        jacketL.CostOfGoods = 80m;

        var inv = CreateUsdInvoice(builder, customerEmail: "shopper@test.com", total: 600m);
        inv.DateCreated = now;
        var order = builder.CreateOrder(invoice: inv, status: OrderStatus.Completed);

        var liM = builder.CreateLineItem(order, jacketM, quantity: 2, amount: 200m, cost: 80m);
        builder.CreateLineItem(order, jacketL, quantity: 1, amount: 200m, cost: 80m);

        // Completed RMA return of 1 unit of JKT-M
        var reason = new ReturnReason { Name = "Too small", IsActive = true };
        var rma = new Return
        {
            Invoice = inv,
            InvoiceId = inv.Id,
            OrderId = order.Id,
            CustomerId = inv.CustomerId,
            RmaNumber = "RMA-P7-001",
            Status = ReturnStatus.Completed,
            RefundAmount = 200m,
            CurrencyCode = "USD",
            DateRequested = now,
            DateCompleted = now.AddDays(1),
            LineItems =
            [
                new ReturnLineItem
                {
                    OriginalLineItemId = liM.Id,
                    ProductId = jacketM.Id,
                    Sku = jacketM.Sku,
                    Name = jacketM.Name,
                    QuantityRequested = 1,
                    QuantityReceived = 1,
                    UnitPrice = 200m,
                    RefundAmount = 200m,
                    ReturnReason = reason
                }
            ]
        };
        _fixture.DbContext.ReturnReasons.Add(reason);
        _fixture.DbContext.Returns.Add(rma);

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD");

        // Group by SKU
        var bySku = await svc.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(3),
            GroupBy = ProductPerformanceGroupBy.Sku
        });
        bySku.TotalUnitsSold.ShouldBe(3);
        bySku.TotalUnitsReturned.ShouldBe(1);
        bySku.TotalGrossRevenue.ShouldBe(600m);
        bySku.TotalReturnsAmount.ShouldBe(200m);
        bySku.TotalNetRevenue.ShouldBe(400m);
        bySku.TotalCost.ShouldBe(240m);
        bySku.TotalGrossProfit.ShouldBe(160m);

        var rowM = bySku.Items.Single(r => r.GroupKey == "JKT-M");
        rowM.UnitsSold.ShouldBe(2);
        rowM.UnitsReturned.ShouldBe(1);
        rowM.ReturnRatePercent.ShouldBe(50m);
        rowM.NetRevenue.ShouldBe(200m); // 400 gross - 200 return

        // Group by ProductRoot merges M + L into 1 row
        var byProduct = await svc.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(3),
            GroupBy = ProductPerformanceGroupBy.Product
        });
        byProduct.Items.Count.ShouldBe(1);
        byProduct.Items[0].UnitsSold.ShouldBe(3);

        // Group by Collection
        var byCollection = await svc.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(3),
            GroupBy = ProductPerformanceGroupBy.Collection
        });
        byCollection.Items.Single().Label.ShouldBe("Outerwear");

        // Group by Vendor
        var byVendor = await svc.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(3),
            GroupBy = ProductPerformanceGroupBy.Vendor
        });
        byVendor.Items.Single().Label.ShouldBe("Nordic Peak");

        // Best sellers sorted by UnitsSold descending
        var bestSellers = await svc.GetBestSellersReportAsync(new BestSellersReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(3),
            Take = 5
        });
        bestSellers.Items.Count.ShouldBe(2);
        bestSellers.Items[0].Sku.ShouldBe("JKT-M");
        bestSellers.Items[0].UnitsSold.ShouldBe(2);
    }

    #endregion

    #region Dimensional Sales & Payment FX Reconciliation

    [Fact]
    public async Task DimensionalSalesAndPaymentReconciliation_ComputesChannelDiscountCodeAndRealizedFxVariance()
    {
        var now = new DateTime(2026, 10, 12, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Autumn 10% Off",
            Code = "AUTUMN10",
            Method = DiscountMethod.Code,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.Percentage,
            Value = 10m
        };
        _fixture.DbContext.Discounts.Add(discount);

        // Invoice 1: Web channel, EUR in USD store, locked pricing rate 1.10 (100 EUR -> 110 USD), settled at 112.50 USD (+2.50 FX gain)
        var eurInv = CreateUsdInvoice(builder, customerEmail: "eur@test.com", total: 100m);
        eurInv.DateCreated = now;
        eurInv.CurrencyCode = "EUR";
        eurInv.StoreCurrencyCode = "USD";
        eurInv.PricingExchangeRate = 1.10m;
        eurInv.SubTotal = 110m;
        eurInv.SubTotalInStoreCurrency = 121m;
        eurInv.Discount = 10m;
        eurInv.DiscountInStoreCurrency = 11m;
        eurInv.AdjustedSubTotal = 100m;
        eurInv.Tax = 0m;
        eurInv.TaxInStoreCurrency = 0m;
        eurInv.Total = 100m;
        eurInv.TotalInStoreCurrency = 110m;
        eurInv.Source = new InvoiceSource { Type = Constants.InvoiceSources.Web, DisplayName = "Online Store" };

        var eurPay = builder.CreatePayment(eurInv, amount: 100m, currencyCode: "EUR");
        eurPay.PaymentProviderAlias = "stripe";
        eurPay.AmountInStoreCurrency = 110m;
        eurPay.SettlementCurrencyCode = "USD";
        eurPay.SettlementAmount = 112.50m;
        eurPay.SettlementExchangeRate = 1.125m;
        eurPay.DateCreated = now;

        _fixture.DbContext.DiscountUsages.Add(new DiscountUsage
        {
            Id = Guid.NewGuid(),
            DiscountId = discount.Id,
            InvoiceId = eurInv.Id,
            Amount = 10m,
            DateCreated = now
        });

        // Invoice 2: UCP channel, USD, with a partial refund
        var ucpInv = CreateUsdInvoice(builder, customerEmail: "agent@test.com", total: 200m);
        ucpInv.DateCreated = now;
        ucpInv.Source = new InvoiceSource { Type = Constants.InvoiceSources.Ucp, DisplayName = "UCP Agent" };

        var ucpPay = builder.CreatePayment(ucpInv, amount: 200m, currencyCode: "USD");
        ucpPay.PaymentProviderAlias = "stripe";
        ucpPay.AmountInStoreCurrency = 200m;
        ucpPay.DateCreated = now;

        var ucpRefund = builder.CreatePayment(ucpInv, amount: -50m, currencyCode: "USD");
        ucpRefund.PaymentProviderAlias = "stripe";
        ucpRefund.PaymentType = PaymentType.PartialRefund;
        ucpRefund.AmountInStoreCurrency = -50m;
        ucpRefund.DateCreated = now;

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD");

        // Channel dimension
        var byChannel = await svc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            Dimension = SalesDimension.Channel
        });
        byChannel.Items.Count.ShouldBe(2);
        byChannel.Items.Single(r => r.DimensionKey == "ucp").TotalSales.ShouldBe(150m); // 200 - 50 refund
        byChannel.Items.Single(r => r.DimensionKey == "web").TotalSales.ShouldBe(110m);

        // Currency dimension includes native total
        var byCurrency = await svc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            Dimension = SalesDimension.Currency
        });
        var eurRow = byCurrency.Items.Single(r => r.DimensionKey == "EUR");
        eurRow.NativeTotalSales.ShouldBe(100m);
        eurRow.NativeCurrencyCode.ShouldBe("EUR");
        eurRow.TotalSales.ShouldBe(110m);

        // Discount Code dimension
        var byDiscount = await svc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            Dimension = SalesDimension.DiscountCode
        });
        byDiscount.Items.Single().Label.ShouldBe("AUTUMN10");
        byDiscount.Items.Single().Discounts.ShouldBe(11m); // 10 EUR * 1.10
        byDiscount.TotalOrders.ShouldBe(1);
        byDiscount.TotalSales.ShouldBe(110m);

        // Payment & FX Reconciliation
        var recon = await svc.GetPaymentReconciliationReportAsync(new PaymentReconciliationReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1)
        });
        recon.TotalCaptured.ShouldBe(310m); // 110 + 200
        recon.TotalRefunded.ShouldBe(50m);
        recon.TotalNetCollected.ShouldBe(260m);
        recon.TotalSettledAmount.ShouldBe(112.50m);
        recon.TotalExpectedStoreAmount.ShouldBe(110m);
        recon.TotalRealizedFxVariance.ShouldBe(2.50m); // +$2.50 FX gain
    }

    #endregion

    #region Inventory Valuation, Sell-Through, Low Stock & Dead Stock

    [Fact]
    public async Task InventoryValuationReport_ComputesValuationSellThroughLowOutOfStockAndDeadStock()
    {
        var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Central Warehouse", "GB");

        // 1. Healthy fast-mover: 10 on hand, 10 sold -> 50% sell-through
        var fastRoot = builder.CreateProductRoot("Fast Sneaker");
        var fast = builder.CreateProduct("Fast Sneaker", fastRoot, price: 100m);
        fast.Sku = "SNK-FAST";
        fast.CostOfGoods = 40m;
        fast.DateCreated = now.AddDays(-90);
        builder.CreateProductWarehouse(fast, warehouse, stock: 10, trackStock: true, reorderPoint: 3);

        // 2. Low stock item: 3 on hand, reorder point 5
        var lowRoot = builder.CreateProductRoot("Low Stock Hat");
        var low = builder.CreateProduct("Low Stock Hat", lowRoot, price: 30m);
        low.Sku = "HAT-LOW";
        low.CostOfGoods = 10m;
        low.DateCreated = now.AddDays(-10);
        builder.CreateProductWarehouse(low, warehouse, stock: 3, trackStock: true, reorderPoint: 5);

        // 3. Out of stock item: 0 on hand
        var oosRoot = builder.CreateProductRoot("Sold Out Scarf");
        var oos = builder.CreateProduct("Sold Out Scarf", oosRoot, price: 25m);
        oos.Sku = "SCF-OOS";
        oos.CostOfGoods = 8m;
        builder.CreateProductWarehouse(oos, warehouse, stock: 0, trackStock: true);

        // 4. Dead stock item: 20 on hand, zero sales, created 120 days ago
        var deadRoot = builder.CreateProductRoot("Aged Coat");
        var dead = builder.CreateProduct("Aged Coat", deadRoot, price: 150m);
        dead.Sku = "COT-DEAD";
        dead.CostOfGoods = 50m;
        dead.DateCreated = now.AddDays(-120);
        builder.CreateProductWarehouse(dead, warehouse, stock: 20, trackStock: true, reorderPoint: 2);

        // 5. Newly created item: 8 on hand, zero sales, created 5 days ago -> must remain Healthy (not DeadStock)
        var freshRoot = builder.CreateProductRoot("New Arrival Tee");
        var fresh = builder.CreateProduct("New Arrival Tee", freshRoot, price: 20m);
        fresh.Sku = "TEE-NEW";
        fresh.CostOfGoods = 5m;
        fresh.DateCreated = now.AddDays(-5);
        builder.CreateProductWarehouse(fresh, warehouse, stock: 8, trackStock: true, reorderPoint: 2);

        // Sales in period for fast mover (10 units) and low stock item (2 units)
        var inv = CreateUsdInvoice(builder, customerEmail: "inv@test.com", total: 1060m);
        inv.DateCreated = now.AddDays(-2);
        var order = builder.CreateOrder(invoice: inv, warehouse: warehouse, status: OrderStatus.Completed);
        builder.CreateLineItem(order, fast, quantity: 10, amount: 100m, cost: 40m);
        builder.CreateLineItem(order, low, quantity: 2, amount: 30m, cost: 10m);

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD", lowStockThreshold: 5);
        var report = await svc.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = now.AddDays(-30),
            EndDate = now,
            DeadStockDays = 60
        });

        report.TotalSkus.ShouldBe(5);
        report.TotalOnHandUnits.ShouldBe(41); // 10 + 3 + 0 + 20 + 8
        report.TotalInventoryCostValue.ShouldBe(1470m); // 400 + 30 + 0 + 1000 + 40
        report.TotalInventoryRetailValue.ShouldBe(4250m); // 1000 + 90 + 0 + 3000 + 160
        report.LowStockCount.ShouldBe(1);
        report.OutOfStockCount.ShouldBe(1);
        report.DeadStockCount.ShouldBe(1);
        report.DeadStockCostValue.ShouldBe(1000m);

        report.Items.Single(r => r.Sku == "TEE-NEW").HealthStatus.ShouldBe("Healthy");

        var fastRow = report.Items.Single(r => r.Sku == "SNK-FAST");
        fastRow.HealthStatus.ShouldBe("Healthy");
        fastRow.SellThroughRatePercent.ShouldBe(50m); // 10 / (10 + 10)

        var deadOnly = await svc.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = now.AddDays(-30),
            EndDate = now,
            Filter = InventoryHealthFilter.DeadStock,
            DeadStockDays = 60
        });
        deadOnly.Items.Count.ShouldBe(1);
        deadOnly.Items[0].Sku.ShouldBe("COT-DEAD");
    }

    #endregion

    #region Customer LTV & Cohort Retention

    [Fact]
    public async Task CustomerCohortReport_ComputesFirstTimeVsReturningLtvPercentilesAndCohortMatrix()
    {
        var builder = _fixture.CreateDataBuilder();

        var alice = builder.CreateCustomer("alice@test.com");

        // Customer A: acquired Jan 2026 ($100), repeats Feb 2026 ($150) & Mar 2026 ($250) -> LTV $500
        var invA1 = CreateUsdInvoice(builder, total: 100m, customer: alice);
        invA1.DateCreated = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var invA2 = CreateUsdInvoice(builder, total: 150m, customer: alice);
        invA2.DateCreated = new DateTime(2026, 2, 12, 12, 0, 0, DateTimeKind.Utc);
        var invA3 = CreateUsdInvoice(builder, total: 250m, customer: alice);
        invA3.DateCreated = new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);

        // Customer B: acquired Jan 2026 ($100), does not repeat -> LTV $100
        var invB1 = CreateUsdInvoice(builder, customerEmail: "bob@test.com", total: 100m);
        invB1.DateCreated = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);

        // Customer C: acquired Mar 2026 ($300) -> LTV $300 (first-time customer in Mar period)
        var invC1 = CreateUsdInvoice(builder, customerEmail: "carol@test.com", total: 300m);
        invC1.DateCreated = new DateTime(2026, 3, 20, 12, 0, 0, DateTimeKind.Utc);

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD");
        var report = await svc.GetCustomerCohortReportAsync(new CustomerCohortReportParameters
        {
            StartDate = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 3, 31, 0, 0, 0, DateTimeKind.Utc),
            MaxCohortMonths = 6
        });

        // March active customers: Carol (new, $300) + Alice (returning, $250)
        report.NewCustomerCount.ShouldBe(1);
        report.ReturningCustomerCount.ShouldBe(1);
        report.NewCustomerRevenue.ShouldBe(300m);
        report.ReturningCustomerRevenue.ShouldBe(250m);
        report.ReturningCustomerRatePercent.ShouldBe(50m);

        // LTV across [100, 300, 500]
        report.TotalCustomersWithOrders.ShouldBe(3);
        report.AverageLtv.ShouldBe(300m);
        report.MedianLtv.ShouldBe(300m);
        report.RepeatPurchaseRatePercent.ShouldBe(33.33m);

        // Cohort 2026-01 has 2 customers: M+0 = 100% (2/2), M+1 = 50% (1/2), M+2 = 50% (1/2)
        var janCohort = report.Cohorts.Single(c => c.CohortMonth == "2026-01");
        janCohort.CohortSize.ShouldBe(2);
        janCohort.Periods.Single(p => p.MonthOffset == 0).RetentionRatePercent.ShouldBe(100m);
        janCohort.Periods.Single(p => p.MonthOffset == 1).RetentionRatePercent.ShouldBe(50m);
        janCohort.Periods.Single(p => p.MonthOffset == 2).RetentionRatePercent.ShouldBe(50m);
    }

    #endregion

    #region Streaming CSV & OpenXML XLSX Exports + Formula Sanitization

    [Fact]
    public async Task ReportExportService_WritesValidSanitizedCsvAndOpenXmlXlsxForAllReportTypes()
    {
        var now = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("=HYPERLINK(\"http://evil\",\"WH\")", "GB");
        var root = builder.CreateProductRoot("=CMD|' /C calc'!A0");
        root.ShoppingFeedBrand = "+EvilVendor";
        var prod = builder.CreateProduct("=1+1", root, price: 100m);
        prod.Sku = "SKU-SAFE-1";
        prod.CostOfGoods = 40m;
        builder.CreateProductWarehouse(prod, warehouse, stock: 5, trackStock: true);

        var inv = CreateUsdInvoice(builder, customerEmail: "buyer@test.com", total: 120m);
        inv.DateCreated = now;
        inv.SubTotal = 100m;
        inv.AdjustedSubTotal = 100m;
        inv.Tax = 20m;
        inv.Total = 120m;
        inv.ShippingAddress.CountryCode = "GB";
        inv.ShippingAddress.Country = "United Kingdom";
        var order = builder.CreateOrder(invoice: inv, warehouse: warehouse, status: OrderStatus.Completed);
        builder.CreateLineItem(order, prod, quantity: 1, amount: 100m, cost: 40m, isTaxable: true, taxRate: 20m);
        builder.CreatePayment(inv, amount: 120m, currencyCode: "USD").DateCreated = now;

        await builder.SaveChangesAsync();

        var reportingSvc = CreateReportingService("USD");
        var financialSvc = CreateFinancialReportingService("USD");
        var exportSvc = new ReportExportService(reportingSvc, financialSvc);

        foreach (var reportType in Enum.GetValues<ReportExportType>())
        {
            // 1. CSV export
            using (var csvStream = new MemoryStream())
            {
                var csvParams = new ReportExportParameters
                {
                    ReportType = reportType,
                    Format = ReportExportFormat.Csv,
                    StartDate = now.AddDays(-5),
                    EndDate = now.AddDays(1)
                };
                var desc = exportSvc.DescribeExport(csvParams);
                desc.FileName.ShouldEndWith(".csv");
                desc.ContentType.ShouldContain("text/csv");

                await exportSvc.WriteExportAsync(csvParams, csvStream);
                csvStream.Length.ShouldBeGreaterThan(10);

                var bytes = csvStream.ToArray();
                // Verify UTF-8 BOM
                bytes[0].ShouldBe((byte)0xEF);
                bytes[1].ShouldBe((byte)0xBB);
                bytes[2].ShouldBe((byte)0xBF);

                var csvText = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                if (reportType == ReportExportType.ProductPerformance)
                {
                    // Formula-injection prefixes MUST be neutralized with leading single quote
                    csvText.ShouldContain("'=CMD");
                    csvText.ShouldContain("'+EvilVendor");
                }
            }

            // 2. XLSX export (OpenXML zip package validation)
            using (var xlsxStream = new MemoryStream())
            {
                var xlsxParams = new ReportExportParameters
                {
                    ReportType = reportType,
                    Format = ReportExportFormat.Xlsx,
                    StartDate = now.AddDays(-5),
                    EndDate = now.AddDays(1)
                };
                var desc = exportSvc.DescribeExport(xlsxParams);
                desc.FileName.ShouldEndWith(".xlsx");
                desc.ContentType.ShouldBe("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");

                await exportSvc.WriteExportAsync(xlsxParams, xlsxStream);
                xlsxStream.Position = 0;

                using var archive = new ZipArchive(xlsxStream, ZipArchiveMode.Read);
                archive.GetEntry("[Content_Types].xml").ShouldNotBeNull();
                archive.GetEntry("_rels/.rels").ShouldNotBeNull();
                archive.GetEntry("xl/workbook.xml").ShouldNotBeNull();
                archive.GetEntry("xl/_rels/workbook.xml.rels").ShouldNotBeNull();
                archive.GetEntry("xl/styles.xml").ShouldNotBeNull();
                var sheet1Entry = archive.GetEntry("xl/worksheets/sheet1.xml");
                sheet1Entry.ShouldNotBeNull();

                // Ensure well-formed XML across every entry in the OOXML package
                foreach (var entry in archive.Entries)
                {
                    using var entryStream = entry.Open();
                    var doc = XDocument.Load(entryStream);
                    doc.Root.ShouldNotBeNull();
                }

                if (reportType is ReportExportType.SalesBreakdown or ReportExportType.CustomerCohorts)
                {
                    archive.GetEntry("xl/worksheets/sheet2.xml").ShouldNotBeNull();
                }

                if (reportType == ReportExportType.ProductPerformance)
                {
                    using var s1 = sheet1Entry!.Open();
                    var sheetXml = new StreamReader(s1, Encoding.UTF8).ReadToEnd();
                    sheetXml.ShouldContain("'=CMD");
                    sheetXml.ShouldContain("'+EvilVendor");
                }
            }
        }
    }

    [Fact]
    public async Task ReportingApiController_ValidatesFormatAndDateRangeAndReturnsStreamActionResult()
    {
        var reportingSvc = CreateReportingService("USD");
        var financialSvc = CreateFinancialReportingService("USD");
        var exportSvc = new ReportExportService(reportingSvc, financialSvc);
        var controller = new ReportingApiController(reportingSvc, financialSvc, exportSvc);

        var today = new DateTime(2026, 11, 15, 0, 0, 0, DateTimeKind.Utc);

        // Invalid format -> 400 BadRequest
        var badFormat = await controller.GetTaxLiability(today, today, format: "xml");
        badFormat.Result.ShouldBeOfType<BadRequestObjectResult>();

        // Invalid enum -> 400 BadRequest
        var badReportType = controller.ExportReport((ReportExportType)999, today, today);
        badReportType.ShouldBeOfType<BadRequestObjectResult>();

        // Reversed dates -> 400 BadRequest
        var badDates = await controller.GetBestSellers(today, today.AddDays(-2));
        badDates.Result.ShouldBeOfType<BadRequestObjectResult>();

        // format=xlsx returns ReportExportActionResult
        var xlsxResult = await controller.GetProductPerformance(today.AddDays(-7), today, format: "xlsx");
        xlsxResult.Result.ShouldNotBeNull();
        xlsxResult.Result!.GetType().Name.ShouldBe("ReportExportActionResult");

        // format=csv on breakdown returns ReportExportActionResult
        var csvResult = await controller.GetBreakdown(today.AddDays(-7), today, format: "csv");
        csvResult.Result.ShouldNotBeNull();
        csvResult.Result!.GetType().Name.ShouldBe("ReportExportActionResult");
    }

    [Fact]
    public async Task MultiStoreIsolation_ScopesTaxLiabilityAndInventoryValuationToActiveStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        if (defaultStore == null)
        {
            var createdDefault = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
            {
                DisplayName = "US Default Store",
                StoreKey = "us-default",
                StoreCurrencyCode = "USD"
            });
            createdDefault.Success.ShouldBeTrue();
            defaultStore = createdDefault.ResultObject!;
        }

        var secondStoreResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu-store",
            StoreCurrencyCode = "USD"
        });
        secondStoreResult.Success.ShouldBeTrue();
        var secondStore = secondStoreResult.ResultObject!;

        var now = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        var whDefault = builder.CreateWarehouse("Default WH", "US");
        var whEu = builder.CreateWarehouse("EU WH", "DE");

        var rootA = builder.CreateProductRoot("Store A Product");
        var prodA = builder.CreateProduct("Store A Product", rootA, price: 50m);
        prodA.Sku = "SKU-STORE-A";
        prodA.CostOfGoods = 20m;
        builder.CreateProductWarehouse(prodA, whDefault, stock: 10, trackStock: true);

        var rootB = builder.CreateProductRoot("Store B Product");
        var prodB = builder.CreateProduct("Store B Product", rootB, price: 80m);
        prodB.Sku = "SKU-STORE-B";
        prodB.CostOfGoods = 30m;
        builder.CreateProductWarehouse(prodB, whEu, stock: 5, trackStock: true);

        var invA = CreateUsdInvoice(builder, customerEmail: "a@storea.test", total: 110m);
        invA.StoreId = defaultStore.Id;
        invA.DateCreated = now;
        invA.SubTotal = 100m;
        invA.AdjustedSubTotal = 100m;
        invA.Tax = 10m;
        invA.Total = 110m;
        invA.ShippingAddress.CountryCode = "US";

        var invB = CreateUsdInvoice(builder, customerEmail: "b@storeb.test", total: 240m);
        invB.StoreId = secondStore.Id;
        invB.DateCreated = now;
        invB.SubTotal = 200m;
        invB.AdjustedSubTotal = 200m;
        invB.Tax = 40m;
        invB.Total = 240m;
        invB.ShippingAddress.CountryCode = "DE";

        await builder.SaveChangesAsync();

        // Restrict EU Store to its own product & warehouse
        await multiStoreService.SetStoreProductsAsync(secondStore.Id, restrictCatalogToAssignedProducts: true, [rootB.Id]);
        await multiStoreService.SetStoreWarehousesAsync(secondStore.Id, restrictWarehousesToAssigned: true, [whEu.Id]);

        var svc = CreateFinancialReportingService("USD", storeContext: storeContext);

        using (storeContext.BeginScope(secondStore.Id))
        {
            var tax = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
            {
                StartDate = now.AddDays(-1),
                EndDate = now.AddDays(1)
            });
            tax.TotalInvoiceCount.ShouldBe(1);
            tax.TotalTaxCollected.ShouldBe(40m);
            tax.Items.Single().CountryCode.ShouldBe("DE");

            var invReport = await svc.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
            {
                StartDate = now.AddDays(-7),
                EndDate = now
            });
            invReport.TotalSkus.ShouldBe(1);
            invReport.Items.Single().Sku.ShouldBe("SKU-STORE-B");
            invReport.TotalInventoryCostValue.ShouldBe(150m);
        }
    }

    #endregion
}
