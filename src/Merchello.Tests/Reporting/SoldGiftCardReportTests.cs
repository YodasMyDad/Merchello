using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reporting;

/// <summary>
/// A shop that sells a gift card has sold nothing yet: the order that is paid with the card is the sale. The reports show
/// the card on its own, also when it is refunded.
/// </summary>
[Collection("Integration Tests")]
public class SoldGiftCardReportTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private static readonly DateTime January = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime February = January.AddMonths(1);

    // All reports are compared before a test fails, so that it names every report that is wrong
    private readonly List<string> _wrong = [];
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloSettings _settings;
    private readonly string _previousCurrency;

    public SoldGiftCardReportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        _previousCurrency = _settings.StoreCurrencyCode;
        _settings.StoreCurrencyCode = "GBP";
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    public void Dispose() => _settings.StoreCurrencyCode = _previousCurrency;

    /// <summary>
    /// A card of 50 is bought in January, alone or with a scarf of 50 + 10 tax. In February a coat of 50 + 10 tax is paid
    /// with the card and 10 in cash.
    /// </summary>
    [Theory]
    [InlineData(0, 50, 10, 60)]
    [InlineData(50, 100, 20, 120)]
    public async Task CardThatIsBoughtAndSpent_IsOneSale(int scarf, int netSales, int tax, int collected)
    {
        await CreateOrderAsync(January, goods: scarf, cards: [50m], $"manual {(scarf * 1.2m) + 50m} 1");
        await CreateOrderAsync(February, goods: 50m, cards: [], "gift-card 50 2, manual 10 2");
        var end = February.AddDays(27);

        await CheckReportsAsync(January, end, new Expected(netSales, tax, GiftCards: 50m), "both months");
        await CheckReportsAsync(January, January.AddDays(30), new Expected(scarf, scarf / 5m, GiftCards: 50m), "January");
        await CheckReportsAsync(February, end, new Expected(50m, 10m, GiftCards: 0m), "February");

        var reports = _fixture.GetService<IReportingService>();
        Check("gross sales of the summary", (await reports.GetAnalyticsSummaryAsync(January, end)).GrossSales, netSales);
        Check("orders of the summary", (await reports.GetAnalyticsSummaryAsync(January, end)).TotalOrders, 2);
        Check("sales over time", (await reports.GetSalesTimeSeriesWithTotalsAsync(January, end)).PeriodTotal, netSales + tax);
        Check("average order over time", (await reports.GetAverageOrderValueTimeSeriesWithTotalsAsync(January, end)).PeriodTotal, 60m);

        var countries = await _fixture.GetService<IFinancialReportingService>().GetDimensionalSalesReportAsync(
            new DimensionalSalesReportParameters { StartDate = January, EndDate = end, Dimension = SalesDimension.Country });
        Check("orders and average order by country", countries.Items.Select(i => (i.OrderCount, i.AverageOrderValue)).Single(), (2, 60m));

        var payments = await _fixture.GetService<IFinancialReportingService>().GetPaymentReconciliationReportAsync(
            new PaymentReconciliationReportParameters { StartDate = January, EndDate = end });
        Check("payments", (payments.TotalNetCollected, payments.TotalGiftCardsRedeemed), (collected, 50m));
        Check(
            "payments by provider",
            string.Join(", ", payments.Items.OrderBy(i => i.PaymentProviderAlias).Select(i => $"{i.PaymentProviderAlias} {i.NetCollectedAmount:0} {i.GiftCardsRedeemedAmount:0}")),
            $"gift-card 0 50, manual {collected} 0");
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// A scarf of 50 + 10 tax is bought together with gift cards, and money goes back in February.
    /// </summary>
    /// <param name="cards">The prices of the cards.</param>
    /// <param name="refunds">What went back: refund, rma (a refund for a return), credit (a return for store credit) and
    /// dispute (lost).</param>
    /// <param name="goods">How much of the scarf, with tax, went back.</param>
    /// <param name="refundedCards">How much of the cards went back.</param>
    [Theory]
    [InlineData("the card", "50", "refund 50", 0, 50)]
    [InlineData("the scarf", "50", "refund 60", 60, 0)]
    [InlineData("everything at once", "50", "refund 110", 60, 50)]
    [InlineData("the card, then the scarf", "50", "refund 50, refund 60", 60, 50)]
    [InlineData("the scarf, then the card", "50", "refund 60, refund 50", 60, 50)]
    [InlineData("a part of the scarf", "50", "refund 30", 30, 0)]
    [InlineData("the scarf and a part of the card", "50", "refund 80", 60, 20)]
    [InlineData("a part of the scarf, then the rest", "50", "refund 30, refund 80", 60, 50)]
    [InlineData("the scarf came back", "50", "rma 60", 60, 0)]
    [InlineData("the scarf came back for store credit", "50", "credit 60", 60, 0)]
    [InlineData("the scarf came back, then the card", "50", "rma 60, refund 50", 60, 50)]
    [InlineData("a return of the price of the card", "50", "rma 50", 50, 0)]
    [InlineData("the bank took back everything", "50", "dispute 110", 60, 50)]
    [InlineData("one of two equal cards", "25x2", "refund 25", 0, 25)]
    [InlineData("two of three equal cards", "25x3", "refund 50", 0, 50)]
    [InlineData("the smaller of two cards", "25, 40", "refund 25", 0, 25)]
    [InlineData("both cards", "25, 40", "refund 65", 0, 65)]
    [InlineData("as much as the scarf or the card", "60", "refund 60", 60, 0)]
    public async Task RefundOfAnOrderWithCards_TakesTheRightPartOffTheSales(string name, string cards, string refunds, int goods, int refundedCards)
    {
        var prices = cards.Split(", ").SelectMany(c => c.Split('x') is [var price, var count]
            ? Enumerable.Repeat(decimal.Parse(price, CultureInfo.InvariantCulture), int.Parse(count, CultureInfo.InvariantCulture))
            : [decimal.Parse(c, CultureInfo.InvariantCulture)]).ToArray();
        await CreateOrderAsync(January, goods: 50m, prices, $"manual {60m + prices.Sum()} 1, " + string.Join(", ", refunds.Split(", ").Select(r => $"{r} 2")));

        await CheckReportsAsync(January, January.AddDays(30), new Expected(50m, 10m, prices.Sum()), "January");
        await CheckReportsAsync(February, February.AddDays(27), new Expected(Round(-goods / 1.2m), Round(-goods / 6m), -refundedCards), "February");
        await CheckReportsAsync(January, February.AddDays(27), new Expected(Round((60m - goods) / 1.2m), Round((60m - goods) / 6m), prices.Sum() - refundedCards), "both months");
        _wrong.ShouldBeEmpty(name);
    }

    [Fact]
    public async Task OrderWithOnlyACard_IsNoSaleAlsoWhenItIsRefunded()
    {
        await CreateOrderAsync(January, goods: 0m, cards: [50m], "manual 50 1, refund 50 2");

        await CheckReportsAsync(January, January.AddDays(30), new Expected(0m, 0m, GiftCards: 50m), "January");
        await CheckReportsAsync(February, February.AddDays(27), new Expected(0m, 0m, GiftCards: -50m), "February");
        var tax = await _fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(
            new TaxLiabilityReportParameters { StartDate = January, EndDate = February.AddDays(27) });
        Check("rows of the tax report", tax.Items.Count, 0);
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// Staff take the scarf off the paid order and pay it back. The total of the invoice already leaves it out.
    /// </summary>
    [Fact]
    public async Task OrderThatStaffLoweredToTheCard_IsNoSaleAndTheCardIsNotRefunded()
    {
        await CreateOrderAsync(January, goods: 0m, cards: [50m], "manual 110 1, refund 60 2");

        await CheckReportsAsync(January, February.AddDays(27), new Expected(0m, 0m, GiftCards: 50m), "both months");
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// 62.50 dollars is 50 pounds, for the card and for the scarf.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrderInAnotherCurrency_LeavesTheCardOutInTheStoreCurrency(bool hasStoreAmounts)
    {
        await CreateOrderAsync(January, goods: 62.5m, cards: [62.5m], "manual 137.5 1, refund 62.5 2", invoice =>
        {
            invoice.CurrencyCode = "USD";
            invoice.PricingExchangeRate = 0.8m;
            invoice.SubTotalInStoreCurrency = hasStoreAmounts ? 100m : null;
            invoice.TaxInStoreCurrency = hasStoreAmounts ? 10m : null;
            invoice.TotalInStoreCurrency = hasStoreAmounts ? 110m : null;
        });

        await CheckReportsAsync(January, January.AddDays(30), new Expected(50m, 10m, GiftCards: 50m), "January");
        await CheckReportsAsync(February, February.AddDays(27), new Expected(0m, 0m, GiftCards: -50m), "February");
        _wrong.ShouldBeEmpty();
    }

    [Fact]
    public async Task PricesWithTax_TheTaxOfTheGoodsIsNotSpreadOverTheCard()
    {
        await CreateOrderAsync(January, goods: 50m, cards: [50m], "manual 110 1", invoice =>
        {
            invoice.PricesIncludeTax = true;
            invoice.SubTotal = invoice.AdjustedSubTotal = 110m;
        }, goodsPrice: 60m);

        await CheckReportsAsync(January, January.AddDays(30), new Expected(50m, 10m, GiftCards: 50m), "January");
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// The buyer pays no tax: 50 for the scarf that costs 60 with tax, and the card at its price.
    /// </summary>
    [Fact]
    public async Task PricesWithTaxForAnExemptBuyer_OnlyTheTaxOfTheGoodsIsTakenOff()
    {
        await CreateOrderAsync(January, goods: 50m, cards: [50m], "manual 100 1", invoice =>
        {
            invoice.PricesIncludeTax = true;
            invoice.SubTotal = 110m;
            invoice.AdjustedSubTotal = 100m;
            invoice.Tax = 0m;
            invoice.Total = 100m;
            invoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
        }, goodsPrice: 60m);

        await CheckReportsAsync(January, January.AddDays(30), new Expected(50m, 0m, GiftCards: 50m), "January");
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// 10 percent off a scarf of 50 and a card of 50. The scarf is sold for 45 + 9 tax and the card for 45.
    /// </summary>
    [Theory]
    [InlineData("nothing", "", 0, 0)]
    [InlineData("everything at once", "refund 99", 54, 45)]
    [InlineData("the scarf", "refund 54", 54, 0)]
    [InlineData("half of the scarf", "refund 27", 27, 0)]
    [InlineData("the card", "refund 45", 0, 45)]
    [InlineData("the card, then the scarf", "refund 45, refund 54", 54, 45)]
    [InlineData("the scarf came back, then the card", "rma 54, refund 45", 54, 45)]
    public async Task DiscountOnTheWholeOrder_CardAndGoodsTakeTheirShare(string name, string refunds, int goods, int refundedCards)
    {
        await CreateOrderAsync(January, goods: 50m, cards: [50m], WithRefunds("manual 99 1", refunds), invoice =>
        {
            invoice.Discount = 10m;
            invoice.AdjustedSubTotal = 90m;
            invoice.Tax = 9m;
            invoice.Total = 99m;
        });

        await CheckReportsAsync(January, January.AddDays(30), new Expected(45m, 9m, GiftCards: 45m), "January");
        await CheckReportsAsync(January, February.AddDays(27), new Expected((54m - goods) / 1.2m, (54m - goods) / 6m, 45m - refundedCards), "both months");
        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(January, January.AddDays(30));
        Check("gross sales and discounts", (sales.GrossSales, sales.Discounts), (50m, 5m));
        _wrong.ShouldBeEmpty(name);
    }

    /// <summary>
    /// A discount of 5 on the card only, or on the scarf only.
    /// </summary>
    [Theory]
    [InlineData(true, 50, 10, 45)]
    [InlineData(false, 45, 9, 50)]
    public async Task DiscountOfOneLine_CountsOnlyForThatLine(bool isForCard, int netSales, int tax, int giftCards)
    {
        await CreateOrderAsync(
            January,
            goods: 50m,
            cards: [50m],
            $"manual {netSales + tax + giftCards} 1, refund {giftCards} 2",
            invoice =>
            {
                invoice.Discount = 5m;
                invoice.AdjustedSubTotal = 95m;
                invoice.Tax = tax;
                invoice.Total = netSales + tax + giftCards;
            },
            discountOf: isForCard ? "Gift card" : "Scarf");

        await CheckReportsAsync(January, January.AddDays(30), new Expected(netSales, tax, giftCards), "January");
        await CheckReportsAsync(January, February.AddDays(27), new Expected(netSales, tax, GiftCards: 0m), "both months");
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// An order of a store whose prices include tax has a scarf at its price without tax: 100 + 20 tax, with a discount of 50
    /// + 10 tax on the scarf only.
    /// </summary>
    [Fact]
    public async Task DiscountOfALineWithoutTaxInAnOrderWithTax_CountsOnlyForThatLine()
    {
        await CreateOrderAsync(
            January,
            goods: 100m,
            cards: [50m],
            "manual 110 1",
            invoice =>
            {
                invoice.PricesIncludeTax = true;
                invoice.SubTotal = 170m;
                invoice.Discount = 60m;
                invoice.AdjustedSubTotal = invoice.Total = 110m;
                invoice.Tax = 10m;
            },
            discountOf: "Scarf",
            lineDiscount: 50m,
            goodsIncludeTax: false);

        await CheckReportsAsync(January, January.AddDays(30), new Expected(50m, 10m, GiftCards: 50m), "January");
        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(January, January.AddDays(30));
        Check("gross sales and discounts", (sales.GrossSales, sales.Discounts), (100m, 50m));
        _wrong.ShouldBeEmpty();
    }

    /// <summary>
    /// Two cards of 33.33 with 10 percent off cost 59.99. One of them costs 30.
    /// </summary>
    [Theory]
    [InlineData("", "59.99")]
    [InlineData("refund 30", "29.99")]
    [InlineData("refund 59.99", "0")]
    public async Task OrderWithOnlyDiscountedCards_IsNoSale(string refunds, string giftCards)
    {
        await CreateOrderAsync(January, goods: 0m, cards: [33.33m, 33.33m], WithRefunds("manual 59.99 1", refunds), invoice =>
        {
            invoice.Discount = 6.67m;
            invoice.AdjustedSubTotal = invoice.Total = 59.99m;
        });

        await CheckReportsAsync(January, February.AddDays(27), new Expected(0m, 0m, decimal.Parse(giftCards, CultureInfo.InvariantCulture)), "both months");
        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(January, February.AddDays(27));
        Check("gross sales and discounts", (sales.GrossSales, sales.Discounts), (0m, 0m));
        _wrong.ShouldBeEmpty();
    }

    private static string WithRefunds(string payment, string refunds) =>
        string.Join(", ", refunds.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(r => $"{r} 2").Prepend(payment));

    [Fact]
    public async Task GiftCardsSold_AreComparedWithThePeriodBefore()
    {
        await CreateOrderAsync(January.AddDays(-40), goods: 0m, cards: [50m], "manual 50 1");
        await CreateOrderAsync(January, goods: 0m, cards: [50m, 25m], "manual 75 1");

        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(new AnalyticsQueryParameters
        {
            StartDate = January,
            EndDate = January.AddDays(30),
            CompareMode = CompareMode.Custom,
            ComparisonStartDate = January.AddDays(-60),
            ComparisonEndDate = January.AddDays(-1)
        });

        (sales.GiftCardsSold, sales.GiftCardsSoldChange).ShouldBe((75m, 50m));
    }

    private static decimal Round(decimal amount) => Math.Round(amount, 2);

    private sealed record Expected(decimal NetSales, decimal Tax, decimal GiftCards)
    {
        public decimal Total => NetSales + Tax;
    }

    /// <param name="date">When the order was placed.</param>
    /// <param name="goods">The price of the product without tax. Tax is 20%.</param>
    /// <param name="cards">The price of each gift card. Cards of one price are one line.</param>
    /// <param name="events">The payments and refunds, each with its amount and month. A payment starts with its provider.</param>
    private async Task CreateOrderAsync(
        DateTime date,
        decimal goods,
        decimal[] cards,
        string events,
        Action<Invoice>? change = null,
        decimal? goodsPrice = null,
        string? discountOf = null,
        decimal? lineDiscount = null,
        bool? goodsIncludeTax = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: (goods * 1.2m) + cards.Sum());
        invoice.SubTotal = invoice.AdjustedSubTotal = goods + cards.Sum();
        invoice.Tax = goods * 0.2m;
        invoice.CurrencyCode = invoice.StoreCurrencyCode = "GBP";
        invoice.DateCreated = date.AddDays(9);
        change?.Invoke(invoice);
        var order = builder.CreateOrder(invoice, builder.CreateWarehouse(), status: OrderStatus.Completed);
        order.ShippingCost = 0m;
        var product = goods == 0m ? null : builder.CreateLineItem(order, name: "Scarf", quantity: 1, amount: goodsPrice ?? goods, taxRate: 20m);
        if (goodsIncludeTax is { } includesTax)
        {
            product.ShouldNotBeNull().SetPricesIncludeTax(includesTax);
        }

        foreach (var card in cards.GroupBy(price => price))
        {
            var line = builder.CreateLineItem(order, name: "Gift card", quantity: card.Count(), amount: card.Key, taxRate: 0m);
            line.LineItemType = LineItemType.GiftCard;
            line.IsTaxable = false;
        }

        if (discountOf != null)
        {
            var target = order.LineItems.ShouldNotBeNull().First(li => li.Name == discountOf);
            var discount = builder.CreateLineItem(order, name: "Discount", quantity: 1, amount: -(lineDiscount ?? invoice.Discount), taxRate: 0m);
            discount.LineItemType = LineItemType.Discount;
            discount.DependantLineItemSku = target.Sku.ShouldNotBeNull();
        }

        var number = 0;
        foreach (var entry in events.Split(", ").Select(e => e.Split(' ')))
        {
            var (type, amount) = (entry[0], decimal.Parse(entry[1], CultureInfo.InvariantCulture));
            var paidOn = January.AddMonths(int.Parse(entry[2], CultureInfo.InvariantCulture) - 1).AddDays(14).AddMinutes(number++);
            var isRefund = type is "refund" or "rma" or "dispute";
            Payment? payment = null;
            if (type != "credit")
            {
                payment = builder.CreatePayment(invoice, isRefund ? -amount : amount, invoice.CurrencyCode);
                payment.DateCreated = paidOn;
                payment.AmountInStoreCurrency = invoice.PricingExchangeRate is { } rate ? payment.Amount * rate : payment.Amount;
                payment.PaymentSuccess = true;
                payment.CaptureStatus = PaymentCaptureStatus.Captured;
                payment.PaymentProviderAlias = isRefund ? "manual" : type;
                payment.PaymentType = type switch
                {
                    "dispute" => PaymentType.Chargeback,
                    "refund" or "rma" => PaymentType.PartialRefund,
                    _ => PaymentType.Payment
                };
            }

            if (type is "credit" or "rma")
            {
                _fixture.DbContext.Returns.Add(CreateReturn(invoice, order, product.ShouldNotBeNull(), amount, paidOn, payment));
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
                Name = "Scarf",
                Sku = line.Sku ?? string.Empty,
                QuantityRequested = 1,
                QuantityReceived = 1,
                UnitPrice = amount,
                RefundAmount = amount,
                ReturnReason = new ReturnReason { Name = "Too small", IsActive = true }
            }
        ]
    };

    /// <summary>
    /// The sales breakdown, the tax report and the sales by dimension must all show these sales.
    /// </summary>
    private async Task CheckReportsAsync(DateTime from, DateTime to, Expected expected, string period)
    {
        var sales = await _fixture.GetService<IReportingService>().GetSalesBreakdownAsync(from, to);
        Check($"breakdown, {period}", (sales.NetSales, sales.Taxes, sales.TotalSales), (expected.NetSales, expected.Tax, expected.Total));
        Check($"profit, {period}", sales.GrossProfit, expected.NetSales);
        Check($"gift cards sold, {period}", sales.GiftCardsSold, expected.GiftCards);

        var reports = _fixture.GetService<IFinancialReportingService>();
        var tax = await reports.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters { StartDate = from, EndDate = to });
        Check($"tax report, {period}", (tax.TotalNetSales, tax.TotalTaxCollected), (expected.NetSales, expected.Tax));
        Check($"rows of the tax report, {period}", tax.Items.Count(i => i.TaxStatus == "ZeroRated"), 0);

        foreach (var dimension in new[] { SalesDimension.Country, SalesDimension.Channel, SalesDimension.PaymentProvider })
        {
            var report = await reports.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters { StartDate = from, EndDate = to, Dimension = dimension });
            Check($"sales by {dimension}, {period}", (report.TotalNetSales, report.TotalTaxes, report.TotalSales), (expected.NetSales, expected.Tax, expected.Total));
            Check($"rows by {dimension}, {period}", report.Items.Sum(i => i.TotalSales), expected.Total);
        }

        if (to <= January.AddDays(30))
        {
            // This report has no refunds without a return, and those are all in February
            var products = await reports.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters { StartDate = from, EndDate = to });
            var orders = expected.NetSales == 0m ? 0 : 1;
            Check($"sales by product, {period}", (products.TotalNetRevenue, products.TotalOrderCount, products.TotalItems), (expected.NetSales, orders, orders));
        }
        else if (from == January)
        {
            await CheckCustomersAsync(from, to, expected.Total);
        }
    }

    /// <summary>
    /// What the customers spent, in the customer report, the customer list, their account, the statistics of a segment and
    /// its rules. All orders are in this period.
    /// </summary>
    private async Task CheckCustomersAsync(DateTime from, DateTime to, decimal spend)
    {
        var cohorts = await _fixture.GetService<IFinancialReportingService>().GetCustomerCohortReportAsync(
            new CustomerCohortReportParameters { StartDate = from, EndDate = to });
        Check("customer report", (cohorts.NewCustomerRevenue, cohorts.Cohorts.Sum(c => c.CohortTotalRevenue)), (spend, spend));

        var customers = (await _fixture.GetService<ICustomerService>().GetPagedAsync(new CustomerQueryParameters())).Items;
        Check("customer list", customers.Sum(c => c.TotalSpend), spend);

        var averages = 0m;
        foreach (var customer in customers)
        {
            var account = await _fixture.GetService<ICustomerAccountService>().GetProfileAsync(customer.Id);
            Check("account of the customer", account.ShouldNotBeNull().TotalSpent, customer.TotalSpend);
            foreach (var (field, value) in new[]
                     {
                         (nameof(SegmentCriteriaField.TotalSpend), customer.TotalSpend),
                         (nameof(SegmentCriteriaField.AverageOrderValue), customer.AverageOrderValue)
                     })
            {
                var rule = new SegmentCriteriaSet
                {
                    Criteria = [new SegmentCriteria { Field = field, Operator = SegmentCriteriaOperator.Equals, Value = value }]
                };
                Check($"rule for {field}", await _fixture.GetService<ISegmentCriteriaEvaluator>().EvaluateAsync(customer.Id, rule), true);
                var members = await _fixture.GetService<ICustomerSegmentService>().GetStatisticsForCriteriaAsync(rule);
                Check($"members of a segment for {field}", members.TotalMembers, customers.Count(c => (field == nameof(SegmentCriteriaField.TotalSpend) ? c.TotalSpend : c.AverageOrderValue) == value));
            }

            averages += customer.AverageOrderValue;
        }

        // Every customer has one order
        Check("average order in the customer list", averages, spend);
        var everybody = await _fixture.GetService<ICustomerSegmentService>().GetStatisticsForCriteriaAsync(new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.OrderCount), Operator = SegmentCriteriaOperator.Equals, Value = 1 }]
        });
        Check("segment statistics", (everybody.TotalMembers, everybody.TotalRevenue), (customers.Count, spend));
        Check("average order of the segment", everybody.AverageOrderValue, cohorts.NewCustomerAverageOrderValue);
    }

    /// <summary>
    /// A customer buys a card of 50, and later a scarf of 50 + 10 tax in an order of its own.
    /// </summary>
    [Fact]
    public async Task CustomerWithACardAndAScarf_TheOrderWithTheCardDoesNotLowerTheAverageOrder()
    {
        await CreateOrderAsync(January, goods: 0m, cards: [50m], "manual 50 1");
        await CreateOrderAsync(January, goods: 50m, cards: [], "manual 60 1");
        var owner = _fixture.DbContext.Customers.OrderBy(c => c.Id).First().Id;
        foreach (var invoice in _fixture.DbContext.Invoices)
        {
            invoice.CustomerId = owner;
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var customer = (await _fixture.GetService<ICustomerService>().GetPagedAsync(new CustomerQueryParameters())).Items.Single(c => c.Id == owner);
        (customer.OrderCount, customer.TotalSpend, customer.AverageOrderValue).ShouldBe((2, 60m, 60m));
        var rule = new SegmentCriteriaSet
        {
            Criteria = [new SegmentCriteria { Field = nameof(SegmentCriteriaField.AverageOrderValue), Operator = SegmentCriteriaOperator.Equals, Value = 60m }]
        };
        (await _fixture.GetService<ISegmentCriteriaEvaluator>().EvaluateAsync(owner, rule)).ShouldBeTrue();
        var statistics = await _fixture.GetService<ICustomerSegmentService>().GetStatisticsForCriteriaAsync(rule);
        (statistics.TotalMembers, statistics.TotalRevenue, statistics.AverageOrderValue).ShouldBe((1, 60m, 60m));
    }

    private void Check<T>(string what, T actual, T expected)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected))
        {
            _wrong.Add($"{what}: {actual} instead of {expected}");
        }
    }
}
