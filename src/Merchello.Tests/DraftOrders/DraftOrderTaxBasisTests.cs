using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Whether a price includes tax belongs to the price. A draft order keeps it for each line and for the delivery charge,
/// also when the store works the other way round.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderTaxBasisTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private IDraftOrderService Drafts => fixture.GetService<IDraftOrderService>();

    public static TheoryData<bool, bool, bool, bool, bool> Orders()
    {
        var data = new TheoryData<bool, bool, bool, bool, bool>();
        foreach (var storePricesIncludeTax in new[] { true, false })
        foreach (var listPricesIncludeTax in new[] { true, false })
        foreach (var deliveryIncludesTax in new[] { true, false })
        foreach (var isExempt in new[] { true, false })
        foreach (var isStoreChangedAfterwards in new[] { true, false })
            data.Add(storePricesIncludeTax, listPricesIncludeTax, deliveryIncludesTax, isExempt, isStoreChangedAfterwards);
        return data;
    }

    /// <summary>A copy costs what the order did, and saving it without a change or making an order of it does not change that.</summary>
    [Theory]
    [MemberData(nameof(Orders))]
    public async Task CopyOfAnOrder_CostsTheSame(
        bool storePricesIncludeTax, bool listPricesIncludeTax, bool deliveryIncludesTax, bool isExempt, bool isStoreChangedAfterwards)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice: 120m, storePrice: 21m, delivery: 12m);
        store.SetShippingPricesIncludeTax(deliveryIncludesTax);
        var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, listQuantity: 2, storeQuantity: 3, delivery: 12m);
        await store.SaveAsync(basket);
        var order = await store.CheckOutAsync(basket);
        if (isStoreChangedAfterwards)
        {
            store.SetStorePricesIncludeTax(!storePricesIncludeTax);
            store.SetShippingPricesIncludeTax(!deliveryIncludesTax);
        }

        var copy = await CopyAsync(order);
        (copy.Total, copy.Tax).ShouldBe((order.Total, order.Tax));

        var saved = await SaveAsync(copy);
        (saved.Total, saved.Tax).ShouldBe((order.Total, order.Tax), "saved as the page does");

        var made = await Drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = copy.Id });
        made.Success.ShouldBeTrue(Texts(made));
        (made.ResultObject!.Total, made.ResultObject.Tax).ShouldBe((order.Total, order.Tax), "the order from the copy");
    }

    /// <summary>A trade price list without VAT in a shop with VAT, and the other way round.</summary>
    [Theory]
    [InlineData(true, false, 100)]
    [InlineData(false, true, 120)]
    public async Task CopyOfOneItem_IsNeitherCheaperNorDearer(bool storePricesIncludeTax, bool listPricesIncludeTax, int listPrice)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice, storePrice: 10m);
        var basket = await store.FillBasketAsync(store.Buyer, listQuantity: 1, storeQuantity: 0);
        await store.SaveAsync(basket);

        var copy = await CopyAsync(await store.CheckOutAsync(basket));

        (copy.Total, copy.Tax).ShouldBe((120m, 20m));
    }

    /// <summary>A saved price keeps its meaning after the store changed, while a new line has that of the store now.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoreChangesItsSetting_SavedPricesStay_AndNewLinesFollowTheStore(bool isExempt)
    {
        fixture.ResetDatabase();
        using var store = new QuoteStore(fixture);
        var draft = await store.CreateQuoteAsync(true, true, "GBP", isExempt ? "exempt" : "shop rate", change: dto =>
        {
            (dto.ShippingAmount, dto.DiscountAmount) = (12m, 0m);
            dto.LineItems.RemoveAt(1);
            (dto.LineItems[0].Quantity, dto.LineItems[0].UnitPrice) = (1, 120m);
        });
        (draft.Total, draft.Tax).ShouldBe(isExempt ? (110m, 0m) : (132m, 22m));
        store.Settings.PricesIncludeTax = false;
        store.Settings.ShippingPricesIncludeTax = false;

        var saved = await SaveAsync(draft, dto => dto.Notes = "Call before delivery");
        (saved.Total, saved.Tax).ShouldBe((draft.Total, draft.Tax));

        var extended = await SaveAsync(saved, dto => dto.LineItems.Add(new CreateDraftOrderLineItemDto
        {
            Name = "Stand", UnitPrice = 50m, TaxGroupId = store.TaxGroupId, LineItemType = LineItemType.Custom
        }));
        (extended.Total, extended.Tax).ShouldBe(isExempt ? (160m, 0m) : (192m, 32m));

        // Staff chose another delivery, so its charge is a new price
        var express = await SaveAsync(extended, dto => dto.SelectedShippingOptionId = store.ExpressId);
        (express.Total, express.Tax).ShouldBe(isExempt ? (162m, 0m) : (194.4m, 32.4m));
    }

    /// <summary>Who makes a draft order through the API can say what a price means.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PriceSaysWhetherItIncludesTax_TheStoreDoesNotMatter(bool storeIncludesTax)
    {
        fixture.ResetDatabase();
        using var store = new QuoteStore(fixture);
        var draft = await store.CreateQuoteAsync(storeIncludesTax, storeIncludesTax, "GBP", "shop rate", change: dto =>
        {
            (dto.ShippingAmount, dto.ShippingPricesIncludeTax, dto.DiscountAmount) = (10m, false, 0m);
            (dto.LineItems[0].Quantity, dto.LineItems[0].UnitPrice, dto.LineItems[0].PricesIncludeTax) = (1, 120m, true);
            (dto.LineItems[1].Quantity, dto.LineItems[1].UnitPrice, dto.LineItems[1].PricesIncludeTax) = (1, 50m, false);
        });

        (draft.Total, draft.Tax).ShouldBe((192m, 32m));

        var changed = await SaveAsync(draft, dto =>
        {
            dto.ShippingPricesIncludeTax = true;
            dto.LineItems[1].PricesIncludeTax = true;
        });
        (changed.Total, changed.Tax).ShouldBe((180m, 30m));
    }

    /// <summary>The tax provider is asked once more about a quote it gave no answer for. What the prices mean stays.</summary>
    [Fact]
    public async Task ProviderIsAskedAgain_TheDeliveryChargeKeepsItsMeaning()
    {
        using var store = new TaxProviderQuoteStore(fixture);
        store.Provider.Rates = [20m];
        store.Provider.IsDown = true;
        var draft = await store.Quotes.CreateQuoteAsync(true, true, "GBP", "shop rate", change: dto =>
        {
            (dto.ShippingAmount, dto.DiscountAmount) = (12m, 0m);
            dto.LineItems.RemoveAt(1);
            (dto.LineItems[0].Quantity, dto.LineItems[0].UnitPrice) = (1, 120m);
        });
        draft.Total.ShouldBe(132m);
        store.Provider.IsDown = false;
        store.Quotes.Settings.PricesIncludeTax = false;
        store.Quotes.Settings.ShippingPricesIncludeTax = false;

        (await store.CreateLinkAsync(draft)).Success.ShouldBeTrue();

        (await store.ReloadAsync(draft.Id)).Total.ShouldBe(132m);
    }

    private async Task<DraftOrder> CopyAsync(Invoice order)
    {
        var copied = await fixture.GetService<IOrderOpsService>().DuplicateOrderToDraftAsync(new DuplicateOrderToDraftParameters { InvoiceId = order.Id });
        copied.Success.ShouldBeTrue(Texts(copied));
        return await ReloadAsync(copied.ResultObject!.Id);
    }

    /// <summary>The page sends the ids of the lines, and does not know what their prices mean.</summary>
    private async Task<DraftOrder> SaveAsync(DraftOrder draft, Action<CreateDraftOrderDto>? change = null)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var saved = await Drafts.UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto => change?.Invoke(dto)));
        saved.Success.ShouldBeTrue(Texts(saved));
        return await ReloadAsync(draft.Id);
    }

    private async Task<DraftOrder> ReloadAsync(Guid id)
    {
        fixture.DbContext.ChangeTracker.Clear();
        return (await Drafts.GetByIdAsync(id))!;
    }

    private static string Texts<T>(CrudResult<T> result) => string.Join("; ", result.Messages.Select(x => x.Message));
}
