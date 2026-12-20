using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Wave 3 regression tests for MEM-08: scalar projection accuracy in
/// ReportingService.GetSalesBreakdownAsync and GetOrdersForExportAsync across
/// taxes, discounts, shipping, refunds, multi-currency conversions, and chunk boundaries.
/// </summary>
[Collection("Integration Tests")]
public class Wave3ReportingProjectionTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IReportingService _reportingService;

    public Wave3ReportingProjectionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _reportingService = new ReportingService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            fixture.GetService<IPaymentService>(),
            fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));
    }

    [Fact]
    public async Task GetSalesBreakdownAsync_WithMixedTaxDiscountRefundAndMultiCurrency_ComputesExactTotalsAndComparison()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);

        var periodStart = new DateTime(2026, 5, 10, 0, 0, 0, DateTimeKind.Utc);
        var periodEnd = new DateTime(2026, 5, 16, 0, 0, 0, DateTimeKind.Utc);

        // 1. Domestic invoice in current period (store currency = USD)
        var domestic = builder.CreateInvoice(customerEmail: "domestic@test.com", total: 226m);
        domestic.DateCreated = new DateTime(2026, 5, 12, 10, 0, 0, DateTimeKind.Utc);
        domestic.CurrencyCode = "USD";
        domestic.StoreCurrencyCode = "USD";
        domestic.SubTotal = 200m;
        domestic.Discount = 20m;
        domestic.Tax = 36m;
        domestic.Total = 226m;

        var domesticOrder = builder.CreateOrder(invoice: domestic, warehouse: warehouse, shippingOption: shippingOption, status: OrderStatus.Completed);
        domesticOrder.ShippingCost = 10m;
        var domesticProductLine = builder.CreateLineItem(domesticOrder, name: "Widget", quantity: 2, amount: 90m, cost: 40m); // cost 80
        builder.CreateAddonLineItem(domesticOrder, domesticProductLine, name: "Gift Wrap", quantity: 1, amount: 10m, cost: 5m); // cost 5
        builder.CreateLineItem(domesticOrder, name: "Custom Engraving", quantity: 1, amount: 10m, cost: 10m, lineItemType: LineItemType.Custom); // cost 10
        builder.CreateLineItem(domesticOrder, name: "Promo Discount", quantity: 1, amount: -20m, cost: 99m, lineItemType: LineItemType.Discount); // ignored for cost

        var domesticPayment = builder.CreatePayment(domestic, amount: 226m, currencyCode: "USD");
        domesticPayment.PaymentType = PaymentType.Payment;
        domesticPayment.PaymentSuccess = true;

        var domesticRefund = builder.CreatePayment(domestic, amount: -30m, currencyCode: "USD");
        domesticRefund.PaymentType = PaymentType.PartialRefund;
        domesticRefund.PaymentSuccess = true;
        domesticRefund.DateCreated = domestic.DateCreated;

        var failedRefund = builder.CreatePayment(domestic, amount: -50m, currencyCode: "USD");
        failedRefund.PaymentType = PaymentType.Refund;
        failedRefund.PaymentSuccess = false;
        failedRefund.DateCreated = domestic.DateCreated;

        // 2. Multi-currency invoice (EUR in USD store, rate 1.25 -> 1 EUR = 1.25 USD)
        var eurInvoice = builder.CreateInvoice(customerEmail: "euro@test.com", total: 120m);
        eurInvoice.DateCreated = new DateTime(2026, 5, 14, 14, 0, 0, DateTimeKind.Utc);
        eurInvoice.CurrencyCode = "EUR";
        eurInvoice.StoreCurrencyCode = "USD";
        eurInvoice.PricingExchangeRate = 1.25m;
        eurInvoice.SubTotal = 100m;
        eurInvoice.SubTotalInStoreCurrency = 125m;
        eurInvoice.Discount = 10m;
        eurInvoice.DiscountInStoreCurrency = 12.50m;
        eurInvoice.Tax = 20m;
        eurInvoice.TaxInStoreCurrency = 25m;
        eurInvoice.Total = 120m;
        eurInvoice.TotalInStoreCurrency = 150m;

        var eurOrder = builder.CreateOrder(invoice: eurInvoice, warehouse: warehouse, shippingOption: shippingOption, status: OrderStatus.Processing);
        eurOrder.ShippingCost = 10m;
        eurOrder.ShippingCostInStoreCurrency = null; // exercises fallback: 10 * 1.25 = 12.50
        var eurLine = builder.CreateLineItem(eurOrder, name: "Euro Item", quantity: 1, amount: 100m, cost: 40m);
        eurLine.CostInStoreCurrency = null; // exercises fallback: 40 * 1.25 = 50.00

        var eurRefund = builder.CreatePayment(eurInvoice, amount: -20m, currencyCode: "EUR");
        eurRefund.AmountInStoreCurrency = -25m;
        eurRefund.PaymentType = PaymentType.PartialRefund;
        eurRefund.PaymentSuccess = true;
        eurRefund.DateCreated = eurInvoice.DateCreated;

        // 3. Cancelled & deleted invoices in current period (must be ignored)
        var cancelled = builder.CreateInvoice(customerEmail: "cancelled@test.com", total: 500m);
        cancelled.DateCreated = new DateTime(2026, 5, 13, 9, 0, 0, DateTimeKind.Utc);
        cancelled.SubTotal = 500m;
        cancelled.IsCancelled = true;
        var cancelledOrder = builder.CreateOrder(invoice: cancelled, warehouse: warehouse, shippingOption: shippingOption);
        cancelledOrder.ShippingCost = 25m;
        builder.CreateLineItem(cancelledOrder, name: "Ignored", quantity: 1, amount: 500m, cost: 250m);

        var deleted = builder.CreateInvoice(customerEmail: "deleted@test.com", total: 400m);
        deleted.DateCreated = new DateTime(2026, 5, 13, 10, 0, 0, DateTimeKind.Utc);
        deleted.SubTotal = 400m;
        deleted.IsDeleted = true;

        // 4. Previous comparison period invoice (May 3 - May 9)
        var previous = builder.CreateInvoice(customerEmail: "prev@test.com", total: 125m);
        previous.DateCreated = new DateTime(2026, 5, 5, 12, 0, 0, DateTimeKind.Utc);
        previous.CurrencyCode = "USD";
        previous.StoreCurrencyCode = "USD";
        previous.SubTotal = 100m;
        previous.Discount = 0m;
        previous.Tax = 20m;
        previous.Total = 125m;
        var previousOrder = builder.CreateOrder(invoice: previous, warehouse: warehouse, shippingOption: shippingOption, status: OrderStatus.Completed);
        previousOrder.ShippingCost = 5m;
        builder.CreateLineItem(previousOrder, name: "Previous Widget", quantity: 1, amount: 100m, cost: 50m);

        await builder.SaveChangesAsync();

        // Act
        var breakdown = await _reportingService.GetSalesBreakdownAsync(new AnalyticsQueryParameters
        {
            StartDate = periodStart,
            EndDate = periodEnd,
            CompareMode = CompareMode.Previous
        });

        // Assert current period exact math (with P1-7 ex-VAT refund/tax split)
        // GrossSales: 200 + 125 = 325
        // Discounts: 20 + 12.50 = 32.50
        // Domestic refund $30 on $226 total ($36 tax): refundedTax = round(30 * 36 / 226, 2) = 4.78, exTaxReturn = 25.22
        // EUR refund $25 store on $150 store ($25 tax, ratio 20/120): refundedTax = round(25 * 20 / 120, 2) = 4.17, exTaxReturn = 20.83
        // Returns (ex-tax): 25.22 + 20.83 = 46.05
        // NetSales: 325 - 32.50 - 46.05 = 246.45
        // Shipping: 10 + 12.50 = 22.50
        // Taxes (net of refunded tax): (36 + 25) - (4.78 + 4.17) = 52.05
        // TotalSales: 246.45 + 22.50 + 52.05 = 321.00
        // TotalCost: (40*2 + 5 + 10) + 50 = 145
        // GrossProfit: 246.45 - 145 = 101.45
        // GrossProfitMargin: round(101.45 / 246.45 * 100, 2) = 41.16
        breakdown.GrossSales.ShouldBe(325m);
        breakdown.Discounts.ShouldBe(32.50m);
        breakdown.Returns.ShouldBe(46.05m);
        breakdown.NetSales.ShouldBe(246.45m);
        breakdown.ShippingCharges.ShouldBe(22.50m);
        breakdown.Taxes.ShouldBe(52.05m);
        breakdown.TotalSales.ShouldBe(321m);
        breakdown.TotalCost.ShouldBe(145m);
        breakdown.GrossProfit.ShouldBe(101.45m);
        breakdown.GrossProfitMargin.ShouldBe(41.16m);

        // Assert comparison changes vs previous period (Gross=100, Net=100, Cost=50, Profit=50, Margin=50%)
        breakdown.GrossSalesChange.ShouldBe(225.0m);
        breakdown.NetSalesChange.ShouldBe(146.4m);
        breakdown.TotalCostChange.ShouldBe(190.0m);
        breakdown.GrossProfitChange.ShouldBe(102.9m);
        breakdown.GrossProfitMarginChange.ShouldBe(-8.84m);
    }

    [Fact]
    public async Task GetOrdersForExportAsync_ProjectsScalarColumnsPaymentStatusesAndMultiCurrencyShippingAccurately()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Export Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Express", warehouse, fixedCost: 15m);

        // 1. Paid domestic invoice with 2 orders
        var inv1 = builder.CreateInvoice(customerEmail: "alice@test.com", total: 135m);
        inv1.InvoiceNumber = "INV-EXP-001";
        inv1.DateCreated = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        inv1.BillingAddress.Name = "Alice Johnson";
        inv1.CurrencyCode = "USD";
        inv1.StoreCurrencyCode = "USD";
        inv1.SubTotal = 100m;
        inv1.Tax = 20m;
        inv1.Total = 135m;

        var inv1Order1 = builder.CreateOrder(invoice: inv1, warehouse: warehouse, shippingOption: shippingOption);
        inv1Order1.ShippingCost = 10m;
        var inv1Order2 = builder.CreateOrder(invoice: inv1, warehouse: warehouse, shippingOption: shippingOption);
        inv1Order2.ShippingCost = 5m;

        var inv1Payment = builder.CreatePayment(inv1, amount: 135m, currencyCode: "USD");
        inv1Payment.PaymentSuccess = true;

        // 2. Partially refunded multi-currency invoice
        var inv2 = builder.CreateInvoice(customerEmail: "bruno@test.com", total: 110m);
        inv2.InvoiceNumber = "INV-EXP-002";
        inv2.DateCreated = new DateTime(2026, 6, 2, 11, 0, 0, DateTimeKind.Utc);
        inv2.BillingAddress.Name = "Bruno Silva";
        inv2.CurrencyCode = "EUR";
        inv2.StoreCurrencyCode = "USD";
        inv2.PricingExchangeRate = 1.20m;
        inv2.SubTotal = 100m;
        inv2.SubTotalInStoreCurrency = 120m;
        inv2.Tax = 0m;
        inv2.TaxInStoreCurrency = 0m;
        inv2.Total = 110m;
        inv2.TotalInStoreCurrency = 132m;

        var inv2Order = builder.CreateOrder(invoice: inv2, warehouse: warehouse, shippingOption: shippingOption);
        inv2Order.ShippingCost = 10m;
        inv2Order.ShippingCostInStoreCurrency = null; // fallback: 10 * 1.20 = 12.00

        var inv2Payment = builder.CreatePayment(inv2, amount: 110m, currencyCode: "EUR");
        inv2Payment.PaymentSuccess = true;
        var inv2Refund = builder.CreatePayment(inv2, amount: -25m, currencyCode: "EUR");
        inv2Refund.PaymentType = PaymentType.PartialRefund;
        inv2Refund.PaymentSuccess = true;

        // 3. Unpaid invoice (only failed payment exists)
        var inv3 = builder.CreateInvoice(customerEmail: "carol@test.com", total: 50m);
        inv3.InvoiceNumber = "INV-EXP-003";
        inv3.DateCreated = new DateTime(2026, 6, 3, 15, 0, 0, DateTimeKind.Utc);
        inv3.BillingAddress.Name = "Carol White";
        inv3.CurrencyCode = "USD";
        inv3.StoreCurrencyCode = "USD";
        inv3.SubTotal = 50m;
        inv3.Tax = 0m;
        inv3.Total = 50m;
        var failedPayment = builder.CreatePayment(inv3, amount: 50m, currencyCode: "USD");
        failedPayment.PaymentSuccess = false;

        // 4. Cancelled invoice (excluded)
        var cancelled = builder.CreateInvoice(customerEmail: "skip@test.com", total: 99m);
        cancelled.InvoiceNumber = "INV-EXP-CANCELLED";
        cancelled.DateCreated = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        cancelled.IsCancelled = true;

        await builder.SaveChangesAsync();

        // Act
        var exported = await _reportingService.GetOrdersForExportAsync(
            new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 6, 4, 0, 0, 0, DateTimeKind.Utc));

        // Assert
        exported.Count.ShouldBe(3);
        exported.Select(x => x.InvoiceNumber).ShouldBe(["INV-EXP-001", "INV-EXP-002", "INV-EXP-003"]);

        exported[0].BillingName.ShouldBe("Alice Johnson");
        exported[0].Shipping.ShouldBe(15m);
        exported[0].ShippingInStoreCurrency.ShouldBeNull();
        exported[0].PaymentStatus.ShouldBe("Paid");

        exported[1].BillingName.ShouldBe("Bruno Silva");
        exported[1].Shipping.ShouldBe(10m);
        exported[1].ShippingInStoreCurrency.ShouldBe(12m);
        exported[1].TotalInStoreCurrency.ShouldBe(132m);
        exported[1].PaymentStatus.ShouldBe("Partially Refunded");

        exported[2].BillingName.ShouldBe("Carol White");
        exported[2].Shipping.ShouldBe(0m);
        exported[2].PaymentStatus.ShouldBe("Unpaid");
    }

    [Fact]
    public async Task GetOrdersForExportAsync_WithMoreThan500Invoices_LoadsChunkedPaymentsForEveryRow()
    {
        const int invoiceCount = 515;
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email: "bulk-export@test.com", firstName: "Bulk", lastName: "Buyer");
        var baseDate = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < invoiceCount; i++)
        {
            var inv = builder.CreateInvoice(total: 10m, customer: customer);
            inv.InvoiceNumber = $"INV-BULK-{i:D4}";
            inv.DateCreated = baseDate.AddMinutes(i);
            inv.CurrencyCode = "USD";
            inv.StoreCurrencyCode = "USD";
            inv.SubTotal = 10m;
            inv.Tax = 0m;
            inv.Total = 10m;

            if (i % 2 == 0)
            {
                var p = builder.CreatePayment(inv, amount: 10m, currencyCode: "USD");
                p.PaymentSuccess = true;
            }
        }

        await builder.SaveChangesAsync();

        // Act
        var exported = await _reportingService.GetOrdersForExportAsync(
            baseDate.Date,
            baseDate.Date.AddDays(2));

        // Assert
        exported.Count.ShouldBe(invoiceCount);
        exported.Count(x => x.PaymentStatus == "Paid").ShouldBe(258);   // indices 0,2,...,514
        exported.Count(x => x.PaymentStatus == "Unpaid").ShouldBe(257); // indices 1,3,...,513
    }
}
