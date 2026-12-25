using Merchello.Core;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Extensions;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// The tax provider gives no answer. Staff can go on with the tax rates of the store, and are told. Without any rate
/// nobody can promise a price.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderTaxEstimateTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string NoAnswer = "The tax provider gave no answer";
    private readonly TaxProviderQuoteStore _store;

    public DraftOrderTaxEstimateTests(ServiceTestFixture fixture) => _store = new TaxProviderQuoteStore(fixture);

    public void Dispose() => _store.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_Works_AndStaffAreTold_UntilTheProviderAnswers(bool hasRates)
    {
        var draft = await CreateAsync();
        draft.GetTaxEstimate().ShouldBeNull();
        await SetRatesAsync(hasRates);
        _store.Provider.IsDown = true;

        (draft, var warnings) = await _store.SaveAsync(draft);

        draft.Tax.ShouldBe(hasRates ? 223.99m : 0m);
        var estimate = draft.GetTaxEstimate().ShouldNotBeNull();
        estimate.Rates.ShouldBe(hasRates ? "Machine 20%, Stand 20%, delivery 20%" : null);
        warnings.ShouldBe([estimate.Message]);
        warnings[0].ShouldContain(NoAnswer);
        warnings[0].ShouldContain(hasRates ? estimate.Rates! : "is not known yet");
        draft.Notes.ShouldBeNull("the customer can read the notes");

        _store.Provider.IsDown = false;
        (draft, warnings) = await _store.SaveAsync(draft);
        warnings.ShouldBeEmpty();
        draft.GetTaxEstimate().ShouldBeNull();
        draft.LineItems.ShouldAllBe(x => x.TaxRate == 8.25m);
    }

    [Theory]
    [InlineData("link", true)]
    [InlineData("link", false)]
    [InlineData("convert", true)]
    [InlineData("convert", false)]
    public async Task ProviderWorksAgain_ItIsAskedBeforeThePriceIsPromised(string action, bool hasRates)
    {
        var draft = await SaveWhileDownAsync(hasRates);
        _store.Provider.IsDown = false;

        var (success, messages) = await ActAsync(action, draft);

        success.ShouldBeTrue(string.Join("; ", messages));
        var after = await _store.ReloadAsync(draft.Id);
        after.LineItems.ShouldAllBe(x => x.TaxRate == 8.25m);
        after.Tax.ShouldBe(_store.Provider.Calls[^1].Result.TotalTax);
        after.GetTaxEstimate().ShouldBeNull();
        messages.ShouldHaveSingleItem().ShouldContain($"£{after.Total:N2} instead of £{draft.Total:N2}");
        if (action == "convert")
        {
            var invoice = await _store.LoadAsync(after.ConvertedInvoiceId!.Value);
            (invoice.Tax, invoice.Total).ShouldBe((after.Tax, after.Total));
            _store.Provider.Calls.Count(x => !x.Request.IsEstimate).ShouldBe(1);
        }
    }

    [Theory]
    [InlineData("link")]
    [InlineData("convert")]
    public async Task ProviderStillGivesNoAnswer_TheRatesOfTheStoreAreUsed_AndStaffAreTold(string action)
    {
        var draft = await SaveWhileDownAsync(hasRates: true);

        var (success, messages) = await ActAsync(action, draft);

        success.ShouldBeTrue(string.Join("; ", messages));
        var told = messages.ShouldHaveSingleItem();
        told.ShouldContain(NoAnswer);
        told.ShouldContain("Machine 20%, Stand 20%, delivery 20%");
        var after = await _store.ReloadAsync(draft.Id);
        (after.Tax, after.Total).ShouldBe((draft.Tax, draft.Total));
        if (action == "convert")
        {
            var invoice = await _store.LoadAsync(after.ConvertedInvoiceId!.Value);
            (invoice.Tax, invoice.Total).ShouldBe((draft.Tax, draft.Total));
            var note = invoice.Notes.Single(x => x.Description!.Contains(NoAnswer));
            (note.Description, note.VisibleToCustomer).ShouldBe((told, false));
            invoice.ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.TaxProviderTransactionId);
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias].UnwrapJsonElement()!.ToString().ShouldBe(_store.Provider.Metadata.Alias);
        }
    }

    [Theory]
    [InlineData("link")]
    [InlineData("convert")]
    public async Task NoRateAtAll_NobodyPromisesThePrice(string action)
    {
        var draft = await SaveWhileDownAsync(hasRates: false);

        var (success, messages) = await ActAsync(action, draft);

        success.ShouldBeFalse();
        messages.ShouldHaveSingleItem().ShouldContain("your store has no tax rate for these items");
        (await _store.CountInvoicesAsync()).ShouldBe(0);
        var after = await _store.ReloadAsync(draft.Id);
        (after.Status, after.PaymentLinkToken).ShouldBe((DraftOrderStatus.Open, null));

        // Staff do what the message says
        await _store.Quotes.ChangeShopTaxAsync(10m, ShippingTaxConfigurationResult.NotTaxed());
        (success, messages) = await ActAsync(action, draft);
        success.ShouldBeTrue(string.Join("; ", messages));
        (await _store.ReloadAsync(draft.Id)).Tax.ShouldBe(110.66m);
    }

    /// <summary>
    /// The provider taxed the quote before, and the store has no rates of its own. The earlier rate of one item does not make
    /// the others free of tax.
    /// </summary>
    [Fact]
    public async Task OnlyAnEarlierAnswerOfTheProviderIsKnown_NobodyPromisesThePrice()
    {
        var draft = await _store.Quotes.CreateQuoteAsync(false, false, "GBP", "shop rate", change: dto => dto.LineItems[1].TaxGroupId = null);
        await SetRatesAsync(false);
        _store.Provider.IsDown = true;
        (draft, _) = await _store.SaveAsync(draft);
        draft.LineItems.OrderBy(x => x.SortOrder).Select(x => x.TaxRate).ShouldBe([0m, 8.25m]);

        (await _store.CreateLinkAsync(draft)).Success.ShouldBeFalse();
        (await _store.ConvertAsync(draft)).Success.ShouldBeFalse();

        (draft, _) = await _store.SaveAsync(draft, dto => dto.LineItems.RemoveAt(0));
        (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue("the provider gave the rate of every item");
    }

    /// <summary>A rate of 0% that somebody typed, or that the store has for the country, is a rate.</summary>
    [Theory]
    [InlineData("typed")]
    [InlineData("country")]
    [InlineData("not taxable")]
    [InlineData("exempt")]
    public async Task RateOfZeroThatIsKnown_IsUsed(string why)
    {
        _store.Provider.IsDown = true;
        var draft = await _store.Quotes.CreateQuoteAsync(
            false, false, "GBP", why == "exempt" ? why : "shop rate", why == "country" ? QuoteStore.Address("NO") : null, change: dto =>
            {
                foreach (var line in dto.LineItems)
                {
                    line.TaxGroupId = why == "typed" ? null : line.TaxGroupId;
                    line.TaxRate = why == "typed" ? 0m : null;
                    line.IsManualTaxRateOverride = why == "typed";
                    line.IsTaxable = why != "not taxable";
                }
            });

        (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue();

        draft.LineItems.ShouldAllBe(x => x.TaxRate == 0m);
    }

    /// <summary>A buyer already has the total, so it is the price of the order, also by the other way.</summary>
    [Fact]
    public async Task LinkWasSentWithTheRatesOfTheStore_TheOrderHasThatPrice()
    {
        var draft = await SaveWhileDownAsync(hasRates: true);
        (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue();
        _store.Provider.IsDown = false;

        var converted = await _store.ConvertAsync(draft);

        converted.Success.ShouldBeTrue();
        (converted.ResultObject!.Tax, converted.ResultObject.Total).ShouldBe((draft.Tax, draft.Total));
        converted.ResultObject.Notes.Count(x => x.Description!.Contains("works out")).ShouldBe(1);
    }

    [Fact]
    public async Task LinkWasSent_AndNowNobodyKnowsTheTax_TheLinkIsWithdrawn()
    {
        var draft = await CreateAsync();
        (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue();
        await SetRatesAsync(false);
        _store.Provider.IsDown = true;

        (draft, var warnings) = await _store.SaveAsync(await _store.ReloadAsync(draft.Id));

        (draft.Status, draft.PaymentLinkToken, draft.PaymentLinkUrl, draft.PaymentLinkExpiresAtUtc).ShouldBe((DraftOrderStatus.Open, null, null, null));
        warnings.Count.ShouldBe(2);
        warnings[1].ShouldContain("payment link was withdrawn");
    }

    /// <summary>Staff were paid the total they saw, so no order is made with another one.</summary>
    [Fact]
    public async Task MarkedAsPaid_AndTheTotalChanges_StaffLookFirst()
    {
        var draft = await SaveWhileDownAsync(hasRates: true);
        _store.Provider.IsDown = false;

        var refused = await _store.ConvertAsync(draft, markAsPaid: true);

        refused.Success.ShouldBeFalse();
        TaxProviderQuoteStore.Texts(refused).ShouldHaveSingleItem().ShouldContain("Check the new total");
        (await _store.CountInvoicesAsync()).ShouldBe(0);
        var after = await _store.ReloadAsync(draft.Id);
        after.Total.ShouldNotBe(draft.Total);
        var converted = await _store.ConvertAsync(after, markAsPaid: true);
        converted.Success.ShouldBeTrue();
        (await _store.LoadAsync(converted.ResultObject!.Id)).Payments!.Single().Amount.ShouldBe(after.Total);
    }

    /// <summary>The quote has the tax of the provider. When that does not hear about the order, the order is still made.</summary>
    [Fact]
    public async Task ProviderAnsweredTheQuote_ButNotTheOrder_TheOrderHasTheQuotedTax_AndStaffAreTold()
    {
        var draft = await CreateAsync();
        _store.Provider.IsDown = true;

        var converted = await _store.ConvertAsync(draft);

        converted.Success.ShouldBeTrue();
        TaxProviderQuoteStore.Texts(converted).ShouldHaveSingleItem().ShouldContain("add it there when it is not");
        (converted.ResultObject!.Tax, converted.ResultObject.Total).ShouldBe((draft.Tax, draft.Total));
        converted.ResultObject.Notes.Count(x => x.Description!.Contains(NoAnswer)).ShouldBe(1);
    }

    /// <summary>With prices that include tax the total stays. The unpaid order still has the old tax, so it ends.</summary>
    [Fact]
    public async Task OnlyTheTaxChanges_TheUnpaidOrderWithTheOldTaxEnds()
    {
        _store.Provider.IsDown = true;
        var draft = await _store.Quotes.CreateQuoteAsync(true, true, "GBP", "shop rate");
        var basket = await _store.Quotes.OpenLinkAsync(draft);
        _store.Provider.IsDown = false;
        var orderedId = (await _store.Quotes.PlaceOrderAsync(basket)).Id;

        (await _store.CreateLinkAsync(draft)).Success.ShouldBeTrue();

        var after = await _store.ReloadAsync(draft.Id);
        after.Total.ShouldBe(draft.Total);
        after.Tax.ShouldNotBe(draft.Tax);
        after.ConvertedInvoiceId.ShouldBeNull();
        (await _store.LoadAsync(orderedId)).IsCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task StoreWithoutProvider_SeesNoChange()
    {
        _store.UseProvider(false);
        var draft = await CreateAsync();
        await SetRatesAsync(false);

        (draft, var warnings) = await _store.SaveAsync(draft);

        (draft.Tax, draft.GetTaxEstimate()).ShouldBe((0m, null));
        warnings.ShouldBeEmpty();
        var link = await _store.CreateLinkAsync(draft);
        (link.Success, link.Messages.Count, link.ResultObject!.Warnings.Count).ShouldBe((true, 0, 0));
        var converted = await _store.ConvertAsync(draft);
        (converted.Success, converted.Messages.Count).ShouldBe((true, 0));
    }

    private Task<DraftOrder> CreateAsync() => _store.Quotes.CreateQuoteAsync(false, false, "GBP", "shop rate");

    private async Task<DraftOrder> SaveWhileDownAsync(bool hasRates)
    {
        var draft = await CreateAsync();
        await SetRatesAsync(hasRates);
        _store.Provider.IsDown = true;
        return (await _store.SaveAsync(draft)).Draft;
    }

    private Task SetRatesAsync(bool hasRates) =>
        hasRates ? Task.CompletedTask : _store.Quotes.ChangeShopTaxAsync(0m, ShippingTaxConfigurationResult.NotTaxed());

    private async Task<(bool Success, List<string> Messages)> ActAsync(string action, DraftOrder draft)
    {
        if (action == "convert")
        {
            var converted = await _store.ConvertAsync(draft);
            return (converted.Success, TaxProviderQuoteStore.Texts(converted));
        }

        var link = await _store.CreateLinkAsync(draft);
        if (link.Success)
        {
            link.ResultObject!.Warnings.ShouldBe(TaxProviderQuoteStore.Texts(link));
        }

        return (link.Success, TaxProviderQuoteStore.Texts(link));
    }
}
