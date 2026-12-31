using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// Some gateways cannot charge the last digits of a currency, and the invoice then counts as paid. Nobody refunded that
/// difference, and a refund through such a gateway is rounded too.
/// </summary>
[Collection("Integration Tests")]
public class PurchasedGiftCardGatewayRoundingTests(ServiceTestFixture fixture)
    : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("HUF", "paypal", 22634.37, 22634)]
    [InlineData("HUF", "paypal", 22634.63, 22635)]
    [InlineData("TWD", "paypal", 1200.20, 1200)]
    [InlineData("TWD", "paypal", 1200.50, 1201)]
    [InlineData("KWD", "stripe", 20.004, 20.00)]
    [InlineData("KWD", "stripe", 20.006, 20.01)]
    [InlineData("JPY", "stripe", 5000.4, 5000)]
    [InlineData("JPY", "paypal", 5000.6, 5001)]
    [InlineData("GBP", "stripe", 50, 50)]
    public async Task PaidInFull_CardIsIssued_AndNoNoteSpeaksOfARefund(string currency, string provider, decimal price, decimal charged)
    {
        var invoice = await SeedAsync(currency, price, giftCards: 1);

        await PayAsync(invoice, provider, charged);

        (await Fixture.GetService<IPaymentService>().GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);
        await ShouldHaveAsync(invoice, issued: 1, waiting: 0);
        (await GetNotesAsync(invoice)).ShouldAllBe(n => !n.Contains("refund"));
    }

    [Theory]
    [InlineData("HUF", "paypal", 22634.37, 22634)]
    [InlineData("HUF", "paypal", 22634.63, 22635)]
    [InlineData("TWD", "paypal", 1200.20, 1200)]
    [InlineData("KWD", "stripe", 20.004, 20.00)]
    [InlineData("KWD", "stripe", 20.006, 20.01)]
    [InlineData("JPY", "stripe", 5000.4, 5000)]
    public async Task EverythingRefunded_NoCard(string currency, string provider, decimal price, decimal charged)
    {
        var invoice = await SeedAsync(currency, price, giftCards: 1);
        await HoldAsync(invoice);
        await PayAsync(invoice, provider, charged);
        await RefundAsync(invoice, charged);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 0, waiting: 0);
    }

    [Theory]
    [InlineData("HUF", "paypal", 22634.37, 45269, 22634)]
    [InlineData("HUF", "paypal", 22634.20, 45268, 22634)]
    [InlineData("TWD", "paypal", 1200.40, 2401, 1200)]
    [InlineData("KWD", "stripe", 20.004, 40.01, 20.00)]
    [InlineData("JPY", "stripe", 5000.4, 10001, 5000)]
    public async Task OneOfTwoCardsRefunded_TheOtherIsIssued(string currency, string provider, decimal price, decimal charged, decimal refund)
    {
        var invoice = await SeedAsync(currency, price, giftCards: 2);
        await HoldAsync(invoice);
        await PayAsync(invoice, provider, charged);
        await RefundAsync(invoice, refund);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, waiting: 0);
    }

    [Theory]
    [InlineData(10000, 1, 0)] // Less than the card cost.
    [InlineData(22634, 0, 1)]
    public async Task RefundWithAJacket_FollowsTheSameRules(decimal refund, int issued, int waiting)
    {
        var invoice = await SeedAsync("HUF", 22634.37m, giftCards: 1, jacketPrice: 22634.37m);
        await HoldAsync(invoice);
        await PayAsync(invoice, "paypal", 45269m);
        await RefundAsync(invoice, refund);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued, waiting);
    }

    [Fact]
    public async Task RefundOfASecondPayment_IsNotForTheCard()
    {
        var invoice = await SeedAsync("HUF", 22634.37m, giftCards: 1);
        await HoldAsync(invoice);
        await PayAsync(invoice, "paypal", 22634m);
        await PayAsync(invoice, "paypal", 22634m);
        await RefundAsync(invoice, 22634m);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, waiting: 0);
    }

    [Fact]
    public async Task CancelledOrderExplainsTheRoundedRefund()
    {
        var invoice = await SeedAsync("HUF", 22634.37m, giftCards: 1, jacketPrice: 22634.37m, jacketInOwnOrder: true);
        var orders = await GetOrdersAsync(invoice);
        var giftOrder = orders.Single(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard));
        await HoldAsync(giftOrder.Id);
        await PayAsync(invoice, "paypal", 45269m);
        await SetStatusAsync(orders.Single(o => o.Id != giftOrder.Id).Id, OrderStatus.Cancelled);
        await RefundAsync(invoice, 22634m);

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, waiting: 0);
    }

    [Fact]
    public async Task ReturnExplainsTheRoundedRefund()
    {
        var invoice = await SeedAsync("HUF", 22634.37m, giftCards: 1, jacketPrice: 22634.37m);
        await HoldAsync(invoice);
        await PayAsync(invoice, "paypal", 45269m);
        await RefundAsync(invoice, 22634m);
        await using (var db = Fixture.CreateDbContext())
        {
            db.Returns.Add(new Return
            {
                InvoiceId = invoice.Id,
                CustomerId = invoice.CustomerId,
                RmaNumber = "RMA-1",
                Status = ReturnStatus.Approved,
                RefundAmount = 22634.37m,
                CurrencyCode = "HUF"
            });
            await db.SaveChangesAsync();
        }

        await ReleaseAsync(invoice);

        await ShouldHaveAsync(invoice, issued: 1, waiting: 0);
    }

    private async Task<Invoice> SeedAsync(
        string currency, decimal price, int giftCards, decimal jacketPrice = 0m, bool jacketInOwnOrder = false)
    {
        var builder = Fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(
            total: (giftCards * price) + jacketPrice, customer: builder.CreateCustomer("gift@example.com"));
        invoice.CurrencyCode = currency;
        invoice.StoreCurrencyCode = "GBP";
        invoice.SubTotal = invoice.AdjustedSubTotal = invoice.Total;
        var order = builder.CreateOrder(invoice, status: OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, null, name: "Gift card", quantity: giftCards, amount: price, taxRate: 0m).LineItemType = LineItemType.GiftCard;
        if (jacketPrice > 0m)
        {
            order = jacketInOwnOrder ? builder.CreateOrder(invoice, status: OrderStatus.ReadyToFulfill) : order;
            builder.CreateLineItem(order, null, name: "Jacket", quantity: 1, amount: jacketPrice, taxRate: 0m);
        }

        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task PayAsync(Invoice invoice, string provider, decimal amount)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = provider,
            TransactionId = $"tx_{Guid.NewGuid():N}",
            Amount = amount,
            CurrencyCode = invoice.CurrencyCode
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ShouldHaveAsync(Invoice invoice, int issued, int waiting)
    {
        var notes = string.Join(" | ", await GetNotesAsync(invoice));
        (await GetCardsAsync(invoice)).Count.ShouldBe(issued, notes);
        (await Fixture.GetService<IPurchasedGiftCardService>().GetWaitingAsync(invoice.Id)).Count.ShouldBe(waiting, notes);
    }
}
