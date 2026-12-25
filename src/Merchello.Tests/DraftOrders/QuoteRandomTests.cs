using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Random quotes in random stores that go to random places. What checkout shows is what the invoice charges, and at the
/// quoted destination that is the quote.
/// </summary>
[Collection("Integration Tests")]
public class QuoteRandomTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;
    private readonly (OrderRoundingMode Rounding, bool DynamicVat) _original;

    public QuoteRandomTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
        _original = (_store.Settings.OrderRoundingMode, _store.Settings.EnableCrossBorderDynamicVat);
        _fixture.SetExchangeRate("JPY", "GBP", 0.00523m);
    }

    public static TheoryData<int> Seeds() => [.. Enumerable.Range(1, 150)];

    public void Dispose()
    {
        (_store.Settings.OrderRoundingMode, _store.Settings.EnableCrossBorderDynamicVat) = _original;
        _store.Dispose();
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task RandomQuote_IsShownAndChargedToThePenny(int seed)
    {
        var random = new Random(seed * 104729);
        var pricesIncludeTax = random.Next(2) == 0;
        var shippingIncludesTax = random.Next(2) == 0;
        var currency = new[] { "GBP", "EUR", "JPY" }[random.Next(3)];
        var tax = new[] { "shop rate", "typed rate", "exempt" }[random.Next(3)];
        var roundings = Enum.GetValues<OrderRoundingMode>();
        _store.Settings.OrderRoundingMode = roundings[random.Next(roundings.Length)];
        _store.Settings.EnableCrossBorderDynamicVat = random.Next(3) == 0;
        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, shippingIncludesTax, currency, tax, change: dto => Randomize(dto, random));
        var isShopTaxChanged = random.Next(3) == 0;
        if (isShopTaxChanged)
        {
            await _store.ChangeShopTaxAsync(random.Next(0, 30), ShippingTaxConfigurationResult.FixedRate(random.Next(0, 30)));
        }

        var paymentMethod = random.Next(3) == 0 ? QuoteStore.PaymentMethod : null;
        if (paymentMethod != null)
        {
            _store.SetPaymentFee(random.Next(2) == 0 ? PaymentFeeType.FixedAmount : PaymentFeeType.Percentage, random.Next(1, 500) / 100m);
        }

        var basket = await _store.OpenLinkAsync(draft);
        if (random.Next(3) == 0 && currency != "GBP")
        {
            _fixture.SetExchangeRate(currency, "GBP", currency == "EUR" ? 0.9111m : 0.00611m);
        }

        var destinations = new[] { ("GB", ""), ("DE", ""), ("NO", ""), ("GB", "NIR"), ("US", "CA") };
        var destination = destinations[0];
        foreach (var _ in Enumerable.Range(0, random.Next(1, 4)))
        {
            destination = destinations[random.Next(destinations.Length)];
            await _store.MoveAsync(basket, QuoteStore.Address(destination.Item1, destination.Item2), paymentMethod);
        }

        var shown = QuotedBasket.GetTerms(basket)!.Payable!;
        var invoice = await _store.PlaceOrderAsync(basket, paymentMethod);

        var what = $"prices with tax {pricesIncludeTax}, delivery with tax {shippingIncludesTax}, {currency}, {tax}, " +
                   $"{_store.Settings.OrderRoundingMode}, dynamic VAT {_store.Settings.EnableCrossBorderDynamicVat}, shop tax changed {isShopTaxChanged}, " +
                   $"fee {paymentMethod != null}, to {destination}, quoted {draft.Total}/{draft.Tax}, shown {shown}, charged {invoice.Total}/{invoice.Tax}";
        (invoice.Total, invoice.Tax).ShouldBe((shown.Total, shown.Tax), what);
        invoice.Discount.ShouldBe(draft.DiscountAmount, what);
        var context = new StorefrontDisplayContext(currency, currency, currency == "JPY" ? 0 : 2, 3.33m, "GBP", random.Next(2) == 0, destination.Item1, null)
        {
            CatalogPricesIncludeTax = pricesIncludeTax, ShippingPricesIncludeTax = shippingIncludesTax
        };
        basket.GetDisplayAmounts(context, _fixture.GetService<ICurrencyService>()).Total.ShouldBe(invoice.Total, what);
        if (destination == ("GB", "") || tax == "exempt")
        {
            (invoice.Total - (invoice.PaymentFee ?? 0m) - shown.PaymentFeeTax, invoice.Tax - shown.PaymentFeeTax).ShouldBe((draft.Total, draft.Tax), what);
        }

        if (currency != "GBP")
        {
            var toStore = invoice.PricingExchangeRate.ShouldNotBeNull();
            var currencies = _fixture.GetService<ICurrencyService>();
            invoice.TotalInStoreCurrency.ShouldBe(currencies.Round(invoice.Total * toStore, "GBP"), what);
            invoice.TaxInStoreCurrency.ShouldBe(currencies.Round(invoice.Tax * toStore, "GBP"), what);
            basket.Total.ShouldBe(invoice.TotalInStoreCurrency!.Value, 0.01m, what);
        }

        var report = await _fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = DateTime.UtcNow.AddDays(-1), EndDate = DateTime.UtcNow.AddDays(1)
        });
        report.TotalTaxCollected.ShouldBe(invoice.TaxInStoreCurrency ?? invoice.Tax, what);
        report.Items.Sum(x => x.TaxCollected).ShouldBe(invoice.TaxInStoreCurrency ?? invoice.Tax, what);
    }

    private void Randomize(CreateDraftOrderDto dto, Random random)
    {
        var isYen = dto.CurrencyCode == "JPY";
        dto.ShippingAmount = Price(30m);
        dto.DiscountAmount = random.Next(3) == 0 ? 0m : Price(20m);
        var machine = dto.LineItems[0];
        machine.Quantity = random.Next(1, 9);
        machine.UnitPrice = Price(400m) + 20m;
        machine.TaxRate = machine.IsManualTaxRateOverride ? RandomRate() : null;
        dto.LineItems =
        [
            machine,
            .. Enumerable.Range(0, random.Next(0, 4)).Select(i => new CreateDraftOrderLineItemDto
            {
                WarehouseId = _store.WarehouseId,
                Sku = $"STAND-{i}",
                Name = $"Stand {i}",
                Quantity = random.Next(1, 9),
                UnitPrice = Price(60m) + 5m,
                IsTaxable = random.Next(5) != 0,
                TaxGroupId = random.Next(3) switch { 0 => _store.TaxGroupId, 1 => _store.ReducedTaxGroupId, _ => null },
                TaxRate = machine.IsManualTaxRateOverride ? RandomRate() : null,
                IsManualTaxRateOverride = machine.IsManualTaxRateOverride,
                LineItemType = LineItemType.Custom
            })
        ];

        decimal Price(decimal max) => Math.Round((decimal)random.NextDouble() * max, isYen ? 0 : 2) * (isYen ? 100 : 1);

        decimal RandomRate() => random.Next(0, 300) / 10m;
    }
}
