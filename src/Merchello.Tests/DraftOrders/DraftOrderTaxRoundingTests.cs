using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// A tax provider rounds the tax of every line and authority by itself, so tax rates do not give its amounts to the cent.
/// The order still has the quoted amounts, and what is reported adds up to it.
/// </summary>
[Collection("Integration Tests")]
public class DraftOrderTaxRoundingTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly TaxProviderQuoteStore _store;

    public DraftOrderTaxRoundingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _store = new TaxProviderQuoteStore(fixture);
        _fixture.SetExchangeRate("JPY", "GBP", 0.0052m);
        _fixture.SetExchangeRate("KWD", "GBP", 2.55m);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<bool, bool, string, bool, int> Shops()
    {
        var data = new TheoryData<bool, bool, string, bool, int>();
        var random = new Random(19);
        foreach (var prices in new[] { false, true })
        foreach (var delivery in new[] { false, true })
        foreach (var currency in new[] { "GBP", "JPY", "KWD" })
        foreach (var byLink in new[] { false, true })
        foreach (var _ in Enumerable.Range(0, 3))
            data.Add(prices, delivery, currency, byLink, random.Next());
        return data;
    }

    [Theory]
    [MemberData(nameof(Shops))]
    public async Task TheOrderHasTheQuotedAmounts_AndTheReportAddsUpToIt(
        bool pricesIncludeTax, bool deliveryIncludesTax, string currency, bool byLink, int seed)
    {
        var random = new Random(seed);
        var digits = _fixture.GetService<ICurrencyService>().GetDecimalPlaces(currency);
        var scale = currency == "JPY" ? 200m : 1m;
        _store.Provider.Digits = digits;
        _store.Provider.Rates = [4m, 4.5m, 0.375m];
        decimal Amount(int max) => Math.Round(random.Next(100, max) / 100m * scale, digits);
        var draft = await _store.Quotes.CreateQuoteAsync(pricesIncludeTax, deliveryIncludesTax, currency, "shop rate", change: dto =>
        {
            dto.ShippingAmount = Amount(5000);
            dto.DiscountAmount = Amount(300);
            dto.LineItems[0].UnitPrice = Amount(30000);
            for (var i = random.Next(12); i > 0; i--)
            {
                dto.LineItems.Add(new CreateDraftOrderLineItemDto
                {
                    Name = $"Part {i}", Sku = $"PART-{i}", Quantity = random.Next(1, 9), UnitPrice = Amount(9000), LineItemType = LineItemType.Custom
                });
            }
        });

        var invoice = await OrderAsync(draft, byLink);

        (invoice.SubTotal, invoice.Discount, invoice.Tax, invoice.Total).ShouldBe((draft.SubTotal, draft.DiscountAmount, draft.Tax, draft.Total));
        invoice.Orders!.Single().ShippingCost.ShouldBe(draft.ShippingAmount);
        invoice.AdjustedSubTotal.ShouldBe(draft.SubTotal - draft.DiscountAmount);
        var reported = await _store.PayAsync(invoice);
        reported.TotalTax.ShouldBe(draft.Tax);
        (reported.SubTotal + reported.ShippingAmount + reported.TotalTax).ShouldBe(draft.Total);
        var sale = _store.Provider.Calls.Single(x => !x.Request.IsEstimate).Result;
        if (deliveryIncludesTax != pricesIncludeTax)
        {
            reported.ShippingAmount.ShouldBe(draft.ShippingAmount - (deliveryIncludesTax ? sale.ShippingTax : 0m));
        }
    }

    private async Task<Invoice> OrderAsync(DraftOrder draft, bool byLink)
    {
        if (byLink)
        {
            return await _store.LoadAsync((await _store.Quotes.PlaceOrderAsync(await _store.Quotes.OpenLinkAsync(draft))).Id);
        }

        var converted = await _store.ConvertAsync(draft);
        converted.Success.ShouldBeTrue(string.Join("; ", TaxProviderQuoteStore.Texts(converted)));
        return await _store.LoadAsync(converted.ResultObject!.Id);
    }
}
