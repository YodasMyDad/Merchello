using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>A quote to Germany (19 %) from a British shop (20 %) whose prices include tax.</summary>
[Collection("Integration Tests")]
public class QuoteAbroadTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, true, "shop rate", "GBP", 0, 0)]
    [InlineData(true, true, "shop rate", "GBP", 13.37, 33.33)]
    [InlineData(true, true, "typed rate", "GBP", 0, 0)]
    [InlineData(true, true, "typed rate", "EUR", 13.37, 33.33)]
    [InlineData(true, true, "shop rate", "EUR", 13.37, 33.33)]
    [InlineData(false, false, "shop rate", "GBP", 13.37, 33.33)]
    [InlineData(false, true, "shop rate", "GBP", 0, 0)]
    [InlineData(true, false, "shop rate", "GBP", 0, 0)]
    public async Task QuoteAbroad_KeepsItsTax_AndItsLinesAddUp(
        bool replacedWhenQuoted, bool replacedWhenPaid, string tax, string currency, double shipping, double discount)
    {
        fixture.ResetDatabase();
        using var store = new QuoteStore(fixture);
        var original = store.Settings.EnableCrossBorderDynamicVat;
        try
        {
            store.Settings.EnableCrossBorderDynamicVat = replacedWhenQuoted;
            var draft = await store.CreateQuoteAsync(true, true, currency, tax, QuoteStore.Address("DE"), change: dto =>
            {
                dto.ShippingAmount = (decimal)shipping;
                dto.DiscountAmount = (decimal)discount;
            });
            store.Settings.EnableCrossBorderDynamicVat = replacedWhenPaid;
            var basket = await store.OpenLinkAsync(draft);
            await store.MoveAsync(basket, QuoteStore.Address("DE"));
            var invoice = await store.PlaceOrderAsync(basket);

            (invoice.Total, invoice.Tax).ShouldBe((draft.Total, draft.Tax));
            if (shipping == 0 && discount == 0)
            {
                await using var db = fixture.CreateDbContext();
                var saved = await db.Invoices.Include(i => i.Orders!).ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoice.Id);
                var prices = ShownLinePrices.For(saved, fixture.GetService<ICurrencyService>());
                var lines = saved.Orders!.SelectMany(o => o.LineItems!).Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom).ToList();
                lines.Sum(prices.LineTotal).ShouldBe(saved.Total, 0.05m, string.Join("; ", lines.Select(li => $"{li.Sku} {li.Quantity} x {li.Amount} shown {prices.UnitPrice(li)}")));
            }
        }
        finally
        {
            store.Settings.EnableCrossBorderDynamicVat = original;
        }
    }
}
