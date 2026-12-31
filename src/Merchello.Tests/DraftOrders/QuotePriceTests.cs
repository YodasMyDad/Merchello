using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// What a quote costs, from the draft order to its paid invoice: in a store with prices with or without tax, in the
/// store's currency or another, and for the address it was made for or another.
/// </summary>
[Collection("Integration Tests")]
public class QuotePriceTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public QuotePriceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    public static TheoryData<bool, bool, string, string> Quotes()
    {
        var quotes = new TheoryData<bool, bool, string, string>();
        foreach (var (pricesIncludeTax, shippingIncludesTax) in new[] { (false, false), (true, true), (true, false), (false, true) })
        {
            foreach (var currency in new[] { "GBP", "EUR" })
            {
                foreach (var tax in new[] { "shop rate", "typed rate", "exempt" })
                {
                    quotes.Add(pricesIncludeTax, shippingIncludesTax, currency, tax);
                }
            }
        }

        return quotes;
    }

    [Theory]
    [MemberData(nameof(Quotes))]
    public async Task DeliveredWhereItWasQuotedFor_CostsTheQuote_AfterEveryTaxRateChanged(
        bool pricesIncludeTax, bool shippingIncludesTax, string currency, string tax)
    {
        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, shippingIncludesTax, currency, tax);
        await _store.ChangeShopTaxAsync(rate: 25m, ShippingTaxConfigurationResult.FixedRate(25m));

        var basket = await _store.OpenLinkAsync(draft);
        await _store.MoveAsync(basket, QuoteStore.Address("GB", street: "9 Other Road"));
        var invoice = await _store.PlaceOrderAsync(basket);

        AmountsShown(basket, currency).ShouldBe((draft.Total, draft.Tax, draft.ShippingAmount));
        AmountsCharged(invoice).ShouldBe((draft.Total, draft.Tax, draft.ShippingAmount));
        invoice.Discount.ShouldBe(draft.DiscountAmount);
        StoreAmountsShouldFollow(invoice);
        await TaxReportShouldFollowAsync(invoice);
        invoice.Orders!.SelectMany(x => x.LineItems!).Where(x => x.LineItemType == LineItemType.Product)
            .ShouldAllBe(x => x.TaxRate == (tax == "shop rate" ? 20m : tax == "exempt" ? 0m : 7.5m));
        invoice.Notes.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Quotes))]
    public async Task DeliveredToAnotherCountry_IsTaxedThere_ShownAsCharged_AndGoesBackToTheQuote(
        bool pricesIncludeTax, bool shippingIncludesTax, string currency, string tax)
    {
        var draft = await _store.CreateQuoteAsync(pricesIncludeTax, shippingIncludesTax, currency, tax);
        var basket = await _store.OpenLinkAsync(draft);

        await _store.MoveAsync(basket, QuoteStore.Address("DE"));
        var abroad = AmountsShown(basket, currency);
        var invoice = await _store.PlaceOrderAsync(basket);

        AmountsCharged(invoice).ShouldBe(abroad);
        invoice.Discount.ShouldBe(draft.DiscountAmount);
        StoreAmountsShouldFollow(invoice);
        await TaxReportShouldFollowAsync(invoice);
        if (tax == "exempt")
        {
            abroad.ShouldBe((draft.Total, 0m, draft.ShippingAmount));
        }
        else
        {
            // 19% in Germany: on top of prices without tax, inside prices with tax
            var net = (Prices: draft.SubTotal - draft.DiscountAmount, draft.ShippingAmount);
            var expected = (pricesIncludeTax ? net.Prices * 19m / 119m : net.Prices * 0.19m) +
                           (shippingIncludesTax ? net.ShippingAmount * 19m / 119m : net.ShippingAmount * 0.19m);
            abroad.Tax.ShouldBe(expected, 0.01m);
            invoice.Notes.ShouldHaveSingleItem().Description.ShouldNotBeNull().ShouldContain("DE");
        }

        var again = await _store.OpenLinkAsync(draft);
        await _store.MoveAsync(again, QuoteStore.Address("DE"));
        await _store.MoveAsync(again, QuoteStore.Address("GB"));
        AmountsShown(again, currency).ShouldBe((draft.Total, draft.Tax, draft.ShippingAmount));
    }

    /// <summary>
    /// Code of a shop can change the address without calculating the basket again. The tax rates in the basket are then
    /// those of the address before.
    /// </summary>
    [Theory]
    [InlineData("GB", "DE")]
    [InlineData("DE", "GB")]
    [InlineData("DE", "NO")]
    public async Task OrderForAnAddressTheBasketWasNotCalculatedFor_IsTaxedForThatAddress(string calculatedFor, string deliveredTo)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "typed rate");
        var basket = await _store.OpenLinkAsync(draft);
        await _store.MoveAsync(basket, QuoteStore.Address(deliveredTo));
        var (expected, address) = (AmountsShown(basket, "GBP"), basket.ShippingAddress);
        await _store.MoveAsync(basket, QuoteStore.Address(calculatedFor));
        AmountsShown(basket, "GBP").Tax.ShouldNotBe(expected.Tax);

        basket.ShippingAddress = address;

        AmountsCharged(await _store.PlaceOrderAsync(basket)).ShouldBe(expected);
    }

    /// <summary>The option may have been chosen before the quote allowed only another one.</summary>
    [Fact]
    public async Task OrderWithADeliveryOptionThatTheQuoteDoesNotOffer_IsRefused()
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var basket = await _store.OpenLinkAsync(draft);

        var refused = await _store.TryPlaceOrderAsync(basket, shippingOptionId: _store.ExpressId);

        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldContain(x => x.Message!.Contains("shipping option is no longer available"));
        AmountsCharged(await _store.PlaceOrderAsync(basket)).ShouldBe((draft.Total, draft.Tax, draft.ShippingAmount));
    }

    [Fact]
    public async Task ExportQuoteWithoutTax_DeliveredAtHome_IsTaxed()
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "shop rate", QuoteStore.Address("NO"));
        draft.Tax.ShouldBe(0m);
        var basket = await _store.OpenLinkAsync(draft);
        AmountsShown(basket, "GBP").Total.ShouldBe(draft.Total);

        await _store.MoveAsync(basket, QuoteStore.Address("GB"));
        var invoice = await _store.PlaceOrderAsync(basket);

        invoice.Tax.ShouldBe((draft.SubTotal - draft.DiscountAmount + draft.ShippingAmount) * 0.2m, 0.01m);
        invoice.Total.ShouldBe(draft.Total + invoice.Tax);
        AmountsShown(basket, "GBP").Total.ShouldBe(invoice.Total);
    }

    [Theory]
    [InlineData("", "GB", "")] // Billing address used
    [InlineData("", "", "")] // Default country used
    [InlineData("GB", "GB", "NIR")] // Region of the billing address used
    public async Task QuoteWithoutFullDeliveryAddress_IsTaxedAsWhenItWasSaved(string deliveryCountry, string billingCountry, string billingRegion)
    {
        var draft = await _store.CreateQuoteAsync(
            false, false, "GBP", "shop rate",
            delivery: QuoteStore.Address(deliveryCountry),
            billing: QuoteStore.Address(billingCountry, billingRegion));
        draft.Tax.ShouldBe((draft.SubTotal - draft.DiscountAmount) * (billingRegion == "NIR" ? 0.05m : 0.2m) + draft.ShippingAmount * 0.2m, 0.01m);
        await _store.ChangeShopTaxAsync(rate: 25m, ShippingTaxConfigurationResult.FixedRate(25m));

        var basket = await _store.OpenLinkAsync(draft);
        AmountsShown(basket, "GBP").Total.ShouldBe(draft.Total);
        await _store.MoveAsync(basket, QuoteStore.Address("GB"));

        AmountsCharged(await _store.PlaceOrderAsync(basket)).ShouldBe((draft.Total, draft.Tax, draft.ShippingAmount));
    }

    [Theory]
    [InlineData("GB", "", "ENG", true)] // The shop taxes England like the rest of the country
    [InlineData("GB", "", "NIR", false)]
    [InlineData("GB", "Surrey", "Kent", true)] // A county the buyer typed, because checkout has no list of regions for GB
    [InlineData("GB", "Surrey", "NIR", false)]
    [InlineData("US", "CA", "NY", false)]
    [InlineData("US", "", "NY", true)]
    public async Task RegionThatStaffLeftBlank_OrThatIsOnlyTyped_IsAsQuoted_UnlessTheShopTaxesItDifferently(
        string country, string quotedRegion, string region, bool isTaxAsQuoted)
    {
        var draft = await _store.CreateQuoteAsync(false, false, "GBP", "typed rate", delivery: QuoteStore.Address(country, quotedRegion));
        var basket = await _store.OpenLinkAsync(draft);

        await _store.MoveAsync(basket, QuoteStore.Address(country, region));

        (AmountsShown(basket, "GBP").Tax == draft.Tax).ShouldBe(isTaxAsQuoted);
        AmountsCharged(await _store.PlaceOrderAsync(basket)).ShouldBe(AmountsShown(basket, "GBP"));
    }

    [Theory]
    [InlineData("GBP", PaymentFeeType.FixedAmount)]
    [InlineData("EUR", PaymentFeeType.FixedAmount)]
    [InlineData("GBP", PaymentFeeType.Percentage)]
    [InlineData("EUR", PaymentFeeType.Percentage)]
    public async Task FeeOfThePaymentMethod_ComesOnTop_ShownAsCharged(string currency, PaymentFeeType feeType)
    {
        var draft = await _store.CreateQuoteAsync(false, false, currency, "typed rate");
        _store.SetPaymentFee(feeType, 2.5m);
        var basket = await _store.OpenLinkAsync(draft);

        await _store.MoveAsync(basket, QuoteStore.Address("GB"), QuoteStore.PaymentMethod);
        var invoice = await _store.PlaceOrderAsync(basket, QuoteStore.PaymentMethod);

        var fee = feeType == PaymentFeeType.Percentage ? Math.Round(draft.Total * 0.025m, 2, MidpointRounding.AwayFromZero)
            : currency == "GBP" ? 2.5m
            : Math.Round(2.5m / 0.8547m, 2, MidpointRounding.AwayFromZero);
        var feeTax = Math.Round(fee * 0.2m, 2, MidpointRounding.AwayFromZero);
        invoice.PaymentFee.ShouldBe(fee);
        AmountsCharged(invoice).ShouldBe((draft.Total + fee + feeTax, draft.Tax + feeTax, draft.ShippingAmount));
        AmountsShown(basket, currency).ShouldBe(AmountsCharged(invoice));
        StoreAmountsShouldFollow(invoice);
    }

    private (decimal Total, decimal Tax, decimal Shipping) AmountsShown(Basket basket, string currency)
    {
        var context = new StorefrontDisplayContext(currency, currency, 2, currency == "GBP" ? 1m : 1.17m, "GBP", false, "GB", null)
        {
            CatalogPricesIncludeTax = _store.Settings.PricesIncludeTax, ShippingPricesIncludeTax = _store.Settings.ShippingPricesIncludeTax
        };
        var amounts = basket.GetDisplayAmounts(context, _fixture.GetService<ICurrencyService>());

        // With tax in the prices, the shown lines still add up to the total
        var withTax = basket.GetDisplayAmounts(context with { DisplayPricesIncTax = true }, _fixture.GetService<ICurrencyService>());
        withTax.Total.ShouldBe(amounts.Total);
        withTax.Tax.ShouldBe(amounts.Tax);
        if (_store.Settings.ShippingPricesIncludeTax && !_store.Settings.PricesIncludeTax)
        {
            // Checkout shows only the tax on the items here: the tax in the delivery charge is part of that charge
            amounts = amounts with { Tax = QuotedBasket.GetTerms(basket)!.Payable!.Tax };
        }

        return (amounts.Total, amounts.Tax, basket.IsTaxExempt && _store.Settings.ShippingPricesIncludeTax ? 13.37m : amounts.Shipping);
    }

    private (decimal Total, decimal Tax, decimal Shipping) AmountsCharged(Invoice invoice)
    {
        var isShippingWithoutHomeTax = _store.Settings.ShippingPricesIncludeTax && invoice.Tax == 0m;
        return (invoice.Total, invoice.Tax, isShippingWithoutHomeTax ? 13.37m : invoice.Orders!.Sum(x => x.ShippingCost));
    }

    private static void StoreAmountsShouldFollow(Invoice invoice)
    {
        if (invoice.CurrencyCode == invoice.StoreCurrencyCode)
        {
            invoice.TotalInStoreCurrency.ShouldBeNull();
            return;
        }

        decimal ToStore(decimal amount) => Math.Round(amount * 0.8547m, 2, MidpointRounding.AwayFromZero);
        invoice.TotalInStoreCurrency.ShouldBe(ToStore(invoice.Total));
        invoice.TaxInStoreCurrency.ShouldBe(ToStore(invoice.Tax));
        invoice.DiscountInStoreCurrency.ShouldBe(ToStore(invoice.Discount));
    }

    private async Task TaxReportShouldFollowAsync(Invoice invoice)
    {
        var report = await _fixture.GetService<IFinancialReportingService>().GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = DateTime.UtcNow.AddDays(-1), EndDate = DateTime.UtcNow.AddDays(1)
        });
        var tax = invoice.TaxInStoreCurrency ?? invoice.Tax;
        report.TotalTaxCollected.ShouldBe(tax);
        report.Items.Sum(x => x.TaxCollected).ShouldBe(tax);
        if (invoice.TotalInStoreCurrency == null)
        {
            // In another currency the report adds up unit prices that were each converted and rounded, for every order
            report.TotalNetSales.ShouldBe(invoice.Total - tax);
        }
    }
}
