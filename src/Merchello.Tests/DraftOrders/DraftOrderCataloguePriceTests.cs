using Merchello.Controllers;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// The catalogue has its prices in the currency of the store. In a draft order in another currency they are converted, and
/// never charged as the same number.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderCataloguePriceTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public DraftOrderCataloguePriceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
        _fixture.SetExchangeRate("USD", "GBP", 0.80m);
        _fixture.SetExchangeRate("JPY", "GBP", 0.0053m);
    }

    private IDraftOrderService Drafts => _fixture.GetService<IDraftOrderService>();

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData("USD", "GBP", 125)]
    [InlineData("USD", "gbp", 125)]
    [InlineData("USD", "USD", 100)]
    [InlineData("USD", null, 100)]
    [InlineData("JPY", "GBP", 18868)]
    [InlineData("GBP", "GBP", 100)]
    [InlineData("GBP", null, 100)]
    public async Task PriceIsInTheCurrencyItSays(string draftCurrency, string? priceCurrency, int expected)
    {
        var draft = await CreateAsync(draftCurrency);

        var saved = await Drafts.UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto => dto.LineItems.Add(Picked(100m, priceCurrency))));

        saved.Success.ShouldBeTrue(Texts(saved));
        (await ReloadAsync(draft.Id)).LineItems.Single(x => x.Name == "Picked").UnitPrice.ShouldBe(expected);

        var created = await Drafts.CreateAsync(new CreateDraftOrderDto { CurrencyCode = draftCurrency, LineItems = [Picked(100m, priceCurrency)] });
        created.Success.ShouldBeTrue(Texts(created));
        (await ReloadAsync(created.ResultObject!.Id)).LineItems.Single().UnitPrice.ShouldBe(expected);
    }

    [Theory]
    [InlineData("GBP", false, "exchange rate")]
    [InlineData("EUR", true, "EUR")]
    public async Task PriceCannotBeConverted_NothingIsSaved(string priceCurrency, bool hasRate, string expectedText)
    {
        var draft = await CreateAsync("USD");
        if (!hasRate)
        {
            _fixture.SetExchangeRateUnavailable("USD", "GBP");
        }

        var refused = await Drafts.UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto => dto.LineItems.Add(Picked(100m, priceCurrency))));
        refused.Success.ShouldBeFalse();
        Texts(refused).ShouldContain(expectedText);
        Texts(refused).ShouldContain("Picked");

        var notCreated = await Drafts.CreateAsync(new CreateDraftOrderDto { CurrencyCode = "USD", LineItems = [Picked(100m, priceCurrency)] });
        notCreated.Success.ShouldBeFalse();
        Texts(notCreated).ShouldContain(expectedText);
        await using var db = _fixture.CreateDbContext();
        (await db.DraftOrders.Include(x => x.LineItems).SingleAsync()).LineItems.Count.ShouldBe(draft.LineItems.Count);
    }

    /// <summary>A refused save leaves the stock with the draft order.</summary>
    [Fact]
    public async Task PriceCannotBeConverted_TheStockStaysHeld()
    {
        var draft = await CreateAsync("USD", dto => (dto.ReserveInventory, dto.ReserveInventoryMinutes) = (true, 10_080));
        _fixture.SetExchangeRateUnavailable("USD", "GBP");

        var refused = await Drafts.UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto =>
        {
            dto.ReserveInventory = true;
            dto.LineItems.Add(Picked(100m, "GBP"));
        }));

        refused.Success.ShouldBeFalse();
        var after = await ReloadAsync(draft.Id);
        (after.ReserveInventory, after.ReserveInventoryUntilUtc).ShouldBe((true, draft.ReserveInventoryUntilUtc));
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync()).ReservedStock.ShouldBe(3);
    }

    /// <summary>The page shows a picked price before the draft order is saved. That is the price it is saved with.</summary>
    [Theory]
    [InlineData("USD")]
    [InlineData("JPY")]
    [InlineData("GBP")]
    public async Task PageAsksForThePrices_TheyAreTheOnesThatAreSaved(string currency)
    {
        var draft = await CreateAsync(currency);
        decimal[] prices = [100m, 33.33m, 0m];

        var shown = (await Controller().ConvertPrices(draft.Id, new ConvertDraftOrderPricesDto { CurrencyCode = "GBP", Prices = [.. prices] }))
            .ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ConvertDraftOrderPricesResultDto>();

        var saved = await Drafts.UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto => dto.LineItems = prices.Select(x => Picked(x, "GBP")).ToList()));
        saved.Success.ShouldBeTrue(Texts(saved));
        shown.CurrencyCode.ShouldBe(currency);
        shown.Prices.ShouldBe((await ReloadAsync(draft.Id)).LineItems.OrderBy(x => x.SortOrder).Select(x => x.UnitPrice));
    }

    [Theory]
    [InlineData("no rate")]
    [InlineData("other currency")]
    [InlineData("unknown draft order")]
    public async Task PageAsksForThePrices_TheyCannotBeConverted(string reason)
    {
        var draft = await CreateAsync("USD");
        if (reason == "no rate")
        {
            _fixture.SetExchangeRateUnavailable("USD", "GBP");
        }

        var answer = await Controller().ConvertPrices(
            reason == "unknown draft order" ? Guid.NewGuid() : draft.Id,
            new ConvertDraftOrderPricesDto { CurrencyCode = reason == "other currency" ? "EUR" : "GBP", Prices = [100m] });

        answer.ShouldNotBeOfType<OkObjectResult>();
    }

    private DraftOrdersApiController Controller() => new(Drafts, _fixture.GetService<ICurrencyService>());

    private Task<DraftOrder> CreateAsync(string currency, Action<CreateDraftOrderDto>? change = null) =>
        _store.CreateQuoteAsync(false, false, currency, "shop rate", change: change);

    private CreateDraftOrderLineItemDto Picked(decimal price, string? currency) => new()
    {
        ProductId = _store.ProductId, WarehouseId = _store.WarehouseId, Name = "Picked", UnitPrice = price, UnitPriceCurrencyCode = currency
    };

    private async Task<DraftOrder> ReloadAsync(Guid id)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return (await Drafts.GetByIdAsync(id))!;
    }

    private static string Texts<T>(CrudResult<T> result) => string.Join("; ", result.Messages.Select(x => x.Message));
}
