using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Reporting;

[Collection("Integration Tests")]
public class Phase1RefundDateAttributionTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly ReportingService _reportingService;

    public Phase1RefundDateAttributionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var paymentService = _fixture.GetService<IPaymentService>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var settings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" });
        _reportingService = new ReportingService(scopeProvider, paymentService, currencyService, settings);
    }

    [Fact]
    public async Task GetSalesBreakdownAsync_RefundInLaterMonth_AttributedToRefundPeriodNotOriginalInvoicePeriod()
    {
        var jan15 = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var feb10 = new DateTime(2026, 2, 10, 12, 0, 0, DateTimeKind.Utc);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.DateCreated = jan15;

        var originalPayment = dataBuilder.CreatePayment(invoice, amount: 100m, currencyCode: "USD");
        originalPayment.DateCreated = jan15;

        var refundPayment = dataBuilder.CreatePayment(invoice, amount: -100m, currencyCode: "USD");
        refundPayment.PaymentType = PaymentType.Refund;
        refundPayment.ParentPaymentId = originalPayment.Id;
        refundPayment.DateCreated = feb10;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // January closed period must NOT shift retroactively when refunded in February
        var janBreakdown = await _reportingService.GetSalesBreakdownAsync(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 31, 23, 59, 59, DateTimeKind.Utc));

        janBreakdown.GrossSales.ShouldBe(100m);
        janBreakdown.Returns.ShouldBe(0m);
        janBreakdown.NetSales.ShouldBe(100m);
        janBreakdown.TotalSales.ShouldBe(100m);

        // February period (even with ZERO new invoices!) must record the February refund
        var febBreakdown = await _reportingService.GetSalesBreakdownAsync(
            new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 2, 28, 23, 59, 59, DateTimeKind.Utc));

        febBreakdown.GrossSales.ShouldBe(0m);
        febBreakdown.Returns.ShouldBe(100m);
        febBreakdown.NetSales.ShouldBe(-100m);
        febBreakdown.TotalSales.ShouldBe(-100m);
    }

    [Fact]
    public async Task GetSalesBreakdownAsync_RefundInSameMonth_DeductedWithinSamePeriod()
    {
        var mar05 = new DateTime(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);
        var mar20 = new DateTime(2026, 3, 20, 14, 0, 0, DateTimeKind.Utc);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 120m);
        invoice.SubTotal = 120m;
        invoice.Tax = 0m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.DateCreated = mar05;

        var originalPayment = dataBuilder.CreatePayment(invoice, amount: 120m, currencyCode: "USD");
        originalPayment.DateCreated = mar05;

        var partialRefund = dataBuilder.CreatePayment(invoice, amount: -30m, currencyCode: "USD");
        partialRefund.PaymentType = PaymentType.PartialRefund;
        partialRefund.ParentPaymentId = originalPayment.Id;
        partialRefund.DateCreated = mar20;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var marBreakdown = await _reportingService.GetSalesBreakdownAsync(
            new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 3, 31, 23, 59, 59, DateTimeKind.Utc));

        marBreakdown.GrossSales.ShouldBe(120m);
        marBreakdown.Returns.ShouldBe(30m);
        marBreakdown.NetSales.ShouldBe(90m);
        marBreakdown.TotalSales.ShouldBe(90m);
    }

    [Fact]
    public async Task GetSalesBreakdownAsync_LostChargebackInLaterMonth_AttributedToChargebackDate()
    {
        var apr10 = new DateTime(2026, 4, 10, 9, 0, 0, DateTimeKind.Utc);
        var may04 = new DateTime(2026, 5, 4, 16, 0, 0, DateTimeKind.Utc);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 75m);
        invoice.SubTotal = 75m;
        invoice.Tax = 0m;
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.DateCreated = apr10;

        var originalPayment = dataBuilder.CreatePayment(invoice, amount: 75m, currencyCode: "USD");
        originalPayment.DateCreated = apr10;

        var chargeback = dataBuilder.CreatePayment(invoice, amount: -75m, currencyCode: "USD");
        chargeback.PaymentType = PaymentType.Chargeback;
        chargeback.ParentPaymentId = originalPayment.Id;
        chargeback.DateCreated = may04;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var aprBreakdown = await _reportingService.GetSalesBreakdownAsync(
            new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 30, 23, 59, 59, DateTimeKind.Utc));
        aprBreakdown.GrossSales.ShouldBe(75m);
        aprBreakdown.Returns.ShouldBe(0m);
        aprBreakdown.NetSales.ShouldBe(75m);

        var mayBreakdown = await _reportingService.GetSalesBreakdownAsync(
            new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 5, 31, 23, 59, 59, DateTimeKind.Utc));
        mayBreakdown.GrossSales.ShouldBe(0m);
        mayBreakdown.Returns.ShouldBe(75m);
        mayBreakdown.NetSales.ShouldBe(-75m);
    }

    [Fact]
    public async Task GetSalesBreakdownAsync_CrossMonthForeignCurrencyRefund_ConvertsUsingLockedExchangeRate()
    {
        var jun01 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var jul05 = new DateTime(2026, 7, 5, 12, 0, 0, DateTimeKind.Utc);

        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.SubTotal = 100m;
        invoice.SubTotalInStoreCurrency = 125m;
        invoice.TotalInStoreCurrency = 125m;
        invoice.Tax = 0m;
        invoice.TaxInStoreCurrency = 0m;
        invoice.CurrencyCode = "GBP";
        invoice.StoreCurrencyCode = "USD";
        invoice.PricingExchangeRate = 0.8m; // 1 USD = 0.8 GBP -> 100 GBP = 125 USD
        invoice.DateCreated = jun01;

        var originalPayment = dataBuilder.CreatePayment(invoice, amount: 100m);
        originalPayment.CurrencyCode = "GBP";
        originalPayment.AmountInStoreCurrency = 125m;
        originalPayment.DateCreated = jun01;

        var refundPayment = dataBuilder.CreatePayment(invoice, amount: -40m);
        refundPayment.PaymentType = PaymentType.PartialRefund;
        refundPayment.CurrencyCode = "GBP";
        refundPayment.AmountInStoreCurrency = -50m;
        refundPayment.ParentPaymentId = originalPayment.Id;
        refundPayment.DateCreated = jul05;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var julBreakdown = await _reportingService.GetSalesBreakdownAsync(
            new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 7, 31, 23, 59, 59, DateTimeKind.Utc));

        julBreakdown.GrossSales.ShouldBe(0m);
        julBreakdown.Returns.ShouldBe(50m);
        julBreakdown.NetSales.ShouldBe(-50m);
    }
}
