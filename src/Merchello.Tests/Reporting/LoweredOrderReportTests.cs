using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// Staff lower a paid order and pay the difference back. The invoice total already leaves out what was taken off, so the
/// refund must not be subtracted from the sales and the tax a second time. A refund on top of that still is.
/// </summary>
[Collection("Integration Tests")]
public class LoweredOrderReportTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private static readonly DateTime January = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // All reports are compared before a test fails, so that it names every report that is wrong
    private readonly List<string> _wrong = [];
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloSettings _settings;
    private readonly string _previousCurrency;

    public LoweredOrderReportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        _previousCurrency = _settings.StoreCurrencyCode;
        _settings.StoreCurrencyCode = "GBP";
    }

    public void Dispose() => _settings.StoreCurrencyCode = _previousCurrency;

    [Fact]
    public async Task OrderThatStaffLoweredAndPaidBack_ReportsWhatTheShopKeeps()
    {
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 120m);
        invoice.SubTotal = invoice.AdjustedSubTotal = 100m;
        invoice.Tax = 20m;
        var order = builder.CreateOrder(invoice, builder.CreateWarehouse(), status: OrderStatus.Pending);
        var line = builder.CreateLineItem(order, name: "Product", quantity: 2, amount: 50m, taxRate: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var payments = _fixture.GetService<IPaymentService>();
        var paid = await payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "manual", TransactionId = "t1", Amount = 120m
        });
        paid.Success.ShouldBeTrue();
        var edit = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoice.Id,
            Request = new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = line.Id, Quantity = 1 }] },
            AuthorId = null,
            AuthorName = "Staff"
        });
        edit.Success.ShouldBeTrue(edit.ErrorMessage);
        var refund = await payments.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = paid.ResultObject!.Id, Amount = 60m, Reason = "One unit less"
        });
        refund.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var saved = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);

        (saved.Total, saved.Tax).ShouldBe((60m, 10m));
        await CheckReportsAsync(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(2), 60m, "all");
        await CheckCustomerAsync(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(2), 60m);
        _wrong.ShouldBeEmpty();
    }

    /// <param name="total">The invoice total after all edits. The order was placed in January, tax is 20%.</param>
    /// <param name="events">What happened, each with its month: pay, reserve, refund, rma (a refund for a return), credit (a
    /// return for store credit), dispute (lost) and failed (a refund that did not arrive).</param>
    /// <param name="january">The sales with tax that the reports must show for January, and so on.</param>
    [Theory]
    [InlineData("lowered, not paid back yet", 60, "pay 120 1", 60, 0, 0)]
    [InlineData("lowered, partly paid back", 60, "pay 120 1, refund 30 2", 60, 0, 0)]
    [InlineData("lowered and paid back", 60, "pay 120 1, refund 60 2", 60, 0, 0)]
    [InlineData("lowered twice, paid back twice", 24, "pay 120 1, refund 60 2, refund 36 3", 24, 0, 0)]
    [InlineData("paid back more than the difference", 60, "pay 120 1, refund 84 2", 60, -24, 0)]
    [InlineData("a refund before the order was lowered", 60, "pay 120 1, refund 24 2, refund 60 3", 60, 0, -24)]
    [InlineData("lowered, then all paid back", 60, "pay 120 1, refund 60 2, refund 60 3", 60, 0, -60)]
    [InlineData("not lowered", 120, "pay 120 1, refund 60 2", 120, -60, 0)]
    [InlineData("two payments", 60, "pay 70 1, pay 50 1, refund 50 2, refund 10 3", 60, 0, 0)]
    [InlineData("paid twice by mistake", 120, "pay 120 1, pay 120 1, refund 120 2", 120, 0, 0)]
    [InlineData("paid back and paid again", 120, "pay 120 1, refund 60 2, pay 60 3", 120, 0, 0)]
    [InlineData("partly paid and paid back", 120, "pay 60 1, refund 60 2", 120, -60, 0)]
    [InlineData("a reserved amount is not paid", 60, "pay 60 1, reserve 60 1, refund 24 2", 60, -24, 0)]
    [InlineData("lowered, paid back as store credit", 60, "pay 120 1, credit 60 2", 60, 0, 0)]
    [InlineData("a return for store credit", 120, "pay 120 1, credit 60 2", 120, -60, 0)]
    [InlineData("lowered, then a return for store credit", 60, "pay 120 1, credit 60 2, refund 60 3", 60, -60, 0)]
    [InlineData("a return, then something else taken off", 60, "pay 120 1, rma 60 2, refund 60 3", 60, -60, 0)]
    [InlineData("the returned unit was also taken off", 60, "pay 120 1, rma 60 2", 60, 0, 0)]
    [InlineData("the refund failed", 60, "pay 120 1, failed 60 2, refund 60 3", 60, 0, 0)]
    [InlineData("lowered, paid back, then disputed", 60, "pay 120 1, refund 60 2, dispute 60 3", 60, 0, -60)]
    [InlineData("disputed, then paid back", 60, "pay 120 1, dispute 60 2, refund 60 3", 60, -60, 0)]
    [InlineData("lowered, not paid back, all disputed", 60, "pay 120 1, dispute 120 2", 60, -60, 0)]
    [InlineData("all taken off and paid back", 0, "pay 120 1, refund 120 2", 0, 0, 0)]
    public async Task PaidOrder_ReportsWhatTheShopKeeps(string name, int total, string events, int january, int february, int march)
    {
        await CreateOrderAsync(total, events);

        int[] months = [january, february, march];
        for (var month = 0; month < months.Length; month++)
        {
            await CheckReportsAsync(January.AddMonths(month), January.AddMonths(month + 1).AddDays(-1), months[month], $"month {month + 1}");
        }

        await CheckReportsAsync(January, January.AddMonths(3), months.Sum(), "all months");
        await CheckCustomerAsync(January, January.AddMonths(3), months.Sum());
        _wrong.ShouldBeEmpty(name);
    }

    [Fact]
    public async Task CancelledOrder_IsInNoReport()
    {
        await CreateOrderAsync(60, "pay 120 1, refund 120 2", invoice => invoice.IsCancelled = true);

        await CheckReportsAsync(January, January.AddMonths(3), 0m, "all months");
        await CheckCustomerAsync(January, January.AddMonths(3), 0m);
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// 120 dollars is 96 pounds. A refund of 90 dollars gives back 60 above the total and 30 of the sale: 24 pounds.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrderInAnotherCurrency_ReportsWhatTheShopKeepsInTheStoreCurrency(bool hasStoreAmounts)
    {
        await CreateOrderAsync(60, "pay 120 1, refund 90 2", invoice =>
        {
            invoice.CurrencyCode = "USD";
            invoice.PricingExchangeRate = 0.8m;
            invoice.SubTotalInStoreCurrency = 40m;
            invoice.DiscountInStoreCurrency = 0m;
            invoice.TaxInStoreCurrency = 8m;
            invoice.TotalInStoreCurrency = 48m;
        }, payment => payment.AmountInStoreCurrency = hasStoreAmounts ? payment.Amount * 0.8m : null);

        await CheckReportsAsync(January, January.AddMonths(1).AddDays(-1), 48m, "January");
        await CheckReportsAsync(January.AddMonths(1), January.AddMonths(2).AddDays(-1), -24m, "February");
        await CheckCustomerAsync(January, January.AddMonths(3), 24m);
        var currencies = await _fixture.GetService<IFinancialReportingService>().GetDimensionalSalesReportAsync(
            new DimensionalSalesReportParameters { StartDate = January, EndDate = January.AddMonths(3), Dimension = SalesDimension.Currency });
        Check("sales in dollars", currencies.Items.Single().NativeTotalSales, 30m);
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// One unit came back, and staff took the other one off the order. The product report must only count the first.
    /// </summary>
    [Theory]
    [InlineData("pay 120 1, rma 60 2, refund 60 3", 50)]
    [InlineData("pay 120 1, credit 60 2, refund 60 3", 50)]
    [InlineData("pay 120 1, rma 60 2", 0)]
    [InlineData("pay 120 1, credit 60 2", 0)]
    [InlineData("pay 108 1, rma 60 2", 10)]
    public async Task ReturnOnALoweredOrder_TakesNoMoreOffTheProductThanOffTheSales(string events, int returned)
    {
        await CreateOrderAsync(60, events);

        var products = await _fixture.GetService<IFinancialReportingService>().GetProductPerformanceReportAsync(
            new ProductPerformanceReportParameters { StartDate = January, EndDate = January.AddMonths(3) });
        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(January, January.AddMonths(3));

        Check("product report", (products.TotalReturnsAmount, products.TotalNetRevenue), (returned, 50m - returned));
        Check("rows by product", products.Items.Single().ReturnsAmount, returned);
        Check("sales breakdown", (sales.Returns, sales.NetSales), (returned, 50m - returned));
        _wrong.ShouldBeEmpty();
    }

    private async Task CreateOrderAsync(int total, string events, Action<Invoice>? change = null, Action<Payment>? changePayment = null)
    {
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: total);
        invoice.SubTotal = invoice.AdjustedSubTotal = total / 1.2m;
        invoice.Tax = total - invoice.SubTotal;
        invoice.CurrencyCode = invoice.StoreCurrencyCode = "GBP";
        invoice.DateCreated = January.AddDays(9);
        change?.Invoke(invoice);
        var order = builder.CreateOrder(invoice, builder.CreateWarehouse(), status: OrderStatus.Completed);
        order.ShippingCost = 0m;
        var line = total == 0 ? null : builder.CreateLineItem(order, name: "Product", quantity: 1, amount: invoice.SubTotal, taxRate: 20m);
        if (line != null && invoice.PricingExchangeRate is { } rate)
        {
            line.AmountInStoreCurrency = line.Amount * rate;
        }

        var number = 0;
        foreach (var entry in events.Split(", ").Select(e => e.Split(' ')))
        {
            var (type, amount) = (entry[0], decimal.Parse(entry[1], CultureInfo.InvariantCulture));
            var date = January.AddMonths(int.Parse(entry[2], CultureInfo.InvariantCulture) - 1).AddDays(14).AddMinutes(number++);
            Payment? payment = null;
            if (type != "credit")
            {
                payment = builder.CreatePayment(invoice, type is "pay" or "reserve" ? amount : -amount, invoice.CurrencyCode);
                payment.DateCreated = date;
                payment.AmountInStoreCurrency = payment.Amount;
                payment.PaymentSuccess = type != "failed";
                payment.CaptureStatus = type == "reserve" ? PaymentCaptureStatus.Authorized : PaymentCaptureStatus.Captured;
                payment.PaymentType = type switch
                {
                    "pay" or "reserve" => PaymentType.Payment,
                    "dispute" => PaymentType.Chargeback,
                    _ => PaymentType.PartialRefund
                };
                changePayment?.Invoke(payment);
            }

            if (type is "credit" or "rma")
            {
                _fixture.DbContext.Returns.Add(CreateReturn(invoice, order, line!, amount, date, payment));
            }
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static Return CreateReturn(Invoice invoice, Order order, LineItem line, decimal amount, DateTime date, Payment? refund) => new()
    {
        InvoiceId = invoice.Id,
        OrderId = order.Id,
        CustomerId = invoice.CustomerId,
        RmaNumber = $"RMA-{date:MMddmm}",
        Status = ReturnStatus.Completed,
        RefundAmount = amount,
        CurrencyCode = invoice.CurrencyCode,
        RefundPaymentId = refund?.Id,
        GiftCardId = refund == null ? Guid.NewGuid() : null,
        DateRequested = date,
        DateCompleted = date,
        LineItems =
        [
            new ReturnLineItem
            {
                OriginalLineItemId = line.Id,
                Name = line.Name ?? string.Empty,
                Sku = line.Sku ?? string.Empty,
                QuantityRequested = 1,
                QuantityReceived = 1,
                UnitPrice = amount,
                RefundAmount = amount,
                ReturnReason = new ReturnReason { Name = "Too small", IsActive = true }
            }
        ]
    };

    private void Check<T>(string what, T actual, T expected)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
        {
            _wrong.Add($"{what}: {actual} instead of {expected}");
        }
    }

    /// <summary>
    /// The sales breakdown, the tax report and the sales by dimension must all show these sales, and a sixth of them as tax.
    /// </summary>
    private async Task CheckReportsAsync(DateTime from, DateTime to, decimal salesWithTax, string period)
    {
        var reports = _fixture.GetService<IFinancialReportingService>();
        var expected = (Net: salesWithTax / 1.2m, Tax: salesWithTax / 6m, Total: salesWithTax);

        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(from, to);
        Check($"sales breakdown, {period}", (sales.NetSales, sales.Taxes, sales.TotalSales), expected);

        var tax = await reports.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = from, EndDate = to });
        Check($"tax report, {period}", (tax.TotalNetSales, tax.TotalTaxCollected, tax.TotalNetSales + tax.TotalTaxCollected), expected);

        var countries = await reports.GetDimensionalSalesReportAsync(
            new DimensionalSalesReportParameters { StartDate = from, EndDate = to, Dimension = SalesDimension.Country });
        Check($"sales by country, {period}", (countries.TotalNetSales, countries.TotalTaxes, countries.TotalSales), expected);
        Check($"rows by country, {period}", countries.Items.Sum(i => i.TotalSales), salesWithTax);
    }

    /// <summary>
    /// What the only customer spent, in the customer report, the customer list, the statistics of a segment and its rules.
    /// </summary>
    private async Task CheckCustomerAsync(DateTime from, DateTime to, decimal spend)
    {
        var cohorts = await _fixture.GetService<IFinancialReportingService>().GetCustomerCohortReportAsync(
            new CustomerCohortReportParameters { StartDate = from, EndDate = to });
        Check("customer report", cohorts.AverageLtv, spend);

        var customer = (await _fixture.GetService<ICustomerService>().GetPagedAsync(new CustomerQueryParameters())).Items.Single();
        Check("customer list", customer.TotalSpend, spend);
        Check("account of the customer", (await _fixture.GetService<ICustomerAccountService>().GetProfileAsync(customer.Id))!.TotalSpent, spend);

        var criteria = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.TotalSpend), Operator = SegmentCriteriaOperator.Equals, Value = spend }]
        };
        Check("segment rule", await _fixture.GetService<ISegmentCriteriaEvaluator>().EvaluateAsync(customer.Id, criteria), true);
        var statistics = await _fixture.GetService<ICustomerSegmentService>().GetStatisticsForCriteriaAsync(criteria);
        Check("segment statistics", (statistics.TotalMembers, statistics.TotalRevenue), (1, spend));
    }
}
