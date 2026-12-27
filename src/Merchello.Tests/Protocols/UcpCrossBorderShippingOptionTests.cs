using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// Verifies cross-border shipping option VAT display before an option is selected across UCP and web checkout
/// (including proportional shipping tax, free/cheap options without rounding drift, carrier tax-inclusive rates,
/// and B2B tax-exempt embedded VAT stripping).
/// </summary>
[Collection("Integration Tests")]
public class UcpCrossBorderShippingOptionTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    public override void Dispose()
    {
        Settings.EnableCrossBorderDynamicVat = false;
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    // Ported from B06b reviewer check BB_OptionPriceAbroad_IsWhatItCosts:
    // What each delivery option is said to cost abroad must match what it costs once chosen, even when
    // no option is selected yet or a $0 / $3.99 option is currently selected.
    [Theory]
    [InlineData(12, 24)]
    [InlineData(3.99, 24)]
    [InlineData(0, 24)]
    public async Task Ucp_OptionPriceAbroad_MatchesWhatItCostsOnceChosen(decimal first, decimal second)
    {
        Settings.EnableCrossBorderDynamicVat = Settings.PricesIncludeTax = Settings.ShippingPricesIncludeTax = true;
        SetUpGateway(("invoice", PaymentIntegrationType.DirectForm, 0m));

        var builder = Fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        builder.AddServiceRegion(warehouse, "HU");
        builder.CreateShippingOption("First", warehouse, fixedCost: first);
        builder.CreateShippingOption("Second", warehouse, fixedCost: second);
        var tax = builder.CreateTaxGroup("T", 20m);
        Fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "HU", TaxPercentage = 27m });
        var root = builder.CreateProductRoot("P", tax);
        var product = builder.CreateProduct("P", root, 120m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();

        var session = await CreateWithoutDeliveryAsync(product, Payment("invoice"), request =>
        {
            var to = request.Fulfillment!.Methods![0].Destinations![0];
            (to.AddressLocality, to.AddressRegion, to.PostalCode, to.AddressCountry) = ("Budapest", null, "1051", "HU");
        });

        List<string> log = [];
        foreach (var name in new[] { "First", "Second", "First" })
        {
            log.Add($"before {name}: {Options(session)}");
            session = await ChooseAsync(session, name);
            var fulfillmentTotal = session["totals"]!.AsArray()
                .FirstOrDefault(t => t!["type"]!.GetValue<string>() == "fulfillment")?["amount"]?.GetValue<long>();
            log.Add($"after {name}: {Options(session)} fulfillment={fulfillmentTotal}");
        }

        var shown = Amount(session, "total");
        var answer = Json(await CompleteAsync(session["id"]!.GetValue<string>(), "invoice"));
        log.Add($"{answer["status"]} shown {shown} charged {string.Join(",", Charges.Select(c => c.Amount))}");
        var text = string.Join("\n", log);

        Charges.ShouldHaveSingleItem(text).Amount.ShouldBe(shown / 100m, text);
        log.Where(l => l.StartsWith("after") || l.StartsWith("before"))
            .Select(l => l[(l.IndexOf(':') + 1)..].Split("fulfillment")[0].Trim())
            .Distinct()
            .Count()
            .ShouldBe(1, text);
    }

    [Fact]
    public async Task WebCheckout_ProportionalCrossBorderAndTaxExempt_ShippingOptionsMatchCheckoutTotalBeforeSelection()
    {
        Settings.EnableCrossBorderDynamicVat = Settings.PricesIncludeTax = Settings.ShippingPricesIncludeTax = true;

        var builder = Fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        builder.AddServiceRegion(warehouse, "HU");
        var optStandard = builder.CreateShippingOption("Standard", warehouse, fixedCost: 24m);
        var tax = builder.CreateTaxGroup("StandardVAT", 20m);
        Fixture.DbContext.TaxGroupRates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = "HU", TaxPercentage = 27m });
        var root = builder.CreateProductRoot("Lamp", tax);
        var product = builder.CreateProduct("Lamp", root, 120m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();

        var checkoutService = Fixture.GetService<ICheckoutService>();
        var dtoMapper = ActivatorUtilities.CreateInstance<CheckoutDtoMapper>(Fixture.ServiceProvider);

        var basket = checkoutService.CreateBasket();
        var lineItem = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, lineItem, "HU");
        basket.ShippingAddress.CountryCode = "HU";

        // Calculate with $0 shipping (no shipping option selected yet!)
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "HU"
        });

        // Simulate proportional-mode StorefrontDisplayContext for HU (ShippingTaxRate & CrossBorderHomeShippingTaxRate are null)
        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "USD",
            CurrencySymbol: "$",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: true,
            TaxCountryCode: "HU",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: null,
            ShippingTaxMode: ShippingTaxMode.Proportional,
            CatalogPricesIncludeTax: true,
            ShippingPricesIncludeTax: true)
        {
            CrossBorderHomeTaxCountryCode = "US",
            CrossBorderHomeShippingTaxRate = null
        };
        var enriched = displayContext.ForQuote(basket);

        var grouping = new OrderGroupingResult
        {
            Groups =
            [
                new OrderGroup
                {
                    GroupId = Guid.NewGuid(),
                    GroupName = "Main",
                    WarehouseId = warehouse.Id,
                    AvailableShippingOptions =
                    [
                        new ShippingOptionInfo
                        {
                            ShippingOptionId = optStandard.Id,
                            Name = "Standard",
                            Cost = 24m,
                            RatesIncludeTax = false,
                            ProviderKey = "flat-rate"
                        },
                        new ShippingOptionInfo
                        {
                            ShippingOptionId = Guid.NewGuid(),
                            Name = "Carrier Tax-Included",
                            Cost = 24m,
                            RatesIncludeTax = true,
                            ProviderKey = "carrier"
                        }
                    ]
                }
            ]
        };

        var groups = dtoMapper.MapOrderGroupsToDto(grouping, null, enriched, basket.EffectiveShippingTaxRate);
        // 24 gross (20% US) -> 20 net -> 25.40 gross (27% HU)
        groups[0].ShippingOptions.Single(o => o.Name == "Standard").Cost.ShouldBe(25.40m);
        // Carrier RatesIncludeTax = true must stay untouched
        groups[0].ShippingOptions.Single(o => o.Name == "Carrier Tax-Included").Cost.ShouldBe(24m);

        // Now verify B2B tax-exempt buyer strips embedded 20% home VAT -> $20.00
        basket.IsTaxExempt = true;
        var exemptGroups = dtoMapper.MapOrderGroupsToDto(grouping, null, displayContext.ForQuote(basket), null);
        exemptGroups[0].ShippingOptions.Single(o => o.Name == "Standard").Cost.ShouldBe(20.00m);
        exemptGroups[0].ShippingOptions.Single(o => o.Name == "Carrier Tax-Included").Cost.ShouldBe(24m);
    }

    private static IEnumerable<JsonNode> OptionsOf(JsonNode session) =>
        session["fulfillment"]!["methods"]![0]!["groups"]!.AsArray()
            .SelectMany(g => g!["options"]!.AsArray())
            .Select(o => o!);

    private static string Options(JsonNode session) =>
        string.Join(" ", OptionsOf(session)
            .OrderBy(o => o["title"]!.GetValue<string>())
            .Select(o => $"{o["title"]}={Amount(o, "total")}"));

    private async Task<JsonNode> ChooseAsync(JsonNode session, string name)
    {
        var group = session["fulfillment"]!["methods"]![0]!["groups"]![0]!;
        return Json(await Adapter.UpdateSessionAsync(session["id"]!.GetValue<string>(), new UcpUpdateSessionRequestDto
        {
            Fulfillment = new UcpFulfillmentRequestDto
            {
                Methods =
                [
                    new UcpFulfillmentMethodRequestDto
                    {
                        Type = "shipping",
                        Groups =
                        [
                            new UcpFulfillmentGroupSelectionDto
                            {
                                Id = group["id"]!.GetValue<string>(),
                                SelectedOptionId = OptionsOf(session)
                                    .First(o => o["title"]!.GetValue<string>() == name)["id"]!.GetValue<string>()
                            }
                        ]
                    }
                ]
            }
        }, Agent));
    }
}
