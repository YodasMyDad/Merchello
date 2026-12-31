using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Staff put a purchase order number on a quote. They find it on the order too, but on an order from checkout the number
/// itself means that the buyer ordered on account, so an order that nobody paid may not get it.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderPurchaseOrderNumberTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string Number = "PO-4711";
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public DraftOrderPurchaseOrderNumberTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task PaymentLink_StaffSeeTheNumberInANote_AndTheOrderIsNotPlacedByIt()
    {
        var draft = await CreateAsync(Number);

        var invoice = await LoadAsync((await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft))).Id);

        invoice.PurchaseOrder.ShouldBeNull();
        GetNotes(invoice).ShouldHaveSingleItem().VisibleToCustomer.ShouldBeFalse();
        var saved = await _fixture.GetService<IDraftOrderService>().UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, _ => { }));
        saved.Success.ShouldBeTrue("nobody paid or ordered on account yet, so staff can still change the quote");
        (await LoadAsync(invoice.Id)).IsCancelled.ShouldBeTrue();
    }

    [Theory]
    [InlineData("BUYER-1", 1)]
    [InlineData(Number, 0)]
    public async Task PaymentLink_BuyerOrdersOnAccount_TheirNumberCounts(string buyersNumber, int notes)
    {
        var draft = await CreateAsync(Number);

        var invoice = await LoadAsync((await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft), purchaseOrder: buyersNumber)).Id);

        invoice.PurchaseOrder.ShouldBe(buyersNumber);
        GetNotes(invoice).Count.ShouldBe(notes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task PaymentLink_QuoteWithoutANumber_HasNoNote(string? number)
    {
        var draft = await CreateAsync(number);

        var invoice = await LoadAsync((await _store.PlaceOrderAsync(await _store.OpenLinkAsync(draft))).Id);

        invoice.Notes.ShouldNotContain(x => x.Description!.Contains("purchase order", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Conversion_TheOrderHasTheNumber()
    {
        var draft = await CreateAsync(Number);
        _fixture.DbContext.ChangeTracker.Clear();

        var converted = await _fixture.GetService<IDraftOrderService>().ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id });

        var invoice = await LoadAsync(converted.ResultObject!.Id);
        invoice.PurchaseOrder.ShouldBe(Number);
        GetNotes(invoice).ShouldBeEmpty();
    }

    private Task<DraftOrder> CreateAsync(string? number) =>
        _store.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.PurchaseOrder = number);

    private static List<InvoiceNote> GetNotes(Invoice invoice) =>
        invoice.Notes.Where(x => x.Description?.Contains(Number, StringComparison.Ordinal) == true).ToList();

    private async Task<Invoice> LoadAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == id);
    }
}
