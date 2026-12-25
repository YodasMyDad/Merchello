using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// The tax provider takes long. Others can still use the draft order meanwhile, so a change in between must not get into an
/// order or a link with the tax of the old quote.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderSlowTaxProviderTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly TaxProviderQuoteStore _store;

    public DraftOrderSlowTaxProviderTests(ServiceTestFixture fixture) => _store = new TaxProviderQuoteStore(fixture);

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData("save")]
    [InlineData("link")]
    [InlineData("convert")]
    public async Task ProviderIsAsked_TheDraftOrderIsNotLocked(string action)
    {
        var draft = await EstimatedAsync();
        List<bool> free = [];
        _store.Provider.OnAsk = async () => free.Add(await IsFreeAsync(draft.Id));

        switch (action)
        {
            case "save": await _store.SaveAsync(draft); break;
            case "link": (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue(); break;
            default: (await _store.ConvertAsync(draft)).Success.ShouldBeTrue(); break;
        }

        free.ShouldNotBeEmpty();
        free.ShouldAllBe(x => x);
    }

    [Fact]
    public async Task ChangedWhileTheProviderIsAsked_NoOrderIsMadeOfTheOldQuote()
    {
        var draft = await CreateAsync();
        _store.Provider.OnAsk = () => SaveElsewhereAsync(draft, dto => dto.LineItems[0].Quantity = 2);

        var refused = await _store.ConvertAsync(draft);

        refused.Success.ShouldBeFalse();
        TaxProviderQuoteStore.Texts(refused).ShouldHaveSingleItem().ShouldContain("was changed while the order was made");
        (await _store.CountInvoicesAsync()).ShouldBe(0);
        var changed = await _store.ReloadAsync(draft.Id);
        var converted = await _store.ConvertAsync(changed);
        converted.Success.ShouldBeTrue();
        converted.ResultObject!.Total.ShouldBe(changed.Total);
    }

    /// <summary>A provider can tax by postcode, so its answer for the old one does not count for the new one.</summary>
    [Theory]
    [InlineData("link", true)]
    [InlineData("convert", true)]
    [InlineData("convert", false)]
    public async Task PostcodeChangesWhileTheProviderIsAsked_TheOldAnswerIsNotUsed(string action, bool isEstimated)
    {
        var draft = isEstimated ? await EstimatedAsync() : await CreateAsync();
        _store.Provider.OnAsk = async () =>
        {
            _store.Provider.IsDown = isEstimated;
            await SaveElsewhereAsync(draft, dto => dto.ShippingAddress!.PostalCode = "ZZ9 9ZZ");
            _store.Provider.IsDown = false;
        };

        var messages = action == "link"
            ? TaxProviderQuoteStore.Texts(await _store.CreateLinkAsync(draft))
            : TaxProviderQuoteStore.Texts(await _store.ConvertAsync(draft));

        messages.ShouldHaveSingleItem().ShouldContain("was changed while");
        (await _store.CountInvoicesAsync()).ShouldBe(0);
        var after = await _store.ReloadAsync(draft.Id);
        (after.ShippingAddress.PostalCode, after.PaymentLinkToken).ShouldBe(("ZZ9 9ZZ", null));
    }

    /// <summary>Two people press the button. Both ask the provider, and one order is made.</summary>
    [Fact]
    public async Task ConvertedWhileTheProviderIsAsked_ThereIsOneOrder()
    {
        var draft = await CreateAsync();
        Guid? first = null;
        _store.Provider.OnAsk = async () =>
        {
            _store.Provider.OnAsk = null;
            first = (await _store.ConvertAsync(draft)).ResultObject!.Id;
        };

        var second = await _store.ConvertAsync(draft);

        first.ShouldNotBeNull();
        second.ResultObject!.Id.ShouldBe(first.Value);
        (await _store.CountInvoicesAsync()).ShouldBe(1);
    }

    /// <summary>Staff did not know about the order when they pressed the button, so they may not cancel it.</summary>
    [Fact]
    public async Task BuyerOrdersWhileTheProviderIsAsked_TheOrderStays()
    {
        var draft = await CreateAsync();
        var basket = await _store.Quotes.OpenLinkAsync(draft);
        Guid? orderedId = null;
        _store.Provider.OnAsk = async () =>
        {
            _store.Provider.OnAsk = null;
            orderedId = (await _store.Quotes.PlaceOrderAsync(basket)).Id;
        };

        var refused = await _store.ConvertAsync(draft);

        orderedId.ShouldNotBeNull();
        refused.Success.ShouldBeFalse();
        TaxProviderQuoteStore.Texts(refused).ShouldHaveSingleItem().ShouldContain("has just gone to pay");
        (await _store.CountInvoicesAsync()).ShouldBe(1);
        (await _store.ReloadAsync(draft.Id)).ConvertedInvoiceId.ShouldBe(orderedId);
    }

    /// <summary>The last save wins, with the tax of what it saves.</summary>
    [Fact]
    public async Task SavedWhileTheProviderIsAsked_TheLastSaveIsWhole()
    {
        var draft = await CreateAsync();
        _store.Provider.OnAsk = () => SaveElsewhereAsync(draft, dto => (dto.LineItems[1].TaxRate, dto.LineItems[1].IsManualTaxRateOverride) = (3m, true));

        var (after, _) = await _store.SaveAsync(draft, dto => dto.LineItems[0].Quantity = 1);

        var lines = after.LineItems.OrderBy(x => x.SortOrder).ToList();
        lines.Select(x => (x.Quantity, x.TaxRate)).ShouldBe([(1, 8.25m), (7, 3m)], "the typed rate of the other save is kept, as after any save");
        after.Total.ShouldBe(after.SubTotal - after.DiscountAmount + after.ShippingAmount + after.Tax);
    }

    private Task<DraftOrder> CreateAsync() => _store.Quotes.CreateQuoteAsync(false, false, "GBP", "shop rate");

    private async Task<DraftOrder> EstimatedAsync()
    {
        _store.Provider.IsDown = true;
        var draft = await CreateAsync();
        _store.Provider.IsDown = false;
        return draft;
    }

    private async Task SaveElsewhereAsync(DraftOrder draft, Action<CreateDraftOrderDto> change)
    {
        _store.Provider.OnAsk = null;
        await _store.SaveAsync(draft, change);
    }

    /// <summary>Whether another request gets the lock of the draft order now.</summary>
    private static async Task<bool> IsFreeAsync(Guid draftOrderId)
    {
        Task<bool> other;
        using (ExecutionContext.SuppressFlow())
        {
            other = Task.Run(() => DraftOrderLocks.ExecuteLockedAsync(draftOrderId, () => Task.FromResult(true)));
        }

        return await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5))) == other;
    }
}
