using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Earlier versions made invoices from tax exempt quotes with lines that had lost their tax rate. An edit then charged
/// the buyer the VAT inside the prices. Such an invoice gets its rates back when staff edit it, but only when it is
/// certain that nothing else changed. Reading or paying it changes nothing.
/// </summary>
[Collection("Integration Tests")]
public class EarlierExemptDraftInvoiceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task Edit_KeepsTheQuotedTotal()
    {
        using var store = await CreateStoreAsync();
        var invoiceId = await CreateEarlierInvoiceAsync(store);
        var edit = fixture.GetService<IInvoiceEditService>();

        (await edit.PreviewInvoiceEditAsync(invoiceId, CreateFreeGift()))!.Total.ShouldBe(200m);
        var untouched = await LoadAsync(invoiceId);
        untouched.Total.ShouldBe(200m);
        untouched.Orders!.SelectMany(o => o.LineItems!).ShouldAllBe(li => !li.IsTaxable);

        await EditAsync(invoiceId);

        var after = await LoadAsync(invoiceId);
        (after.Total, after.Tax).ShouldBe((200m, 0m)); // 120 and 105 without their VAT
        after.Orders!.SelectMany(o => o.LineItems!).Where(li => li.ProductId.HasValue).ShouldAllBe(li => li.IsTaxable);

        // The repair is stored, so the next edit is right as well.
        await EditAsync(invoiceId);
        (await LoadAsync(invoiceId)).Total.ShouldBe(200m);
    }

    /// <summary>On SQL Server, staff who save the quote at the same moment can make this read the victim of a deadlock.</summary>
    [Fact]
    public async Task Edit_KeepsTheQuotedTotal_WhenReadingTheQuoteLosesADeadlock()
    {
        using var store = await CreateStoreAsync();
        var invoiceId = await CreateEarlierInvoiceAsync(store);
        var deadlock = new DeadlockOnce("merchelloDraftOrders", "SELECT");
        using var scope = fixture.CreateScope();
        var edit = ActivatorUtilities.CreateInstance<InvoiceEditService>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, deadlock));

        (await edit.PreviewInvoiceEditAsync(invoiceId, CreateFreeGift()))!.Total.ShouldBe(200m);

        deadlock.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("quantity")]
    [InlineData("total")]
    [InlineData("quote")]
    public async Task Invoice_IsLeftAlone_WhenItNoLongerMatchesItsQuote(string change)
    {
        using var store = await CreateStoreAsync();
        var invoiceId = await CreateEarlierInvoiceAsync(store);
        await using (var db = fixture.CreateDbContext())
        {
            var invoice = await db.Invoices.Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
            switch (change)
            {
                case "quantity":
                    invoice.Orders!.First().LineItems!.First().Quantity = 2;
                    break;
                case "total":
                    invoice.Total = 199m;
                    break;
                default:
                    (await db.DraftOrders.SingleAsync(d => d.ConvertedInvoiceId == invoiceId)).ConvertedInvoiceId = null;
                    break;
            }

            await db.SaveChangesAsync();
        }

        await EditAsync(invoiceId);

        (await LoadAsync(invoiceId)).Orders!.SelectMany(o => o.LineItems!).ShouldAllBe(li => !li.IsTaxable && li.TaxRate == 0m);
    }

    private Task<MixedTaxBasisStore> CreateStoreAsync() =>
        MixedTaxBasisStore.CreateAsync(fixture, "GBP", storePricesIncludeTax: true, listPricesIncludeTax: null, listPrice: 120m, storePrice: 105m);

    private async Task<Guid> CreateEarlierInvoiceAsync(MixedTaxBasisStore store)
    {
        var drafts = fixture.GetService<IDraftOrderService>();
        var draft = await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = store.ExemptBuyer.Id,
            CustomerEmail = store.ExemptBuyer.Email,
            CurrencyCode = "GBP",
            TaxExempt = true,
            BillingAddress = new AddressDto { Name = "Exempt Buyer", AddressOne = "1 High Street", TownCity = "London", PostalCode = "N1 1AA", CountryCode = "GB", Email = store.ExemptBuyer.Email },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = store.Delivery.Id,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto { ProductId = store.ListProduct.Id, WarehouseId = store.Warehouse.Id, Sku = store.ListProduct.Sku, Name = "First", Quantity = 1, UnitPrice = 120m, IsTaxable = true, TaxRate = 20m },
                new CreateDraftOrderLineItemDto { ProductId = store.StoreProduct.Id, WarehouseId = store.Warehouse.Id, Sku = store.StoreProduct.Sku, Name = "Second", Quantity = 1, UnitPrice = 105m, IsTaxable = true, TaxRate = 5m }
            ]
        });
        draft.Success.ShouldBeTrue(string.Join("; ", draft.Messages.Select(m => m.Message)));
        var converted = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id });
        converted.Success.ShouldBeTrue(string.Join("; ", converted.Messages.Select(m => m.Message)));

        // What the released version stored: no rate on the lines, no basis on the lines or the quote.
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == converted.ResultObject!.Id);
        invoice.Total.ShouldBe(200m);
        invoice.AdjustedSubTotal = invoice.SubTotal;
        foreach (var line in invoice.Orders!.SelectMany(o => o.LineItems!))
        {
            line.IsTaxable = false;
            line.TaxRate = 0m;
            line.ExtendedData = WithoutBasis(line.ExtendedData);
        }

        var stored = await db.DraftOrders.Include(d => d.LineItems).SingleAsync(d => d.Id == draft.ResultObject.Id);
        foreach (var line in stored.LineItems)
        {
            line.ExtendedData = WithoutBasis(line.ExtendedData);
        }

        await db.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice.Id;

        static Dictionary<string, object> WithoutBasis(Dictionary<string, object> data) =>
            data.Where(d => d.Key != Constants.ExtendedDataKeys.LinePricesIncludeTax).ToDictionary(d => d.Key, d => d.Value);
    }

    private static EditInvoiceDto CreateFreeGift() => new()
    {
        EditReason = "Free gift",
        CustomItems = [new AddCustomItemDto { Name = "Gift", Sku = "GIFT", Price = 0m, Quantity = 1, IsPhysicalProduct = false }]
    };

    private async Task EditAsync(Guid invoiceId)
    {
        var result = await fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = CreateFreeGift()
        });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
