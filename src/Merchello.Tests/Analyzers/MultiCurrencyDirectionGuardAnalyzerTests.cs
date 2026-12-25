using Merchello.ArchitectureAnalyzers.Analyzers;
using Merchello.Tests.Analyzers.Infrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

public sealed class MultiCurrencyDirectionGuardAnalyzerTests
{
    [Theory]
    [InlineData("decimal Convert(decimal amount, decimal pricingExchangeRate) => amount * pricingExchangeRate;")]
    [InlineData("decimal Convert(decimal amount, ExchangeRateQuote quote) => amount * quote.Rate;")]
    [InlineData("decimal Convert(decimal amount, Invoice invoice) => amount * invoice.PricingExchangeRate!.Value;")]
    [InlineData("void Convert(Invoice invoice) => invoice.TotalInStoreCurrency = invoice.Total / invoice.PricingExchangeRate;")]
    [InlineData("decimal Convert(decimal storeTotal, decimal lockedRate) { var converted = storeTotal * lockedRate; return converted; }")]
    [InlineData("decimal Convert(decimal amount, StorefrontDisplayContext context) => amount / context.ExchangeRate;")]
    [InlineData("decimal Convert(decimal amount, StorefrontDisplayContext context) { var exchangeRate = context.ExchangeRate; return amount / exchangeRate; }")]
    [InlineData("decimal Convert(decimal amount, decimal displayRate) { amount /= displayRate; return amount; }")]
    [InlineData("decimal Convert(decimal amount, decimal conversionRate) => amount / conversionRate;")]
    [InlineData("decimal Convert(decimal amount, decimal exchangeRate) => amount / exchangeRate;")]
    [InlineData("decimal Convert(decimal amount, decimal exchangeRate, Invoice invoice) => invoice.PricingExchangeRate is null ? 0m : amount * exchangeRate;")]
    [InlineData("async Task<decimal> Convert(decimal amount, IExchangeRateCache cache, string storeCurrency, string currency) { var found = await cache.GetRateAsync(storeCurrency, currency); return amount / found!.Value; }")]
    [InlineData("async Task<decimal> Convert(decimal amount, IExchangeRateCache cache, string storeCurrency, string currency) { var found = await cache.GetRateAsync(currency, storeCurrency); return amount * found!.Value; }")]
    [InlineData("decimal Convert(decimal amount, decimal displayRate) => amount * (1m / displayRate);")]
    [InlineData("decimal Convert(decimal amount, decimal pricingExchangeRate) { var factor = 1m / pricingExchangeRate; return amount / factor; }")]
    [InlineData("decimal Convert(decimal amount) => amount / GetDisplayRate(); static decimal GetDisplayRate() => 1m;")]
    [InlineData("decimal Convert(decimal amount, decimal pricingExchangeRate) => decimal.Multiply(amount, pricingExchangeRate);")]
    [InlineData("decimal Convert(decimal amount, Invoice invoice) { var factor = invoice.PricingExchangeRate!.Value; return amount * factor; }")]
    [InlineData("decimal Convert(decimal amount, Invoice invoice) { var rate = 1m; rate = invoice.PricingExchangeRate!.Value; return amount * rate; }")]
    public async Task Wrong_direction_is_reported_in_any_class(string method)
    {
        (await AnalyzeAsync(method)).ShouldHaveSingleItem().ShouldContain("'BrandNewHelper'");
    }

    [Theory]
    [InlineData("decimal Convert(decimal amount, decimal pricingExchangeRate) => amount / pricingExchangeRate;")]
    [InlineData("void Convert(Invoice invoice) => invoice.TotalInStoreCurrency = invoice.Total * invoice.PricingExchangeRate;")]
    [InlineData("decimal Convert(Invoice invoice) => invoice.TotalInStoreCurrency ?? invoice.Total * invoice.PricingExchangeRate ?? 0m;")]
    [InlineData("decimal Convert(decimal amount, ExchangeRateQuote quote, ICurrencyService service, string storeCurrency) { var converted = amount * quote.Rate; return service.Round(converted, storeCurrency); }")]
    [InlineData("decimal ConvertToStoreCurrency(decimal amount, ExchangeRateQuote quote) => amount * quote.Rate;")]
    [InlineData("decimal Convert(decimal amount, StorefrontDisplayContext context) => amount * context.ExchangeRate;")]
    [InlineData("decimal Convert(decimal maxDisplay, decimal displayRate) => displayRate > 0m ? maxDisplay / displayRate : maxDisplay;")]
    [InlineData("decimal Convert(decimal amount, decimal conversionRate) => amount * conversionRate;")]
    [InlineData("decimal ConvertToPresentmentCurrency(decimal storeCurrencyAmount, decimal exchangeRate, string presentmentCurrency) => storeCurrencyAmount / exchangeRate;")]
    [InlineData("decimal Invert(decimal pricingExchangeRate, decimal displayRate) => 1m / displayRate + 1m / pricingExchangeRate;")]
    [InlineData("decimal Tax(decimal amount, decimal taxRate, decimal rate) => amount * taxRate / 100m + amount / rate;")]
    [InlineData("decimal Convert(decimal amount, decimal pricingExchangeRate) => amount * (1m / pricingExchangeRate);")]
    [InlineData("decimal Convert(decimal amount, decimal pricingExchangeRate) => decimal.Divide(amount, pricingExchangeRate);")]
    public async Task Right_direction_is_allowed_in_any_class(string method)
    {
        (await AnalyzeAsync(method)).ShouldBeEmpty();
    }

    private static Task<IReadOnlyList<string>> AnalyzeAsync(string method) =>
        ProductCodeAnalyzer.GetMessagesAsync(new MultiCurrencyDirectionGuardAnalyzer(), $$"""
            using System.Threading.Tasks;
            using Merchello.Core.Accounting.Models;
            using Merchello.Core.ExchangeRates.Models;
            using Merchello.Core.ExchangeRates.Services.Interfaces;
            using Merchello.Core.Shared.Services.Interfaces;
            using Merchello.Core.Storefront.Models;

            namespace Sample;

            public static class BrandNewHelper
            {
                public static {{method}}
            }
            """);
}
