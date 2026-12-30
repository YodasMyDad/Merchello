using System.Reflection;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// What staff can still do with a draft order when its buyer is paying for it or has ordered it.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderStaffChangeTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private static readonly string[] Actions = ["save", "cancel", "delete", "new link", "expire", "convert"];

    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public DraftOrderStaffChangeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<string, string> OrderedOrPaying() => Combine(
        "purchase order", "free order", "paid by card", "card payment sent", "card payment unclear for days", "confirming with the bank");

    public static TheoryData<string, string> Unpaid() => Combine("nobody paid", "gave up at the bank");

    public static TheoryData<string, int> Moments()
    {
        var moments = new TheoryData<string, int>();
        foreach (var action in Actions)
        {
            for (var scope = 1; scope <= 12; scope++)
            {
                moments.Add(action, scope);
            }
        }

        return moments;
    }

    public static TheoryData<int, bool, bool> SaveMoments()
    {
        var moments = new TheoryData<int, bool, bool>();
        for (var scope = 1; scope <= 12; scope++)
        {
            moments.Add(scope, false, false);
            moments.Add(scope, true, false);
            moments.Add(scope, false, true);
        }

        return moments;
    }

    public static TheoryData<string, string> UnclearPayments()
    {
        var all = new TheoryData<string, string>();
        foreach (var action in new[] { "save", "cancel", "delete", "convert" })
        {
            foreach (var payment in new[] { "Sent", "Unknown", "Pending", "Unsettled", "released" })
            {
                all.Add(action, payment);
            }
        }

        return all;
    }

    [Theory]
    [MemberData(nameof(OrderedOrPaying))]
    public async Task OrderedOrPaying_StaffCannotChangeTheDraft(string action, string payment)
    {
        var (draft, invoiceId) = await CheckOutAsync();
        await PayAsync(invoiceId, payment);
        await ExpireLinkAsync(draft.Id);
        var before = await GetAsync(draft.Id);

        var result = await ActAsync(action, draft.Id);

        result.IsChanged.ShouldBeFalse();
        if (action != "expire")
        {
            result.Message.ShouldContain(payment is "purchase order" or "free order" or "paid by card" ? "already placed this order" : "is paying for this draft order");
        }

        await ShouldBeKeptAsync(invoiceId, before!);
    }

    [Theory]
    [MemberData(nameof(Unpaid))]
    public async Task UnpaidOrder_StaffCanChangeTheDraft_AndTheOrderCannotBePaidAnyMore(string action, string payment)
    {
        var (draft, invoiceId) = await CheckOutAsync();
        await PayAsync(invoiceId, payment);
        await ExpireLinkAsync(draft.Id);

        var result = await ActAsync(action, draft.Id);

        result.IsChanged.ShouldBeTrue(result.Message);
        await using var db = _fixture.CreateDbContext();
        var isCancelled = (await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId)).IsCancelled;
        isCancelled.ShouldBe(action is "save" or "cancel" or "delete" or "convert");
        (await GetReservedAsync()).ShouldBe(isCancelled && action != "convert" ? 0 : 3, "the stock that the order held");
    }

    /// <summary>
    /// The buyer's unpaid order holds the last parts of a bundle. They are for this buyer, so staff can make the order. When
    /// the order holds too little of one part, staff only need what is missing.
    /// </summary>
    [Theory]
    [InlineData(3, 0, true)]
    [InlineData(5, 0, false)]
    [InlineData(5, 4, true)]
    public async Task UnpaidOrder_HoldsTheLastPartsOfABundle_StaffCanMakeTheOrder(int quantity, int extraStock, bool isMade)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var catalog = new BundleTestCatalog(_fixture);
        var (cup, spoon) = (await catalog.CreateProductAsync("Cup"), await catalog.CreateProductAsync("Spoon"));
        await using (var db = _fixture.CreateDbContext())
        {
            var warehouseId = (await db.ProductWarehouses.SingleAsync(x => x.ProductId == _store.ProductId)).WarehouseId;
            db.ProductWarehouses.AddRange(
                new ProductWarehouse { ProductId = cup.Id, WarehouseId = warehouseId, Stock = 6 + extraStock, TrackStock = true },
                new ProductWarehouse { ProductId = spoon.Id, WarehouseId = warehouseId, Stock = 3 + extraStock, TrackStock = true });
            await db.SaveChangesAsync();
            await catalog.SaveBundleAsync(await db.Products.SingleAsync(x => x.Id == _store.ProductId), (cup, 2), (spoon, 1));
        }

        var invoiceId = (await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft))).Id;
        (await GetReservedPartsAsync()).ShouldBe((6, 3));
        await using (var db = _fixture.CreateDbContext())
        {
            await db.DraftOrderLineItems.Where(x => x.DraftOrderId == draft.Id && x.ProductId == _store.ProductId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Quantity, quantity));
        }

        _fixture.DbContext.ChangeTracker.Clear();

        var made = await ActAsync("convert", draft.Id);

        made.IsChanged.ShouldBe(isMade, made.Message);
        (await GetReservedPartsAsync()).ShouldBe(isMade ? (quantity * 2, quantity) : (6, 3));
        await using var after = _fixture.CreateDbContext();
        (await after.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId)).IsCancelled.ShouldBe(isMade);

        async Task<(int Cups, int Spoons)> GetReservedPartsAsync()
        {
            await using var db = _fixture.CreateDbContext();
            var reserved = await db.ProductWarehouses.AsNoTracking().ToDictionaryAsync(x => x.ProductId, x => x.ReservedStock);
            return (reserved[cup.Id], reserved[spoon.Id]);
        }
    }

    /// <summary>
    /// The API can put a product in a custom line. An order never gives the stock of such a line back
    /// (<see cref="OrderGoods.HoldsStock"/>), so checkout reserves only that of the product line.
    /// </summary>
    [Theory]
    [InlineData("save", true)]
    [InlineData("save", false)]
    [InlineData("cancel", true)]
    [InlineData("cancel", false)]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    public async Task UnpaidOrder_WithAProductInACustomLine_GivesBackWhatItReserved(string action, bool hasProductLine)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto =>
        {
            dto.LineItems[1].ProductId = dto.LineItems[0].ProductId;
            if (!hasProductLine)
            {
                dto.LineItems.RemoveAt(0);
            }
        });
        await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft));
        await using (var db = _fixture.CreateDbContext())
        {
            (await GetReservedAsync()).ShouldBe(hasProductLine ? 3 : 0);
            await db.ProductWarehouses.Where(x => x.ProductId == _store.ProductId)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.ReservedStock, p => p.ReservedStock + 20)); // Other orders
        }

        _fixture.DbContext.ChangeTracker.Clear();

        var changed = await ActAsync(action, draft.Id);

        changed.IsChanged.ShouldBeTrue(changed.Message);
        (await GetReservedAsync()).ShouldBe(20);
    }

    /// <summary>
    /// The buyer orders just before staff's request opens the database for the n-th time: before it looks, between the
    /// look and the write, or after it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Moments))]
    public async Task OrderedWhileStaffPressTheButton_TheOrderStays(string action, int scope)
    {
        var (draft, invoiceId) = await CheckOutAsync(reservesStock: true);
        await ExpireLinkAsync(draft.Id);
        var before = await GetAsync(draft.Id);
        var reserved = await GetReservedAsync();
        var isOrdered = false;
        var scopes = BeforeScope.Create(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), scope, () => isOrdered = OrderUnlessCancelled(invoiceId));
        using var services = _fixture.CreateScope();

        var result = await ActAsync(action, draft.Id, ActivatorUtilities.CreateInstance<DraftOrderService>(services.ServiceProvider, scopes));

        if (!isOrdered)
        {
            result.IsChanged.ShouldBeTrue(result.Message);
        }
        else if (result.IsChanged)
        {
            // The order came after the change. Only a new link and an expired one leave the order open to be placed.
            action.ShouldBeOneOf("new link", "expire");
        }
        else
        {
            await ShouldBeKeptAsync(invoiceId, before!);
            (await GetReservedAsync()).ShouldBe(reserved, "no stock was given back");
        }
    }

    /// <summary>
    /// The draft holds stock, and staff save it while its buyer goes to pay or orders on another server. The order has
    /// taken over the stock then, so a save that is refused must not hold it again.
    /// </summary>
    [Theory]
    [MemberData(nameof(SaveMoments))]
    public async Task OrderedWhileStaffSaveADraftThatHoldsStock_TheStockIsHeldOnce(int scope, bool isCompleted, bool isTooMany)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = true);
        var basket = await _store.OpenLinkAsync(draft);
        Guid? invoiceId = null;
        var scopes = BeforeScope.Create(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), scope, () => Task.Run(OrderAsync).GetAwaiter().GetResult());
        using var services = _fixture.CreateScope();

        var result = await ActAsync(
            "save", draft.Id, ActivatorUtilities.CreateInstance<DraftOrderService>(services.ServiceProvider, scopes), reservesStock: true, quantity: isTooMany ? 9000 : 3);

        await using var db = _fixture.CreateDbContext();
        var isOrdered = await db.Invoices.AnyAsync(x => x.Id == invoiceId && !x.IsCancelled);
        // Staff can cancel an unpaid order that they knew about, so only when it was there before they pressed the button
        isOrdered.ShouldBe(invoiceId != null && !(scope == 1 && result.IsChanged));
        result.IsChanged.ShouldBe(!isTooMany && !isOrdered, result.Message);
        (isOrdered, (await GetAsync(draft.Id))!.ReserveInventory, await GetReservedAsync()).ShouldBe((isOrdered, !isOrdered, 3), result.Message);

        async Task OrderAsync()
        {
            using var buyer = _fixture.CreateScope();
            var order = await _store.TryPlaceOrderAsync(basket, services: buyer.ServiceProvider);
            if (!order.Success)
            {
                return; // Staff were first
            }

            invoiceId = order.ResultObject!.Id;
            if (isCompleted)
            {
                (await buyer.ServiceProvider.GetRequiredService<IDraftOrderService>().CompleteFromCheckoutAsync(draft.Id, invoiceId.Value)).ShouldBeTrue();
            }
        }
    }

    /// <summary>
    /// Nobody knows whether the money of a payment comes. After two weeks, or when the buyer chose to pay another way, the
    /// buyer may pay again. Staff first settle the invoice, and can then change the draft.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnclearPayments))]
    public async Task UnclearPayment_StaffSettleTheInvoiceFirst(string action, string payment)
    {
        var (draft, invoiceId) = await CheckOutAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
            var isReleased = payment == "released";
            var sent = isReleased ? DateTime.UtcNow.AddMinutes(-20) : DateTime.UtcNow.AddDays(-20);
            invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = sent.ToString("O");
            PaymentAttempts.Save(invoice, new PaymentAttempt
            {
                Key = "key", ProviderAlias = "cards", GatewayInvoiceId = invoiceId, SentUtc = sent, TransactionId = "pi_1",
                State = isReleased ? PaymentAttemptState.Unknown : Enum.Parse<PaymentAttemptState>(payment)
            });
            db.Entry(invoice).Property(x => x.ExtendedData).IsModified = true;
            await db.SaveChangesAsync();
        }

        var invoices = _fixture.GetService<IInvoiceService>();
        if (payment == "released")
        {
            (await ((ICheckoutInvoiceService)invoices).ReleaseInvoicePaymentHoldAsync(invoiceId)).ShouldBeNull();
        }

        var before = await GetAsync(draft.Id);
        var refused = await ActAsync(action, draft.Id);

        refused.IsChanged.ShouldBeFalse();
        refused.Message.ShouldContain("never confirmed");
        await ShouldBeKeptAsync(invoiceId, before!);
        (await ActAsync("new link", draft.Id)).IsChanged.ShouldBeTrue("the buyer may pay again, and that cancels nothing here");

        (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoiceId, Reason = "Looked it up" })).Success.ShouldBeTrue();
        var changed = await ActAsync(action, draft.Id);
        changed.IsChanged.ShouldBeTrue(changed.Message);
    }

    private static TheoryData<string, string> Combine(params string[] payments)
    {
        var all = new TheoryData<string, string>();
        foreach (var action in Actions)
        {
            foreach (var payment in payments)
            {
                all.Add(action, payment);
            }
        }

        return all;
    }

    private async Task<(DraftOrder Draft, Guid InvoiceId)> CheckOutAsync(bool reservesStock = false)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.ReserveInventory = reservesStock);
        var invoice = await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft));
        _fixture.DbContext.ChangeTracker.Clear();
        return (draft, invoice.Id);
    }

    private async Task PayAsync(Guid invoiceId, string payment)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
        var payments = _fixture.GetService<PaymentFactory>();
        switch (payment)
        {
            case "purchase order":
                invoice.PurchaseOrder = "PO-1";
                break;
            case "free order":
            case "paid by card":
                db.Payments.Add(payments.CreateManualPayment(
                    invoice.Id, payment == "free order" ? 0m : invoice.Total, invoice.CurrencyCode, invoice.StoreCurrencyCode, null, "Card"));
                break;
            case "card payment sent":
                invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.AddMinutes(-1).ToString("O");
                break;
            case "card payment unclear for days":
                invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.AddDays(-3).ToString("O");
                break;
            case "confirming with the bank":
                Confirm(DateTime.UtcNow.AddMinutes(-5));
                break;
            case "gave up at the bank":
                Confirm(DateTime.UtcNow.AddMinutes(-20));
                break;
        }

        db.Entry(invoice).Property(x => x.ExtendedData).IsModified = true;
        await db.SaveChangesAsync();

        void Confirm(DateTime sentUtc) => PaymentAttempts.Save(invoice, new PaymentAttempt
        {
            Key = "key", ProviderAlias = "cards", GatewayInvoiceId = invoiceId, State = PaymentAttemptState.NeedsAction,
            SentUtc = sentUtc, TransactionId = "pi_1", IsOpenInBrowser = true
        });
    }

    private async Task<(bool IsChanged, string Message)> ActAsync(
        string action, Guid draftId, IDraftOrderService? drafts = null, bool reservesStock = false, int quantity = 3)
    {
        drafts ??= _fixture.GetService<IDraftOrderService>();
        switch (action)
        {
            case "save":
                var draft = (await GetAsync(draftId))!;
                return Of(await drafts.UpdateAsync(draftId, new CreateDraftOrderDto
                {
                    CustomerEmail = draft.CustomerEmail, CurrencyCode = draft.CurrencyCode, BillingAddress = QuoteStore.Address("GB"),
                    ShippingSameAsBilling = true, SelectedShippingOptionId = draft.SelectedShippingOptionId, ShippingAmount = 1m,
                    ReserveInventory = reservesStock,
                    LineItems = draft.LineItems.Select(x => new CreateDraftOrderLineItemDto
                    {
                        ProductId = x.ProductId, WarehouseId = x.WarehouseId, Sku = x.Sku, Name = x.Name!, UnitPrice = 444m,
                        Quantity = x.ProductId.HasValue ? quantity : x.Quantity,
                        TaxGroupId = x.TaxGroupId, LineItemType = x.LineItemType
                    }).ToList()
                }));
            case "cancel":
                return Of(await drafts.CancelAsync(draftId));
            case "delete":
                return Of(await drafts.DeleteAsync(draftId));
            case "convert":
                return Of(await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draftId, MarkAsPaid = true }));
            case "new link":
                return Of(await drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters { DraftOrderId = draftId, BaseOriginUrl = "https://shop.test" }));
            default:
                await drafts.ProcessExpirationsAsync();
                return ((await GetAsync(draftId))!.Status == DraftOrderStatus.Expired, string.Empty);
        }

        static (bool, string) Of<T>(CrudResult<T> result) => (result.Success, string.Join("; ", result.Messages.Select(x => x.Message)));
    }

    private async Task ShouldBeKeptAsync(Guid invoiceId, DraftOrder before)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId)).IsCancelled.ShouldBeFalse();
        var after = (await GetAsync(before.Id)).ShouldNotBeNull();
        (after.Status, after.ConvertedInvoiceId, after.PaymentLinkToken, after.Total, after.LineItems.Count, after.ReserveInventory)
            .ShouldBe((before.Status, invoiceId, before.PaymentLinkToken, before.Total, before.LineItems.Count, before.ReserveInventory));
    }

    private async Task ExpireLinkAsync(Guid draftId)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.DraftOrders.SingleAsync(x => x.Id == draftId)).PaymentLinkExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private bool OrderUnlessCancelled(Guid invoiceId)
    {
        using var db = _fixture.CreateDbContext();
        var invoice = db.Invoices.Single(x => x.Id == invoiceId);
        if (invoice.IsCancelled)
        {
            return false;
        }

        invoice.PurchaseOrder = "PO-1";
        db.SaveChanges();
        return true;
    }

    private async Task<DraftOrder?> GetAsync(Guid draftId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DraftOrders.AsNoTracking().Include(x => x.LineItems).SingleOrDefaultAsync(x => x.Id == draftId);
    }

    private async Task<int> GetReservedAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.ProductWarehouses.AsNoTracking().SingleAsync(x => x.ProductId == _store.ProductId)).ReservedStock;
    }

    /// <summary>Does something just before the n-th time that a service opens the database.</summary>
    public class BeforeScope : DispatchProxy
    {
        private IEFCoreScopeProvider<MerchelloDbContext> _scopes = null!;
        private Action _work = null!;
        private int _left;

        internal static IEFCoreScopeProvider<MerchelloDbContext> Create(IEFCoreScopeProvider<MerchelloDbContext> scopes, int number, Action work)
        {
            var proxy = Create<IEFCoreScopeProvider<MerchelloDbContext>, BeforeScope>();
            var state = (BeforeScope)(object)proxy;
            (state._scopes, state._left, state._work) = (scopes, number, work);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IEFCoreScopeProvider<MerchelloDbContext>.CreateScope) && --_left == 0)
            {
                _work();
            }

            return targetMethod.Invoke(_scopes, args);
        }
    }
}
