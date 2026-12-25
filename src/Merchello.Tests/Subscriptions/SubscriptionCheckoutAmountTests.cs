using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Services;
using Merchello.Core.Data;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// The renewal amount in checkout is the amount the order is subscribed at, for every kind of price in the basket.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionCheckoutAmountTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task CheckoutShowsWhatTheOrderRenewsAt(bool storePricesIncludeTax, bool listPricesIncludeTax, bool isTaxExempt)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storePricesIncludeTax, listPricesIncludeTax, listPrice: 12.35m, storePrice: 7.77m, delivery: 5m);
        await ShouldAgreeAsync(store, isTaxExempt, "GBP");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckoutShowsWhatTheOrderRenewsAt_InAnotherCurrency(bool pricesIncludeTax)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", pricesIncludeTax, pricesIncludeTax, listPrice: 12.35m, storePrice: 7.77m, delivery: 5m);
        fixture.SetExchangeRate("EUR", "GBP", 0.83m);
        fixture.SetExchangeRate("GBP", "EUR", 1m / 0.83m);
        try
        {
            await ShouldAgreeAsync(store, isTaxExempt: false, "EUR");
        }
        finally
        {
            fixture.SetExchangeRate("EUR", "GBP", 1m);
            fixture.SetExchangeRate("GBP", "EUR", 1m);
        }
    }

    [Fact]
    public async Task CheckoutShowsPriceAndDelivery()
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", storePricesIncludeTax: false, listPricesIncludeTax: false, listPrice: 10m, storePrice: 10m, delivery: 5m);

        var shown = await ShouldAgreeAsync(store, isTaxExempt: false, "GBP");

        shown[store.ListProduct.Id].ShouldBe(30m); // 2 x 10.00 and 5.00 delivery, with 20% tax
        shown[store.StoreProduct.Id].ShouldBe(16.5m); // 10.00 with 5% tax, 5.00 delivery with 20%
    }

    private async Task<Dictionary<Guid, decimal>> ShouldAgreeAsync(MixedTaxBasisStore store, bool isTaxExempt, string currency)
    {
        await using (var setup = fixture.CreateDbContext())
        {
            foreach (var root in await setup.RootProducts.ToListAsync())
            {
                root.IsSubscriptionProduct = true;
            }

            await setup.SaveChangesAsync();
        }

        fixture.DbContext.ChangeTracker.Clear();
        var basket = await store.FillBasketAsync(isTaxExempt ? store.ExemptBuyer : store.Buyer, 2, 1, delivery: 5m, currency: currency);
        foreach (var line in basket.LineItems.Where(li => li.LineItemType == LineItemType.Product))
        {
            line.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
            line.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
        }

        await store.SaveAsync(basket);
        var quotes = CreateQuotes();
        var sessions = new Mock<ICheckoutSessionService>();
        sessions.Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>())).ReturnsAsync(store.CreateSession(basket));
        var checkout = await new CheckoutDtoMapper(
            fixture.GetService<IStorefrontContextService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IOptions<MerchelloSettings>>(),
            checkoutService: fixture.GetService<ICheckoutService>(),
            checkoutSessionService: sessions.Object,
            renewalQuoteService: quotes).MapBasketToDtoAsync(
                basket,
                new StorefrontDisplayContext(currency, "£", 2, 1m, "GBP", true, "GB", null, true, 20m, ShippingTaxMode.FixedRate));

        var invoice = await store.CheckOutAsync(basket);
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.Include(i => i.Orders!).ThenInclude(o => o.LineItems).AsSplitQuery().SingleAsync(i => i.Id == invoice.Id);
        await quotes.RecordOnInvoiceAsync(saved);
        var shown = new Dictionary<Guid, decimal>();
        foreach (var order in saved.Orders!)
        {
            foreach (var line in order.LineItems!.Where(li => li.LineItemType == LineItemType.Product))
            {
                var renewal = await quotes.QuoteLineAsync(saved, order, line);
                var row = checkout.LineItems.Single(li => li.ProductId == line.ProductId);
                renewal.CurrencyCode.ShouldBe(currency);
                renewal.Shipping!.Amount.ShouldBeGreaterThan(0m);
                row.RenewalTotal.ShouldBe(renewal.RenewalTotal, line.Name);
                shown[line.ProductId!.Value] = renewal.RenewalTotal;
            }
        }

        shown.Count.ShouldBe(2);
        return shown;
    }

    private SubscriptionRenewalQuoteService CreateQuotes()
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings { Merchello = fixture.GetService<IOptions<MerchelloSettings>>().Value });
        var currencies = fixture.GetService<ICurrencyService>();
        return new SubscriptionRenewalQuoteService(
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            currencies,
            fixture.GetService<IShippingCostResolver>(),
            fixture.GetService<ITaxService>(),
            fixture.GetService<ITaxProviderManager>(),
            new TaxCalculationService(currencies),
            settings.Object,
            fixture.GetService<IExchangeRateCache>());
    }
}
