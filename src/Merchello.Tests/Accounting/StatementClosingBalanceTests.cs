using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// A statement closes with what the invoices say is due, less what was paid too much, whatever was paid, refunded and
/// disputed before. The next statement opens with the same amount.
/// </summary>
[Collection("Integration Tests")]
public class StatementClosingBalanceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private static readonly DateTime January = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <param name="events">What happened to an invoice of 80 from January, each with its month: pay, refund and dispute (lost).</param>
    [Theory]
    [InlineData("pay 80 1", 0, "Invoice, Payment")]
    [InlineData("pay 50 1", 30, "Invoice, Payment")]
    [InlineData("pay 100 1", -20, "Invoice, Payment")]
    [InlineData("pay 80 1, refund 80 2", 0, "Invoice, Payment, Refund, Credit Note 80")]
    [InlineData("pay 80 1, refund 30 2", 0, "Invoice, Payment, Refund, Credit Note 30")]
    [InlineData("pay 80 1, refund 30 1, refund 50 2", 0, "Invoice, Payment, Refund, Credit Note 30, Refund, Credit Note 50")]
    [InlineData("pay 100 1, refund 20 2", 0, "Invoice, Payment, Refund")]
    [InlineData("pay 100 1, refund 50 2", 0, "Invoice, Payment, Refund, Credit Note 30")]
    [InlineData("pay 80 1, dispute 80 2", 0, "Invoice, Payment, Chargeback, Dispute Adjustment 80")]
    // Paid once more
    [InlineData("pay 80 1, refund 80 2, pay 80 3", 0, "Invoice, Payment, Refund, Credit Note 80, Payment, Credit Reversal -80")]
    [InlineData("pay 80 1, refund 30 2, pay 30 3", 0, "Invoice, Payment, Refund, Credit Note 30, Payment, Credit Reversal -30")]
    [InlineData("pay 80 1, refund 80 2, pay 50 3", 0, "Invoice, Payment, Refund, Credit Note 80, Payment, Credit Reversal -50")]
    [InlineData("pay 80 1, refund 80 2, pay 100 3", -20, "Invoice, Payment, Refund, Credit Note 80, Payment, Credit Reversal -80")]
    [InlineData("pay 80 1, refund 80 2, pay 80 3, refund 80 3", 0, "Invoice, Payment, Refund, Credit Note 80, Payment, Credit Reversal -80, Refund, Credit Note 80")]
    [InlineData("pay 80 1, dispute 80 2, pay 80 3", 0, "Invoice, Payment, Chargeback, Dispute Adjustment 80, Payment, Credit Reversal -80")]
    // Never paid in full
    [InlineData("pay 50 1, refund 20 2", 50, "Invoice, Payment, Refund")]
    [InlineData("pay 50 1, refund 20 2, pay 10 3", 40, "Invoice, Payment, Refund, Payment")]
    [InlineData("pay 50 1, refund 50 2", 0, "Invoice, Payment, Refund, Credit Note 80")]
    [InlineData("pay 50 1, refund 20 2, pay 30 3", 0, "Invoice, Payment, Refund, Payment, Credit Note 20")]
    [InlineData("pay 50 1, dispute 10 2", 0, "Invoice, Payment, Chargeback, Dispute Adjustment 40")]
    public async Task Statement_ClosesWithWhatIsDue(string events, int closing, string lines)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var invoice = CreateInvoice(builder, 80m, January.AddDays(2));
        var number = 0;
        foreach (var entry in events.Split(", ").Select(e => e.Split(' ')))
        {
            var date = January.AddMonths(int.Parse(entry[2], CultureInfo.InvariantCulture) - 1).AddDays(9).AddMinutes(number++);
            AddPayment(builder, invoice, entry[0], decimal.Parse(entry[1], CultureInfo.InvariantCulture), date);
        }

        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var statement = await ShouldAddUpAsync(invoice.CustomerId);

        statement.ClosingBalance.ShouldBe(closing);
        string.Join(", ", statement.Lines.Select(l => l.Type is "Credit Note" or "Dispute Adjustment" or "Credit Reversal" or "Rounding"
                ? $"{l.Type} {(l.Credit ?? 0m) - (l.Debit ?? 0m):0.##}"
                : l.Type))
            .ShouldBe(lines);
    }

    /// <summary>PayPal takes whole forints only. The invoice is paid, so its last digits are not due.</summary>
    [Fact]
    public async Task AmountThatTheGatewayRounded_IsNotDue()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var invoice = CreateInvoice(builder, 1000.4m, January, "HUF");
        AddPayment(builder, invoice, "pay", 1000m, January.AddDays(1)).PaymentProviderAlias = "paypal";
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var statement = await ShouldAddUpAsync(invoice.CustomerId);

        statement.ClosingBalance.ShouldBe(0m);
        statement.Lines.Select(l => l.Type).ShouldBe(["Invoice", "Payment", "Rounding"]);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task ManyInvoices_AddUpOnEveryStatement(bool hasTwoCurrencies, int seed)
    {
        var random = new Random(seed);
        for (var run = 0; run < 12; run++)
        {
            fixture.ResetDatabase();
            fixture.ResetMocks();
            var builder = fixture.CreateDataBuilder();
            var customer = builder.CreateCustomer("accounts@example.com");
            var story = $"run {run}:";
            for (var n = 0; n < 5; n++)
            {
                var date = January.AddDays(random.Next(0, 100));
                var invoice = CreateInvoice(builder, random.Next(1000, 20000) / 100m, date, hasTwoCurrencies && n % 2 == 1 ? "USD" : "GBP", customer);
                var (paid, net) = (0m, 0m);
                story += $" [{invoice.CurrencyCode} {invoice.Total} on {date:M-d}";
                for (var step = random.Next(0, 6); step > 0; step--)
                {
                    date = date.AddDays(random.Next(1, 25));
                    var type = net <= 0m ? "pay" : random.Next(5) switch { 0 or 1 => "pay", 4 => "dispute", _ => "refund" };
                    var most = type != "pay" ? net : net < invoice.Total ? invoice.Total - net : 10m;
                    var amount = random.Next(2) == 0 ? most : Math.Max(0.01m, Math.Round(most * random.Next(10, 130) / 100m, 2));
                    amount = type == "pay" ? amount : Math.Min(amount, net);
                    AddPayment(builder, invoice, type, amount, date);
                    paid += type == "pay" ? amount : 0m;
                    net += type == "pay" ? amount : -amount;
                    story += $", {type} {amount} on {date:M-d}";
                }

                story += "]";
            }

            await builder.SaveChangesAsync();
            fixture.DbContext.ChangeTracker.Clear();

            await ShouldAddUpAsync(customer.Id, story);
        }
    }

    /// <summary>
    /// Compares the statement with the outstanding balance and the credit of every invoice, and with a statement for every month.
    /// </summary>
    private async Task<CustomerStatementDto> ShouldAddUpAsync(Guid customerId, string? story = null)
    {
        var end = January.AddMonths(9);
        var statement = await GetStatementAsync(customerId, January, end);
        var outstanding = await CreateService().GetOutstandingBalanceAsync(customerId);
        await using var db = fixture.CreateDbContext();
        var invoices = await db.Invoices.AsNoTracking().Include(i => i.Payments).Where(i => i.CustomerId == customerId).ToListAsync();
        var isInOneCurrency = invoices.Select(i => i.CurrencyCode).Distinct().Count() == 1;
        var credit = invoices.Select(i => fixture.GetService<IPaymentService>().CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = i.Payments!,
            InvoiceTotal = i.Total,
            CurrencyCode = i.CurrencyCode,
            InvoiceTotalInStoreCurrency = i.TotalInStoreCurrency,
            StoreCurrencyCode = i.StoreCurrencyCode
        })).Sum(s => s.CreditDue == 0m ? 0m : isInOneCurrency ? s.CreditDue : s.CreditDueInStoreCurrency!.Value);

        statement.ClosingBalance.ShouldBe(outstanding.TotalOutstanding - credit, story);
        statement.Aging.Total.ShouldBe(outstanding.TotalOutstanding, story);
        statement.OpeningBalance.ShouldBe(0m, story);
        var balance = 0m;
        for (var month = January; month < end; month = month.AddMonths(1))
        {
            var part = await GetStatementAsync(customerId, month, month.AddMonths(1).AddDays(-1));
            part.OpeningBalance.ShouldBe(balance, $"{month:MMMM} {story}");
            (part.OpeningBalance + part.Lines.Sum(l => (l.Debit ?? 0m) - (l.Credit ?? 0m))).ShouldBe(part.ClosingBalance, $"{month:MMMM} {story}");
            part.Lines.ShouldAllBe(l => (l.Debit ?? 0m) >= 0m && (l.Credit ?? 0m) >= 0m);
            balance = part.ClosingBalance;
        }

        balance.ShouldBe(statement.ClosingBalance, story);
        return statement;
    }

    private Task<CustomerStatementDto> GetStatementAsync(Guid customerId, DateTime start, DateTime end) =>
        CreateService().GetStatementDataAsync(new GenerateStatementParameters { CustomerId = customerId, PeriodStart = start, PeriodEnd = end });

    private StatementService CreateService() =>
        ActivatorUtilities.CreateInstance<StatementService>(fixture.CreateScope().ServiceProvider);

    private static Invoice CreateInvoice(TestDataBuilder builder, decimal total, DateTime date, string currency = "GBP", Core.Customers.Models.Customer? customer = null)
    {
        var invoice = builder.CreateInvoice(total: total, customer: customer);
        invoice.CurrencyCode = currency;
        invoice.StoreCurrencyCode = currency == "USD" ? "GBP" : currency;
        invoice.PricingExchangeRate = currency == "USD" ? 0.8m : null;
        invoice.TotalInStoreCurrency = currency == "USD" ? Math.Round(total * 0.8m, 2) : total;
        invoice.DateCreated = date;
        return invoice;
    }

    private static Payment AddPayment(TestDataBuilder builder, Invoice invoice, string type, decimal amount, DateTime date)
    {
        var payment = builder.CreatePayment(invoice, type == "pay" ? amount : -amount, invoice.CurrencyCode);
        payment.DateCreated = date;
        payment.CaptureStatus = PaymentCaptureStatus.Captured;
        payment.AmountInStoreCurrency = invoice.PricingExchangeRate is { } rate ? Math.Round(payment.Amount * rate, 2) : payment.Amount;
        payment.PaymentType = type switch
        {
            "pay" => PaymentType.Payment,
            "dispute" => PaymentType.Chargeback,
            _ => PaymentType.PartialRefund
        };
        return payment;
    }
}
