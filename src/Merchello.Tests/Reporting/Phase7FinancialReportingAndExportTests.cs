using System.Globalization;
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
using Merchello.Core.Reporting.Export;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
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
            // Production InvoiceService.CollectDiscountAmounts persists DiscountUsage.Amount in store currency (10 EUR * 1.10 = 11 USD)
            Amount = 11m,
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

    #region Adversarial Audit Regression Tests (P0/P1/P2/P3)

    [Fact]
    public async Task ProductPerformance_BacksOutTaxFromRmaReturns_ExcludesUnreceivedUnits_HandlesB2bGrossAndMultiCollectionSearch()
    {
        var now = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        var colA = builder.CreateProductCollection("Summer Sale");
        var colB = builder.CreateProductCollection("Sale Outerwear");
        var root = builder.CreateProductRoot("Storm Jacket");
        root.Collections.Add(colA);
        root.Collections.Add(colB);
        var jacket = builder.CreateProduct("Storm Jacket - M", root, price: 100m);
        jacket.Sku = "STM-M";
        jacket.CostOfGoods = 40m;
        var cap = builder.CreateProduct("Storm Cap", root, price: 50m);
        cap.Sku = "STM-CAP";
        cap.CostOfGoods = 15m;

        // 1. Exclusive-tax invoice: £100 jacket + £50 cap + 20% VAT (£30 tax) = £180 total
        var inv1 = builder.CreateInvoice(customerEmail: "vat@test.com", total: 180m);
        inv1.DateCreated = now;
        inv1.CurrencyCode = "GBP";
        inv1.StoreCurrencyCode = "GBP";
        inv1.PricesIncludeTax = false;
        inv1.SubTotal = 150m;
        inv1.AdjustedSubTotal = 150m;
        inv1.Tax = 30m;
        inv1.Total = 180m;
        var order1 = builder.CreateOrder(invoice: inv1, status: OrderStatus.Completed);
        var liJacket = builder.CreateLineItem(order1, jacket, quantity: 1, amount: 100m, cost: 40m, isTaxable: true, taxRate: 20m);
        var liCap = builder.CreateLineItem(order1, cap, quantity: 1, amount: 50m, cost: 15m, isTaxable: true, taxRate: 20m);

        // Multi-item RMA with DateReceived set: jacket received & refunded £120 (inc 20% VAT), cap NOT received (qtyReceived = 0, refund = 0)
        var reason = new ReturnReason { Name = "Defective", IsActive = true };
        _fixture.DbContext.ReturnReasons.Add(reason);
        _fixture.DbContext.Returns.Add(new Return
        {
            Invoice = inv1,
            InvoiceId = inv1.Id,
            OrderId = order1.Id,
            CustomerId = inv1.CustomerId,
            RmaNumber = "RMA-TAX-01",
            Status = ReturnStatus.Completed,
            ReturnType = ReturnType.Refund,
            RefundAmount = 120m,
            CurrencyCode = "GBP",
            DateRequested = now,
            DateReceived = now.AddHours(2),
            DateCompleted = now.AddHours(3),
            LineItems =
            [
                new ReturnLineItem
                {
                    OriginalLineItemId = liJacket.Id,
                    ProductId = jacket.Id,
                    Sku = jacket.Sku,
                    Name = jacket.Name,
                    QuantityRequested = 1,
                    QuantityReceived = 1,
                    UnitPrice = 100m,
                    RefundAmount = 120m, // Tax-inclusive (100 + 20% VAT)
                    ReturnReason = reason
                },
                new ReturnLineItem
                {
                    OriginalLineItemId = liCap.Id,
                    ProductId = cap.Id,
                    Sku = cap.Sku,
                    Name = cap.Name,
                    QuantityRequested = 1,
                    QuantityReceived = 0, // Never sent back!
                    UnitPrice = 50m,
                    RefundAmount = 0m,
                    ReturnReason = reason
                }
            ]
        });

        // 2. B2B tax-exempt gross-priced invoice (£120 gross stripped to £100 AdjustedSubTotal, Tax = 0)
        var b2bInv = builder.CreateInvoice(customerEmail: "b2b@test.com", total: 100m);
        b2bInv.DateCreated = now;
        b2bInv.CurrencyCode = "GBP";
        b2bInv.StoreCurrencyCode = "GBP";
        b2bInv.PricesIncludeTax = true;
        b2bInv.SubTotal = 120m;
        b2bInv.AdjustedSubTotal = 100m;
        b2bInv.Tax = 0m;
        b2bInv.Total = 100m;
        b2bInv.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        var b2bOrder = builder.CreateOrder(invoice: b2bInv, status: OrderStatus.Completed);
        builder.CreateLineItem(b2bOrder, jacket, quantity: 1, amount: 120m, cost: 40m, isTaxable: true, taxRate: 20m);

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("GBP");
        var bySku = await svc.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            GroupBy = ProductPerformanceGroupBy.Sku
        });

        var jacketRow = bySku.Items.Single(r => r.GroupKey == "STM-M");
        // Gross: £100 (inv1) + £100 (b2bInv, NOT double-stripped to £83.33!) = £200
        jacketRow.GrossRevenue.ShouldBe(200m);
        // RMA RefundAmount £120 backed out by 20% VAT => £100 ex-VAT (NOT £120!)
        jacketRow.ReturnsAmount.ShouldBe(100m);
        jacketRow.NetRevenue.ShouldBe(100m);
        jacketRow.UnitsReturned.ShouldBe(1);

        var capRow = bySku.Items.Single(r => r.GroupKey == "STM-CAP");
        // Cap had QuantityReceived = 0 with DateReceived != null => must NOT count as returned
        capRow.UnitsReturned.ShouldBe(0);
        capRow.ReturnRatePercent.ShouldBe(0m);

        // Multi-collection search ("Sale" matches BOTH Summer Sale and Sale Outerwear) must NOT double-count totals
        var byCollection = await svc.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = now.AddDays(-1),
            EndDate = now.AddDays(1),
            GroupBy = ProductPerformanceGroupBy.Collection,
            Search = "Sale"
        });
        byCollection.Items.Count.ShouldBe(2);
        byCollection.TotalUnitsSold.ShouldBe(3); // 2 jackets + 1 cap (counted ONCE, not 6!)
        byCollection.TotalGrossRevenue.ShouldBe(250m); // 200 + 50 (NOT 500!)
        byCollection.TotalReturnsAmount.ShouldBe(100m); // NOT 200!
        byCollection.TotalNetRevenue.ShouldBe(150m);
        byCollection.TotalOrderCount.ShouldBe(2);
    }

    [Fact]
    public async Task TaxLiability_DeductsRefunds_FiltersTotalInvoiceCount_HandlesShippingDiscountUnstampedTaxAndOriginSource()
    {
        var jan10 = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var feb10 = new DateTime(2026, 2, 10, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var stdTax = builder.CreateTaxGroup("Standard 20%", 20m);

        // 1. UK invoice: £100 product @ 20% (£20 tax) + £10 shipping taxed @ 20% (£2 tax, EffectiveShippingTaxRate NOT stamped!) = £132
        var ukInv = builder.CreateInvoice(customerEmail: "uk-tax@test.com", total: 132m);
        ukInv.DateCreated = jan10;
        ukInv.CurrencyCode = "GBP";
        ukInv.StoreCurrencyCode = "GBP";
        ukInv.SubTotal = 100m;
        ukInv.AdjustedSubTotal = 100m;
        ukInv.Tax = 22m;
        ukInv.Total = 132m;
        ukInv.ShippingAddress.CountryCode = "GB";
        ukInv.ShippingAddress.Country = "United Kingdom";
        var ukOrder = builder.CreateOrder(invoice: ukInv, status: OrderStatus.Completed);
        ukOrder.ShippingCost = 10m;
        var ukLine = builder.CreateLineItem(ukOrder, name: "Widget", quantity: 1, amount: 100m, cost: 30m, isTaxable: true, taxRate: 20m);
        ukLine.TaxGroupId = stdTax.Id;

        var ukPay = builder.CreatePayment(ukInv, amount: 132m, currencyCode: "GBP");
        ukPay.DateCreated = jan10;

        // Cross-period 50% partial refund in February (£66 = £55 net + £11 tax)
        var ukFebRefund = builder.CreatePayment(ukInv, amount: -66m, currencyCode: "GBP");
        ukFebRefund.PaymentType = PaymentType.PartialRefund;
        ukFebRefund.ParentPaymentId = ukPay.Id;
        ukFebRefund.DateCreated = feb10;

        // 2. DE invoice with FreeShipping discount (£10 shipping discount must reduce shipping, NOT product sales!)
        var deInv = builder.CreateInvoice(customerEmail: "de-tax@test.com", total: 119m);
        deInv.DateCreated = jan10;
        deInv.CurrencyCode = "GBP";
        deInv.StoreCurrencyCode = "GBP";
        deInv.SubTotal = 100m;
        deInv.Discount = 10m;
        deInv.AdjustedSubTotal = 100m;
        deInv.Tax = 19m;
        deInv.Total = 119m;
        deInv.ShippingAddress.CountryCode = "DE";
        deInv.ShippingAddress.Country = "Germany";
        var deOrder = builder.CreateOrder(invoice: deInv, status: OrderStatus.Completed);
        deOrder.ShippingCost = 10m;
        var deLine = builder.CreateLineItem(deOrder, name: "Gear", quantity: 1, amount: 100m, cost: 30m, isTaxable: true, taxRate: 19m);
        deLine.TaxGroupId = stdTax.Id;
        var freeShipDisc = builder.CreateLineItem(deOrder, name: "Free Shipping", quantity: 1, amount: -10m, cost: 0m, isTaxable: false, taxRate: 0m);
        freeShipDisc.LineItemType = LineItemType.Discount;
        freeShipDisc.ExtendedData[Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping);

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("GBP");

        // January unfiltered: UK product (£100, £20 tax) + UK shipping (£10, £2 tax — NOT dumped onto product!) + DE product (£100, £19 tax)
        var janAll = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc)
        });
        janAll.TotalInvoiceCount.ShouldBe(2);
        janAll.TotalTaxCollected.ShouldBe(41m);
        var ukShipRow = janAll.Items.Single(r => r.CountryCode == "GB" && r.TaxGroupName == "Shipping");
        ukShipRow.TaxStatus.ShouldBe("Taxable");
        ukShipRow.TaxCollected.ShouldBe(2m);
        var ukProdRow = janAll.Items.Single(r => r.CountryCode == "GB" && r.TaxGroupName == "Standard 20%");
        ukProdRow.TaxCollected.ShouldBe(20m);
        var deProdRow = janAll.Items.Single(r => r.CountryCode == "DE");
        deProdRow.TaxableSales.ShouldBe(100m); // FreeShipping discount did NOT reduce product sales to £90!
        deProdRow.TaxCollected.ShouldBe(19m);

        // Filtered by DE must report TotalInvoiceCount = 1 (NOT 2!)
        var janDe = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            CountryCode = "DE"
        });
        janDe.TotalInvoiceCount.ShouldBe(1);
        janDe.TotalTaxCollected.ShouldBe(19m);

        // February (zero new invoices, £66 refund on Jan UK invoice) deducts £55 net sales and £11 tax collected!
        var febReport = await svc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc)
        });
        febReport.TotalInvoiceCount.ShouldBe(1);
        febReport.TotalNetSales.ShouldBe(-55m);
        febReport.TotalTaxableSales.ShouldBe(-55m);
        febReport.TotalTaxCollected.ShouldBe(-11m);

        // Origin-based TaxCalculationSource attributes tax to warehouse origin country
        var originWh = builder.CreateWarehouse("US Origin Hub", "US");
        originWh.Address.CountyState.RegionCode = "CA";
        originWh.Address.CountyState.Name = "California";
        ukOrder.WarehouseId = originWh.Id;
        await builder.SaveChangesAsync();

        var originSvc = new FinancialReportingService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = "GBP",
                TaxCalculationSource = TaxCalculationSource.Origin
            }));

        var originReport = await originSvc.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            CountryCode = "US"
        });
        originReport.TotalInvoiceCount.ShouldBe(1);
        originReport.Items.All(r => r.CountryCode == "US" && r.RegionCode == "CA").ShouldBeTrue();
    }

    [Fact]
    public async Task DimensionalSales_ReconcilesCrossPeriodRefundsWithSalesBreakdown_ProratesMultiDiscounts_AndDeduplicatesVendorOrders()
    {
        var jan15 = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var feb15 = new DateTime(2026, 2, 15, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        var discA = new Discount { Id = Guid.NewGuid(), Name = "Save 10", Code = "SAVE10", Method = DiscountMethod.Code, Status = DiscountStatus.Active, ValueType = DiscountValueType.FixedAmount, Value = 10m };
        var discB = new Discount { Id = Guid.NewGuid(), Name = "Bonus 5", Code = "BONUS5", Method = DiscountMethod.Code, Status = DiscountStatus.Active, ValueType = DiscountValueType.FixedAmount, Value = 5m };
        _fixture.DbContext.Discounts.AddRange(discA, discB);

        var root1 = builder.CreateProductRoot("Vendor A Item");
        root1.Vendor = "Alpha Co";
        var prod1 = builder.CreateProduct("Vendor A Item", root1, price: 60m);
        var root2 = builder.CreateProductRoot("Vendor B Item");
        root2.Vendor = "Beta Co";
        var prod2 = builder.CreateProduct("Vendor B Item", root2, price: 40m);

        // Multi-discount, multi-vendor invoice in Jan ($100 gross - $15 discounts = $85 net/total)
        var janInv = CreateUsdInvoice(builder, customerEmail: "cross@test.com", total: 85m);
        janInv.DateCreated = jan15;
        janInv.SubTotal = 100m;
        janInv.SubTotalInStoreCurrency = 100m;
        janInv.Discount = 15m;
        janInv.DiscountInStoreCurrency = 15m;
        janInv.AdjustedSubTotal = 85m;
        janInv.Total = 85m;
        janInv.TotalInStoreCurrency = 85m;
        janInv.Source = new InvoiceSource { Type = Constants.InvoiceSources.Web, DisplayName = "Online Store" };

        var janOrder = builder.CreateOrder(invoice: janInv, status: OrderStatus.Completed);
        builder.CreateLineItem(janOrder, prod1, quantity: 1, amount: 60m, cost: 20m);
        builder.CreateLineItem(janOrder, prod2, quantity: 1, amount: 40m, cost: 15m);

        _fixture.DbContext.DiscountUsages.AddRange(
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discA.Id, InvoiceId = janInv.Id, Amount = 10m, DateCreated = jan15 },
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discB.Id, InvoiceId = janInv.Id, Amount = 5m, DateCreated = jan15 });

        var janPay = builder.CreatePayment(janInv, amount: 85m, currencyCode: "USD");
        janPay.PaymentProviderAlias = "stripe";
        janPay.DateCreated = jan15;

        // Cross-period refund in February (ZERO new invoices in February!)
        var febRefund = builder.CreatePayment(janInv, amount: -85m, currencyCode: "USD");
        febRefund.PaymentType = PaymentType.Refund;
        febRefund.PaymentProviderAlias = "stripe";
        febRefund.ParentPaymentId = janPay.Id;
        febRefund.DateCreated = feb15;

        await builder.SaveChangesAsync();

        var reportingSvc = CreateReportingService("USD");
        var financialSvc = CreateFinancialReportingService("USD");

        // 1. Multi-discount invoice proration in January (no double-counting!)
        var byDiscount = await financialSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            Dimension = SalesDimension.DiscountCode
        });
        byDiscount.Items.Count.ShouldBe(2);
        byDiscount.TotalOrders.ShouldBe(1);
        byDiscount.TotalGrossSales.ShouldBe(100m);
        byDiscount.TotalDiscounts.ShouldBe(15m);
        byDiscount.TotalNetSales.ShouldBe(85m);
        byDiscount.TotalSales.ShouldBe(85m);
        Math.Round(byDiscount.Items.Sum(r => r.TotalSales), 2).ShouldBe(85m);
        Math.Round(byDiscount.Items.Sum(r => r.Discounts), 2).ShouldBe(15m);
        Math.Round(byDiscount.Items.Sum(r => r.ShareOfSalesPercent), 1).ShouldBe(100m);
        foreach (var row in byDiscount.Items)
        {
            row.NetSales.ShouldBe(Math.Round(row.GrossSales - row.Discounts - row.Returns, 2));
        }

        // 2. Vendor dimension distinct TotalOrders = 1 (NOT 2!)
        var byVendor = await financialSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc),
            Dimension = SalesDimension.Vendor
        });
        byVendor.Items.Count.ShouldBe(2);
        byVendor.TotalOrders.ShouldBe(1);

        // 3. Cross-period refund in February (refund-only month) reconciles 1:1 with SalesBreakdown!
        var febStart = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
        var febEnd = new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc);
        var febBreakdown = await reportingSvc.GetSalesBreakdownAsync(febStart, febEnd);
        var febChannel = await financialSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = febStart,
            EndDate = febEnd,
            Dimension = SalesDimension.Channel
        });

        febBreakdown.Returns.ShouldBe(85m);
        febBreakdown.NetSales.ShouldBe(-85m);
        febBreakdown.TotalSales.ShouldBe(-85m);

        febChannel.TotalOrders.ShouldBe(0);
        febChannel.TotalReturns.ShouldBe(febBreakdown.Returns);
        febChannel.TotalNetSales.ShouldBe(febBreakdown.NetSales);
        febChannel.TotalSales.ShouldBe(febBreakdown.TotalSales);
        febChannel.Items.Single().DimensionKey.ShouldBe("web");
        febChannel.Items.Single().Returns.ShouldBe(85m);
        febChannel.Items.Single().TotalSales.ShouldBe(-85m);
    }

    [Fact]
    public async Task PaymentReconciliation_SeparatesDomesticFeesFromFxVariance_NetsSettledRefundsInSameRow_IncludesPriorDisputes_AndWeightsRates()
    {
        var jan10 = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var feb10 = new DateTime(2026, 2, 10, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        // 1. Domestic USD charge on Stripe: $100 captured, Stripe settles $96.80 net of $3.20 processing fee => FX variance MUST be $0!
        var domInv = CreateUsdInvoice(builder, customerEmail: "dom@test.com", total: 100m);
        domInv.DateCreated = feb10;
        var domPay = builder.CreatePayment(domInv, amount: 100m, currencyCode: "USD");
        domPay.PaymentProviderAlias = "stripe";
        domPay.AmountInStoreCurrency = 100m;
        domPay.SettlementCurrencyCode = "USD";
        domPay.SettlementAmount = 96.80m; // balance.Net after $3.20 Stripe fee
        domPay.DateCreated = feb10;

        // 2. Cross-currency EUR captures on Stripe with different amounts to verify amount-weighted FX average + fee separation + same-row refund netting
        var eurInv1 = CreateUsdInvoice(builder, customerEmail: "eur1@test.com", total: 10m);
        eurInv1.DateCreated = feb10;
        eurInv1.CurrencyCode = "EUR";
        eurInv1.StoreCurrencyCode = "USD";
        eurInv1.PricingExchangeRate = 1.00m;
        var eurPay1 = builder.CreatePayment(eurInv1, amount: 10m, currencyCode: "EUR");
        eurPay1.PaymentProviderAlias = "stripe";
        eurPay1.AmountInStoreCurrency = 10m;
        eurPay1.SettlementCurrencyCode = "USD";
        eurPay1.SettlementExchangeRate = 1.00m;
        eurPay1.SettlementAmount = 9.50m; // $0.50 fee, $0 FX variance
        eurPay1.DateCreated = feb10;

        var eurInv2 = CreateUsdInvoice(builder, customerEmail: "eur2@test.com", total: 90m);
        eurInv2.DateCreated = feb10;
        eurInv2.CurrencyCode = "EUR";
        eurInv2.StoreCurrencyCode = "USD";
        eurInv2.PricingExchangeRate = 1.20m;
        var eurPay2 = builder.CreatePayment(eurInv2, amount: 90m, currencyCode: "EUR");
        eurPay2.PaymentProviderAlias = "stripe";
        eurPay2.AmountInStoreCurrency = 108m;
        eurPay2.SettlementCurrencyCode = "USD";
        eurPay2.SettlementExchangeRate = 1.25m; // Gross settled = 90 * 1.25 = $112.50 (+$4.50 FX gain)
        eurPay2.SettlementAmount = 109.50m; // Net settled after $3.00 Stripe fee
        eurPay2.DateCreated = feb10;

        // Refund on eurPay2 has SettlementCurrencyCode = null (as produced by PaymentFactory.CreateRefund) — MUST net in the same stripe/EUR row!
        var eurRefund = builder.CreatePayment(eurInv2, amount: -50m, currencyCode: "EUR");
        eurRefund.PaymentType = PaymentType.PartialRefund;
        eurRefund.PaymentProviderAlias = "stripe";
        eurRefund.ParentPaymentId = eurPay2.Id;
        eurRefund.AmountInStoreCurrency = -60m;
        eurRefund.SettlementCurrencyCode = null;
        eurRefund.DateCreated = feb10;

        // 3. Prior-month capture disputed in February
        var priorInv = CreateUsdInvoice(builder, customerEmail: "dispute@test.com", total: 75m);
        priorInv.DateCreated = jan10;
        var priorPay = builder.CreatePayment(priorInv, amount: 75m, currencyCode: "USD");
        priorPay.PaymentProviderAlias = "stripe";
        priorPay.AmountInStoreCurrency = 75m;
        priorPay.IsDisputed = true;
        priorPay.DisputeStatus = "open";
        priorPay.DateCreated = jan10;
        priorPay.DateDisputedUtc = feb10;

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD");
        var report = await svc.GetPaymentReconciliationReportAsync(new PaymentReconciliationReportParameters
        {
            StartDate = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc)
        });

        // Only 2 rows: ("stripe", "USD") and ("stripe", "EUR") — NO orphaned negative refund row!
        report.Items.Count.ShouldBe(2);

        var usdRow = report.Items.Single(r => r.CurrencyCode == "USD");
        usdRow.CapturedAmount.ShouldBe(100m); // Prior-month disputed payment did NOT inflate Feb captures
        usdRow.OpenDisputeCount.ShouldBe(1);
        usdRow.OpenDisputeAmount.ShouldBe(75m);
        usdRow.GrossSettledAmount.ShouldBe(100m);
        usdRow.SettledAmount.ShouldBe(96.80m);
        usdRow.ProviderFeesAmount.ShouldBe(3.20m);
        usdRow.RealizedFxVariance.ShouldBe(0m); // ZERO bogus FX variance on domestic charge!

        var eurRow = report.Items.Single(r => r.CurrencyCode == "EUR");
        eurRow.SettlementCurrencyCode.ShouldBe("USD");
        eurRow.CapturedAmount.ShouldBe(118m); // 10 + 108
        eurRow.RefundedAmount.ShouldBe(60m);
        eurRow.NetCollectedAmount.ShouldBe(58m); // Netted cleanly in same row!
        eurRow.GrossSettledAmount.ShouldBe(122.50m); // 10 + 112.50
        eurRow.SettledAmount.ShouldBe(119.00m); // 9.50 + 109.50
        eurRow.ProviderFeesAmount.ShouldBe(3.50m); // 0.50 + 3.00
        eurRow.RealizedFxVariance.ShouldBe(4.50m); // 122.50 - 118.00
        // Amount-weighted pricing rate: (10*1.00 + 90*1.20) / 100 = 1.18 (NOT unweighted 1.10!)
        eurRow.AveragePricingRate.ShouldBe(1.18m);
        // Amount-weighted settlement rate: (10*1.00 + 90*1.25) / 100 = 1.225 (NOT unweighted 1.125!)
        eurRow.AverageSettlementRate.ShouldBe(1.225m);

        // Case-insensitive SQLite filter check
        var filtered = await svc.GetPaymentReconciliationReportAsync(new PaymentReconciliationReportParameters
        {
            StartDate = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc),
            PaymentProviderAlias = "STRIPE",
            CurrencyCode = "eur"
        });
        filtered.Items.Count.ShouldBe(1);
        filtered.Items[0].CurrencyCode.ShouldBe("EUR");
        filtered.AvailableProviders.Count.ShouldBe(1);
        filtered.AvailableCurrencies.Count.ShouldBe(2);
    }

    [Fact]
    public async Task InventoryValuation_ExcludesUntrackedByDefault_ClampsBackorderAvailable_AndMakesDeadAndLowStockMutuallyExclusive()
    {
        var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var wh = builder.CreateWarehouse("Main Hub", "US");

        // 1. Untracked SKU with huge stale Stock=500 -> excluded by default and zero valuation even when included
        var untrackedRoot = builder.CreateProductRoot("Digital Service");
        var untracked = builder.CreateProduct("Digital Service", untrackedRoot, price: 100m);
        untracked.Sku = "UNTRK-1";
        untracked.CostOfGoods = 50m;
        builder.CreateProductWarehouse(untracked, wh, stock: 500, trackStock: false);

        // 2. Backordered SKU: Stock = 0, Reserved = 50 => Available = -50
        var backorderRoot = builder.CreateProductRoot("Backorder Widget");
        var backorder = builder.CreateProduct("Backorder Widget", backorderRoot, price: 20m);
        backorder.Sku = "BO-1";
        backorder.CostOfGoods = 5m;
        var boPw = builder.CreateProductWarehouse(backorder, wh, stock: 0, trackStock: true);
        boPw.ReservedStock = 50;

        // 3. Healthy SKU: Stock = 50, Available = 50
        var healthyRoot = builder.CreateProductRoot("Healthy Widget");
        var healthy = builder.CreateProduct("Healthy Widget", healthyRoot, price: 20m);
        healthy.Sku = "HLT-1";
        healthy.CostOfGoods = 10m;
        healthy.DateCreated = now.AddDays(-10);
        builder.CreateProductWarehouse(healthy, wh, stock: 50, trackStock: true, reorderPoint: 5);

        // 4. Stagnant low-qty SKU: Stock = 2, ReorderPoint = 5, 0 sales in 180 days -> MUST be DeadStock (NOT LowStock!)
        var overlapRoot = builder.CreateProductRoot("Old Remainder");
        var overlap = builder.CreateProduct("Old Remainder", overlapRoot, price: 30m);
        overlap.Sku = "DEAD-LOW-1";
        overlap.CostOfGoods = 15m;
        overlap.DateCreated = now.AddDays(-180);
        builder.CreateProductWarehouse(overlap, wh, stock: 2, trackStock: true, reorderPoint: 5);

        await builder.SaveChangesAsync();

        var svc = CreateFinancialReportingService("USD");
        var report = await svc.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = now.AddDays(-30),
            EndDate = now,
            DeadStockDays = 60
        });

        // Untracked excluded -> 3 tracked SKUs only
        report.TotalSkus.ShouldBe(3);
        report.TotalInventoryCostValue.ShouldBe(530m); // 50*10 + 2*15 (NO 500*50 untracked inflation!)
        report.TotalAvailableUnits.ShouldBe(52); // 50 + 2 (NOT cancelled out by -50 backorder!)
        report.TotalBackorderedUnits.ShouldBe(50);

        // Overlap SKU is DeadStock ONLY (mutually exclusive with LowStock)
        var overlapRow = report.Items.Single(r => r.Sku == "DEAD-LOW-1");
        overlapRow.HealthStatus.ShouldBe("DeadStock");
        overlapRow.IsDeadStock.ShouldBeTrue();
        overlapRow.IsLowStock.ShouldBeFalse();
        report.DeadStockCount.ShouldBe(1);
        report.LowStockCount.ShouldBe(0);
        report.OutOfStockCount.ShouldBe(1);
        (report.LowStockCount + report.OutOfStockCount + report.DeadStockCount + report.Items.Count(r => r.HealthStatus == "Healthy")).ShouldBe(report.TotalSkus);

        // IncludeUntracked = true still zeroes untracked asset valuation
        var withUntracked = await svc.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = now.AddDays(-30),
            EndDate = now,
            IncludeUntracked = true
        });
        withUntracked.Items.Single(r => r.Sku == "UNTRK-1").InventoryCostValue.ShouldBe(0m);
        withUntracked.TotalInventoryCostValue.ShouldBe(530m);
    }

    [Fact]
    public async Task CustomerCohorts_SubtractsRefunds_PreservesIdentityAcrossEmailChange_AndHandlesSmallNPercentiles()
    {
        var builder = _fixture.CreateDataBuilder();
        var svc = CreateFinancialReportingService("USD");

        // N = 0
        var emptyReport = await svc.GetCustomerCohortReportAsync(new CustomerCohortReportParameters
        {
            StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 1, 31, 0, 0, 0, DateTimeKind.Utc)
        });
        emptyReport.TotalCustomersWithOrders.ShouldBe(0);
        emptyReport.MedianLtv.ShouldBe(0m);

        // Customer 1 changes email between Jan and Feb (same CustomerId!) -> must remain 1 returning customer
        var customer1 = builder.CreateCustomer("old-email@test.com");
        var inv1a = CreateUsdInvoice(builder, total: 100m, customer: customer1);
        inv1a.BillingAddress.Email = "old-email@test.com";
        inv1a.DateCreated = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

        var inv1b = CreateUsdInvoice(builder, total: 200m, customer: customer1);
        inv1b.BillingAddress.Email = "new-email@test.com";
        inv1b.DateCreated = new DateTime(2026, 2, 12, 12, 0, 0, DateTimeKind.Utc);

        // Customer 2 buys $1000 in Jan and gets 100% refunded -> LTV = 0, excluded from Jan active retention!
        var customer2 = builder.CreateCustomer("refunded@test.com");
        var inv2 = CreateUsdInvoice(builder, total: 1000m, customer: customer2);
        inv2.DateCreated = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var pay2 = builder.CreatePayment(inv2, amount: 1000m, currencyCode: "USD");
        pay2.DateCreated = inv2.DateCreated;
        var ref2 = builder.CreatePayment(inv2, amount: -1000m, currencyCode: "USD");
        ref2.PaymentType = PaymentType.Refund;
        ref2.ParentPaymentId = pay2.Id;
        ref2.DateCreated = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);

        await builder.SaveChangesAsync();

        var report = await svc.GetCustomerCohortReportAsync(new CustomerCohortReportParameters
        {
            StartDate = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 2, 28, 0, 0, 0, DateTimeKind.Utc),
            MaxCohortMonths = 6
        });

        // 2 customers total (NOT 3 split by email!), LTVs = [0, 300]
        report.TotalCustomersWithOrders.ShouldBe(2);
        report.ReturningCustomerCount.ShouldBe(1);
        report.NewCustomerCount.ShouldBe(0);
        report.AverageLtv.ShouldBe(150m);
        report.MedianLtv.ShouldBe(150m);
        report.P75Ltv.ShouldBe(225m);
        report.P90Ltv.ShouldBe(270m);

        // Jan cohort has 2 customers, but only 1 had net positive revenue in M+0 (customer2 was 100% refunded!)
        var janCohort = report.Cohorts.Single(c => c.CohortMonth == "2026-01");
        janCohort.CohortSize.ShouldBe(2);
        janCohort.CohortTotalRevenue.ShouldBe(300m);
        janCohort.Periods.Single(p => p.MonthOffset == 0).ActiveCustomers.ShouldBe(1);
        janCohort.Periods.Single(p => p.MonthOffset == 0).RetentionRatePercent.ShouldBe(50m);
        janCohort.Periods.Single(p => p.MonthOffset == 1).ActiveCustomers.ShouldBe(1);
        janCohort.Periods.Single(p => p.MonthOffset == 1).RetentionRatePercent.ShouldBe(50m);
    }

    [Fact]
    public async Task OpenXmlAndExports_NeutralizesWhitespaceFormulas_PreservesEmojis_UsesInvariantDates_AndValidatesEnumsAndHeaders()
    {
        // 1. OpenXML leading-whitespace formula neutralization, UTF-16 surrogate pair emojis, >26 columns (AA, AB), and Thai calendar invariant dates
        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var headers = Enumerable.Range(1, 28).Select(i => $"Col {i}").ToList();
            var rowCells = new List<OpenXmlCellValue>
            {
                OpenXmlCellValue.Text(" =HYPERLINK(\"http://evil\",\"Click\")"),
                OpenXmlCellValue.Text("  +1+1"),
                OpenXmlCellValue.Text("Summer Tee ☀️ 🎉"),
                OpenXmlCellValue.Date(new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc))
            };
            while (rowCells.Count < 28)
            {
                rowCells.Add(OpenXmlCellValue.Integer(rowCells.Count));
            }

            var sheet = new OpenXmlWorksheetData("Security & Unicode", headers, [rowCells]);
            using var ms = new MemoryStream();
            OpenXmlWorkbookWriter.WriteWorkbook(ms, [sheet]);
            ms.Position = 0;

            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            using var s1 = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            var xml = new StreamReader(s1, Encoding.UTF8).ReadToEnd();
            var doc = XDocument.Parse(xml);
            doc.Root.ShouldNotBeNull();

            xml.ShouldContain("' =HYPERLINK");
            xml.ShouldContain("'  +1+1");
            xml.ShouldContain("Summer Tee ☀️ 🎉");
            xml.ShouldContain("2026-12-16"); // Gregorian ISO year (NOT Buddhist 2569!)
            xml.ShouldContain("r=\"AA1\"");
            xml.ShouldContain("r=\"AB1\"");
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }

        // 2. SalesBreakdownDto PaymentFees + negative-from-zero change (-100%) + CSV currency header
        var day = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();
        var inv = CreateUsdInvoice(builder, customerEmail: "fee@test.com", total: 105m);
        inv.DateCreated = day;
        inv.SubTotal = 100m;
        inv.PaymentFee = 5m;
        inv.PaymentFeeInStoreCurrency = 5m;
        inv.Total = 105m;
        await builder.SaveChangesAsync();

        var reportingSvc = CreateReportingService("USD");
        var financialSvc = CreateFinancialReportingService("USD");
        var breakdown = await reportingSvc.GetSalesBreakdownAsync(day, day);
        breakdown.PaymentFees.ShouldBe(5m);
        breakdown.CurrencyCode.ShouldBe("USD");
        breakdown.TotalSales.ShouldBe(105m);

        var exportSvc = new ReportExportService(reportingSvc, financialSvc);
        using (var csvStream = new MemoryStream())
        {
            await exportSvc.WriteExportAsync(new ReportExportParameters
            {
                ReportType = ReportExportType.SalesBreakdown,
                Format = ReportExportFormat.Csv,
                StartDate = day,
                EndDate = day
            }, csvStream);
            var csv = Encoding.UTF8.GetString(csvStream.ToArray());
            csv.ShouldContain("Amount (USD)");
            csv.ShouldContain("Payment Fees");
        }

        // 3. Empty DimensionalSales export must emit 0.00% share (NOT 100%)
        using (var emptyDimCsv = new MemoryStream())
        {
            await exportSvc.WriteExportAsync(new ReportExportParameters
            {
                ReportType = ReportExportType.SalesByDimension,
                Format = ReportExportFormat.Csv,
                StartDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EndDate = new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc)
            }, emptyDimCsv);
            var dimCsv = Encoding.UTF8.GetString(emptyDimCsv.ToArray());
            dimCsv.ShouldNotContain(",100,");
            dimCsv.ShouldNotContain(",100.00,");
        }

        // 4. Controller validates invalid CompareMode & TimeSeriesGranularity enums -> 400 BadRequest
        var controller = new ReportingApiController(reportingSvc, financialSvc, exportSvc);
        var badCompare = await controller.GetSummary(day, day, compareMode: (CompareMode)999);
        badCompare.Result.ShouldBeOfType<BadRequestObjectResult>();
        var badGranularity = await controller.GetSalesTimeSeriesWithTotals(day, day, granularity: (TimeSeriesGranularity)999);
        badGranularity.Result.ShouldBeOfType<BadRequestObjectResult>();
        var badExportGranularity = controller.ExportReport(ReportExportType.SalesBreakdown, day, day, granularity: (TimeSeriesGranularity)999);
        badExportGranularity.ShouldBeOfType<BadRequestObjectResult>();

        // 5. ReportExportActionResult must NOT write CSV attachment headers when export throws
        var failingExport = new Mock<IReportExportService>();
        failingExport.Setup(s => s.DescribeExport(It.IsAny<ReportExportParameters>()))
            .Returns(new Merchello.Core.Reporting.Models.ReportExportDescriptor("test.csv", "text/csv; charset=utf-8", ReportExportFormat.Csv));
        failingExport.Setup(s => s.WriteExportAsync(It.IsAny<ReportExportParameters>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated query failure"));

        var actionResult = new ReportExportActionResult(failingExport.Object, new ReportExportParameters
        {
            ReportType = ReportExportType.TaxLiability,
            Format = ReportExportFormat.Csv,
            StartDate = day,
            EndDate = day
        });
        var httpContext = new DefaultHttpContext();
        var actionContext = new ActionContext(httpContext, new(), new());
        await Should.ThrowAsync<InvalidOperationException>(() => actionResult.ExecuteResultAsync(actionContext));
        httpContext.Response.Headers.ContainsKey("Content-Disposition").ShouldBeFalse();
        httpContext.Response.ContentType.ShouldBeNull();
    }

    #endregion
}
