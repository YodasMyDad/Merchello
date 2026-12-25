using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Baskets and invoices stored by earlier versions say once, for the whole basket or invoice, whether prices include
/// tax. Their lines say nothing. They keep the totals they had, and issued invoices never change by themselves.
/// </summary>
[Collection("Integration Tests")]
public class SavedBeforeLineTaxBasisTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(false, false, 200, 1.2)] // prices without tax: 100 + 100, plus 20% and 5%
    [InlineData(true, true, 200, 1)]
    [InlineData(false, true, 200, 1)]    // the price list set the basis of the whole basket
    [InlineData(true, false, 200, 1.2)]
    public async Task OldBasket_KeepsItsTotals_WhenLoadedAndCalculated(bool storePricesIncludeTax, bool basketPricesIncludeTax, decimal expectedSubTotal, decimal expectedFactor)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax: basketPricesIncludeTax);
        var expectedTotal = expectedFactor == 1m ? 200m : 225m;
        var saved = await SaveOldBasketAsync(store, basketPricesIncludeTax);

        var loaded = await LoadBasketAsync(saved.Id);
        loaded.LineItems.HasOwnTaxBasis().ShouldBeFalse();
        await store.CalculateAsync(loaded);

        (loaded.SubTotal, loaded.Total).ShouldBe((expectedSubTotal, expectedTotal));
        loaded.PricesIncludeTax.ShouldBe(basketPricesIncludeTax);

        var invoice = await store.CheckOutAsync(loaded);
        (invoice.SubTotal, invoice.Total, invoice.PricesIncludeTax).ShouldBe((expectedSubTotal, expectedTotal, basketPricesIncludeTax));
    }

    [Fact]
    public async Task OldBasket_KeepsTheMeaningOfItsLines_WhenAnotherProductIsAdded()
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax: true, listPricesIncludeTax: true);
        var saved = await SaveOldBasketAsync(store, basketPricesIncludeTax: true);
        var loaded = await LoadBasketAsync(saved.Id);
        var checkout = fixture.GetService<ICheckoutService>();

        await checkout.AddToBasketAsync(loaded, checkout.CreateLineItem(store.StoreProduct, 1), "GB");
        await store.CalculateAsync(loaded);

        loaded.Total.ShouldBe(300m); // 100 + 2 x 100, tax included
        loaded.PricesIncludeTax.ShouldBeTrue();
    }

    [Fact]
    public async Task OldBasket_WithBothKindsOfPrice_IsTaxedCorrectly_OncePricesAreRefreshed()
    {
        // Earlier versions let the price list decide for the store's own product too: 105 with tax became 105 plus tax.
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", true, false, listPrice: 100m, storePrice: 105m);
        var basket = await store.FillBasketAsync(store.Buyer, 1, 1);
        MakeOld(basket, pricesIncludeTax: false);
        await store.SaveAsync(basket);

        var loaded = await LoadBasketAsync(basket.Id);
        await store.CalculateAsync(loaded);
        loaded.Total.ShouldBe(230.25m); // 120 + 110.25, as before

        await fixture.GetService<ICheckoutService>().RefreshBasketMarketPricingAsync(loaded, "GB", "GBP");
        loaded.LineItems.HasOwnTaxBasis().ShouldBeTrue();
        await store.CalculateAsync(loaded);
        loaded.Total.ShouldBe(225m); // 120 + 105
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 225)]
    public async Task IssuedInvoice_IsUnchanged_ByLoadingItAndByAnEditThatAddsNothing(bool pricesIncludeTax, decimal expectedTotal)
    {
        using var store = await CreateStoreAsync(pricesIncludeTax, listPricesIncludeTax: null);
        var basket = await SaveOldBasketAsync(store, pricesIncludeTax);
        var invoiceId = (await store.CheckOutAsync(basket)).Id;
        await MakeInvoiceOldAsync(invoiceId);
        store.SetStorePricesIncludeTax(!pricesIncludeTax); // changing the store setting later does not matter

        var edit = fixture.GetService<IInvoiceEditService>();
        var before = await LoadInvoiceAsync(invoiceId);
        before.Total.ShouldBe(expectedTotal);
        await edit.GetInvoiceForEditAsync(invoiceId);
        (await edit.PreviewInvoiceEditAsync(invoiceId, new EditInvoiceDto()))!.Total.ShouldBe(expectedTotal);
        (await LoadInvoiceAsync(invoiceId)).DateUpdated.ShouldBe(before.DateUpdated);

        var edited = await edit.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId,
            AuthorId = Guid.NewGuid(),
            AuthorName = "Staff",
            Request = new EditInvoiceDto
            {
                EditReason = "Free gift",
                CustomItems = [new AddCustomItemDto { Name = "Gift", Sku = "GIFT", Price = 0m, Quantity = 1, IsPhysicalProduct = false }]
            }
        });

        edited.Success.ShouldBeTrue(edited.ErrorMessage);
        var after = await LoadInvoiceAsync(invoiceId);
        (after.SubTotal, after.Tax, after.Total, after.PricesIncludeTax).ShouldBe((before.SubTotal, before.Tax, before.Total, pricesIncludeTax));
    }

    private Task<MixedTaxBasisStore> CreateStoreAsync(bool storePricesIncludeTax, bool? listPricesIncludeTax) =>
        MixedTaxBasisStore.CreateAsync(fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice: 100m, storePrice: 100m);

    private static async Task<Basket> SaveOldBasketAsync(MixedTaxBasisStore store, bool basketPricesIncludeTax)
    {
        var basket = await store.FillBasketAsync(store.Buyer, 1, 1);
        MakeOld(basket, basketPricesIncludeTax);
        await store.SaveAsync(basket);
        return basket;
    }

    /// <summary>Turns a basket into what the released version stored.</summary>
    private static void MakeOld(Basket basket, bool pricesIncludeTax)
    {
        foreach (var line in basket.LineItems)
        {
            line.ExtendedData.Remove(Constants.ExtendedDataKeys.LinePricesIncludeTax);
        }

        basket.PricesIncludeTax = pricesIncludeTax;
        var protectedData = basket.GetProtectedExtendedData();
        protectedData[Constants.ExtendedDataKeys.PricesIncludeTaxOverride] = pricesIncludeTax.ToString();
        basket.SetProtectedExtendedData(protectedData);
    }

    private async Task MakeInvoiceOldAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        foreach (var line in await db.LineItems.Where(li => li.Order!.InvoiceId == invoiceId).ToListAsync())
        {
            line.ExtendedData = line.ExtendedData
                .Where(d => d.Key != Constants.ExtendedDataKeys.LinePricesIncludeTax)
                .ToDictionary(d => d.Key, d => d.Value);
        }

        await db.SaveChangesAsync();
    }

    private async Task<Basket> LoadBasketAsync(Guid basketId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Baskets.AsNoTracking().SingleAsync(b => b.Id == basketId);
    }

    private async Task<Invoice> LoadInvoiceAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoiceId);
    }
}
