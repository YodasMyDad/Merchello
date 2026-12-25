using Merchello.Core.DraftOrders.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A line that staff type themselves is taxed at the rate of its tax group, as on an order. When it is marked as taxable
/// and nothing says at what rate, staff are told.
/// </summary>
[Collection("Integration Tests")]
public class DraftLineWithoutTaxGroupTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly TaxProviderQuoteStore _store;

    public DraftLineWithoutTaxGroupTests(ServiceTestFixture fixture)
    {
        _store = new TaxProviderQuoteStore(fixture);
        _store.UseProvider(false);
    }

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task TaxableLineWithoutTaxGroup_StaffAreTold_UntilTheyChooseOne()
    {
        var draft = await CreateAsync();

        (draft, var warnings) = await _store.SaveAsync(draft);
        warnings.ShouldHaveSingleItem().ShouldContain("No tax was added for 'Stand'");
        GetStandRate(draft).ShouldBe(0m);
        var link = await _store.CreateLinkAsync(draft);
        link.ResultObject.ShouldNotBeNull().Warnings.ShouldHaveSingleItem().ShouldContain("'Stand'");
        (await _store.ReloadAsync(draft.Id)).Total.ShouldBe(draft.Total);

        (draft, warnings) = await _store.SaveAsync(draft, dto => dto.LineItems[1].TaxGroupId = _store.Quotes.TaxGroupId);
        warnings.ShouldBeEmpty();
        GetStandRate(draft).ShouldBe(20m);
        (await _store.CreateLinkAsync(draft)).ResultObject.ShouldNotBeNull().Warnings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not taxable")]
    [InlineData("typed 0%")]
    [InlineData("exempt buyer")]
    [InlineData("answer of the tax provider")]
    [InlineData("free line")]
    public async Task ZeroTaxIsMeant_NothingIsSaid(string reason)
    {
        var draft = await CreateAsync();
        if (reason == "answer of the tax provider")
        {
            _store.UseProvider(true);
            _store.Provider.Rates = [0m];
        }

        (draft, var warnings) = await _store.SaveAsync(draft, dto =>
        {
            var stand = dto.LineItems[1];
            stand.IsTaxable = reason != "not taxable";
            dto.TaxExempt = reason == "exempt buyer";
            if (reason == "typed 0%")
            {
                (stand.TaxRate, stand.IsManualTaxRateOverride) = (0m, true);
            }

            if (reason == "free line")
            {
                stand.UnitPrice = 0m;
            }
        });

        GetStandRate(draft).ShouldBe(0m);
        warnings.ShouldBeEmpty();
    }

    private Task<DraftOrder> CreateAsync() => _store.Quotes.CreateQuoteAsync(
        pricesIncludeTax: false,
        shippingIncludesTax: false,
        "GBP",
        "shop rate",
        change: dto => dto.LineItems[1].TaxGroupId = null);

    private static decimal GetStandRate(DraftOrder draft) => draft.LineItems.Single(line => line.Name == "Stand").TaxRate;
}
