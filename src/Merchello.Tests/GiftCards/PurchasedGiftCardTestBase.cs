using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// The steps of a purchase with gift cards: buy, hold, pay, refund and release.
/// </summary>
public abstract class PurchasedGiftCardTestBase
{
    protected PurchasedGiftCardTestBase(ServiceTestFixture fixture)
    {
        Fixture = fixture;
        Fixture.ResetDatabase();
        Fixture.ResetMocks();
    }

    private int _customers;

    protected ServiceTestFixture Fixture { get; }

    /// <summary>
    /// An invoice with gift cards of 50.00 and, if it has a price, a jacket. Tax is for the jacket and the shipping, not
    /// for the cards. The discount is for the whole order.
    /// </summary>
    protected async Task<Invoice> SeedAsync(
        OrderStatus status,
        int giftCards,
        decimal jacketPrice = 0m,
        bool jacketInOwnOrder = false,
        decimal taxRate = 0m,
        decimal shipping = 0m,
        decimal discountPercentage = 0m)
    {
        var builder = Fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var goods = giftCards * 50m + jacketPrice;
        var discount = goods * discountPercentage / 100m;
        var tax = (jacketPrice * (1m - (discountPercentage / 100m)) + shipping) * taxRate / 100m;
        var invoice = builder.CreateInvoice(total: goods - discount + shipping + tax, customer: builder.CreateCustomer(_customers++ == 0 ? "gift@example.com" : $"gift{_customers}@example.com"));
        invoice.SubTotal = goods;
        invoice.Discount = discount;
        invoice.AdjustedSubTotal = goods - discount;
        invoice.Tax = tax;
        var order = builder.CreateOrder(invoice, warehouse, option, status);
        builder.CreateLineItem(order, null, name: "Gift card", quantity: giftCards, amount: 50m, taxRate: 0m).LineItemType = LineItemType.GiftCard;
        if (discount > 0m)
        {
            builder.CreateLineItem(order, null, name: "Discount", amount: -discount, isTaxable: false, taxRate: 0m, lineItemType: LineItemType.Discount);
        }

        if (jacketPrice > 0m)
        {
            if (jacketInOwnOrder)
            {
                order = builder.CreateOrder(invoice, warehouse, option, status);
            }

            builder.CreateLineItem(order, null, name: "Jacket", quantity: 1, amount: jacketPrice, taxRate: taxRate);
        }

        order.ShippingCost = shipping;
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    protected async Task PayAsync(Invoice invoice, decimal? amount = null)
    {
        (await Fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_{Guid.NewGuid():N}",
            Amount = amount ?? invoice.Total
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    protected async Task RefundAsync(Invoice invoice, decimal amount)
    {
        (await Fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = await GetPaymentIdAsync(invoice),
            Amount = amount,
            Reason = "Refund"
        })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    protected async Task HoldAsync(Invoice invoice) => await HoldAsync((await GetOrdersAsync(invoice)).Single().Id);

    protected async Task HoldAsync(Guid orderId)
    {
        (await Fixture.GetService<IOrderHoldService>().PlaceAsync(new PlaceOrderHoldParameters { OrderId = orderId, Reason = "Fraud?" }))
            .ResultObject.ShouldBe(OrderStatus.OnHold);
        Fixture.DbContext.ChangeTracker.Clear();
    }

    protected async Task ReleaseAsync(Invoice invoice)
    {
        var holds = Fixture.GetService<IOrderHoldService>();
        var hold = (await holds.GetHoldsAsync(invoice.Id)).ShouldHaveSingleItem();
        var released = await holds.ReleaseAsync(new ReleaseOrderHoldParameters
        {
            OrderId = hold.OrderId,
            HoldVersion = hold.Version,
            AcknowledgedWarnings = hold.Warnings,
            Reason = "Checked"
        });
        released.ResultObject.ShouldNotBeNull();
        released.ResultObject.ShouldNotBe(OrderStatus.OnHold);
        Fixture.DbContext.ChangeTracker.Clear();
    }

    protected async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        (await Fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = status, Reason = "Checked" })).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
    }

    protected async Task<Guid> GetPaymentIdAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Payments.Where(p => p.InvoiceId == invoice.Id && p.PaymentType == PaymentType.Payment).Select(p => p.Id).FirstAsync();
    }

    protected async Task<List<Order>> GetOrdersAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Orders.AsNoTracking().Include(o => o.LineItems).Where(o => o.InvoiceId == invoice.Id).ToListAsync();
    }

    protected async Task<List<GiftCard>> GetCardsAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.GiftCards.AsNoTracking().Where(g => g.SourceInvoiceId == invoice.Id).ToListAsync();
    }

    protected async Task<List<string>> GetNotesAsync(Invoice invoice)
    {
        await using var db = Fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        saved.Notes.Where(n => n.VisibleToCustomer).ShouldAllBe(n => !n.Description!.Contains("Gift card"));
        return saved.Notes.Select(n => n.Description ?? string.Empty).ToList();
    }
}
