using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// When staff add a product to an order, the customer gets the price of their own price list, taxed as that list says,
/// whatever the rest of the invoice does.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceEditAddedProductPriceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, true, 120, 120)]
    [InlineData(true, false, 100, 120)]
    [InlineData(false, true, 120, 120)]
    [InlineData(false, false, 100, 120)]
    public async Task AddedProduct_UsesTheSegmentPriceListAndItsBasis(bool storePricesIncludeTax, bool listPricesIncludeTax, decimal listPrice, decimal expectedWithTax)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice, storePrice: storePricesIncludeTax ? 105m : 100m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 0, 1));
        invoice.Total.ShouldBe(105m);

        await AddListProductAsync(fixture.GetService<IInvoiceEditService>(), store, invoice, expectedPreviewTotal: 105m + expectedWithTax);

        var after = await LoadAsync(invoice.Id);
        (after.Total, after.Tax).ShouldBe((105m + expectedWithTax, 25m));
        after.PricesIncludeTax.ShouldBe(storePricesIncludeTax || listPricesIncludeTax);
        var added = after.Orders!.SelectMany(o => o.LineItems!).Single(li => li.ProductId == store.ListProduct.Id);
        (added.Amount, added.GetOwnPricesIncludeTax()).ShouldBe((listPrice, listPricesIncludeTax));
    }

    [Fact]
    public async Task AddedProduct_UsesTheMemberGroupPriceList()
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", true, true, listPrice: 120m, storePrice: 105m);
        var memberKey = Guid.NewGuid();
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == store.Buyer.Id)).MemberKey = memberKey;
            await db.SaveChangesAsync();
        }

        var priceLists = fixture.GetService<IPriceListService>();
        var goldList = await priceLists.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "Gold",
            Alias = "gold",
            CurrencyCode = "GBP",
            PricesIncludeTax = false,
            Priority = 100,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.MemberGroup, MemberGroupName = "Gold" }]
        });
        goldList.Success.ShouldBeTrue();
        await priceLists.UpsertEntriesAsync(goldList.ResultObject!.Id, [new UpsertPriceListEntryDto { ProductId = store.ListProduct.Id, CurrencyCode = "GBP", Price = 50m }]);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 0, 1));

        var member = Mock.Of<IMember>(m => m.Id == 7 && m.Key == memberKey);
        var members = new Mock<IMemberService>();
        members.Setup(m => m.GetById(memberKey)).Returns(member);
        members.Setup(m => m.GetAllRoles(7)).Returns(["Gold"]);
        var edit = ActivatorUtilities.CreateInstance<InvoiceEditService>(fixture.GetService<IServiceProvider>(), members.Object);

        await AddListProductAsync(edit, store, invoice, expectedPreviewTotal: 165m); // 105 + 50 + 20%

        (await LoadAsync(invoice.Id)).Total.ShouldBe(165m);
    }

    /// <summary>
    /// One costs 10.00, five or more cost 8.00 each. The quantity of a line decides, as it does in checkout.
    /// </summary>
    [Theory]
    [InlineData(1, 5)]
    [InlineData(5, 1)]
    [InlineData(5, 5)]
    [InlineData(4, 4)]
    public async Task TwoLinesOfOneProduct_EachHaveTheTierPriceOfTheirOwnQuantity(int first, int second)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", true, true, listPrice: 10m, storePrice: 105m);
        await fixture.GetService<IPriceListService>().UpsertEntriesAsync(
            store.PriceListId,
            [new UpsertPriceListEntryDto { ProductId = store.ListProduct.Id, CurrencyCode = "GBP", MinQuantity = 5, Price = 8m }]);
        var request = new EditInvoiceDto
        {
            EditReason = "Two more lines",
            ProductsToAdd = [.. new[] { first, second }.Select(quantity => new AddProductToOrderDto
            {
                ProductId = store.ListProduct.Id, Quantity = quantity, WarehouseId = store.Warehouse.Id, ShippingOptionId = store.Delivery.Id
            })]
        };
        var expected = 105m;
        foreach (var quantity in new[] { first, second })
        {
            var bought = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, quantity, 0));
            bought.Total.ShouldBe(quantity * (quantity >= 5 ? 8m : 10m));
            expected += bought.Total;
        }

        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 0, 1));
        var edit = fixture.GetService<IInvoiceEditService>();
        var preview = await edit.PreviewInvoiceEditAsync(invoice.Id, request);
        var result = await edit.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoice.Id, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        fixture.DbContext.ChangeTracker.Clear();

        result.Success.ShouldBeTrue(result.ErrorMessage);
        preview!.Total.ShouldBe(expected);
        (await LoadAsync(invoice.Id)).Total.ShouldBe(expected);
    }

    [Fact]
    public async Task FixedOrderDiscount_IsWorthTheSame_WhenTheInvoiceStartsToCountWithTax()
    {
        // Prices without tax: 100 less 10 is 90, plus 5% is 94.50.
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", false, true, listPrice: 120m, storePrice: 100m, fixedDiscount: 10m);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 0, 1, MixedTaxBasisStore.FixedCode));
        (invoice.Total, invoice.PricesIncludeTax).ShouldBe((94.5m, false));
        await using (var db = fixture.CreateDbContext())
        {
            // A plain discount from staff: no code that is checked again.
            foreach (var line in await db.LineItems.Where(li => li.Order!.InvoiceId == invoice.Id && li.LineItemType == LineItemType.Discount).ToListAsync())
            {
                line.Sku = "GOODWILL";
                line.ExtendedData = new Dictionary<string, object>
                {
                    [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                    [Constants.ExtendedDataKeys.DiscountValue] = 10m
                };
            }

            await db.SaveChangesAsync();
        }

        // The same as an invoice without tax in its prices: 200 less 10 is 190, plus 5% of 95 and 20% of 95.
        await AddListProductAsync(fixture.GetService<IInvoiceEditService>(), store, invoice, expectedPreviewTotal: 213.75m);

        var after = await LoadAsync(invoice.Id);
        after.PricesIncludeTax.ShouldBeTrue();
        (after.SubTotal, after.Discount, after.Total).ShouldBe((225m, 11.25m, 213.75m)); // 5 off each product, with 5% and 20% tax
    }

    private async Task AddListProductAsync(IInvoiceEditService edit, MixedTaxBasisStore store, Invoice invoice, decimal expectedPreviewTotal)
    {
        var request = new EditInvoiceDto
        {
            EditReason = "Customer asked for one more thing",
            ProductsToAdd = [new AddProductToOrderDto { ProductId = store.ListProduct.Id, Quantity = 1, WarehouseId = store.Warehouse.Id, ShippingOptionId = store.Delivery.Id }]
        };
        var preview = await edit.PreviewInvoiceEditAsync(invoice.Id, request);
        preview!.Total.ShouldBe(expectedPreviewTotal);

        var result = await edit.EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = invoice.Id, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
