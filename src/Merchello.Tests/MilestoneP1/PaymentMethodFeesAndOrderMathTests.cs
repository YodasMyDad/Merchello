using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Tax.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP1;

[Collection("Integration Tests")]
public class PaymentMethodFeesAndOrderMathTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public PaymentMethodFeesAndOrderMathTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void LineItemService_IncludesPaymentFee_AndTaxesTaxablePaymentFee()
    {
        var currencyService = new CurrencyService(Microsoft.Extensions.Options.Options.Create(new Core.Shared.Models.MerchelloSettings()));
        var taxCalc = new TaxCalculationService(currencyService);
        var lineItemFactory = new LineItemFactory(currencyService);
        var lineItemService = new LineItemService(currencyService, taxCalc, lineItemFactory);

        var items = new List<LineItem>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Widget",
                Sku = "W-1",
                Amount = 100.00m,
                Quantity = 1,
                LineItemType = LineItemType.Product,
                IsTaxable = true,
                TaxRate = 20m
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "COD Fee",
                Sku = "PAYFEE-COD",
                Amount = 5.00m,
                Quantity = 1,
                LineItemType = LineItemType.PaymentFee,
                IsTaxable = true,
                TaxRate = 20m
            }
        };

        var result = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = items,
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false
        });

        result.SubTotal.ShouldBe(100.00m);
        result.PaymentFee.ShouldBe(5.00m);
        result.Tax.ShouldBe(21.00m); // 20 on widget + 1 on payment fee
        result.Total.ShouldBe(126.00m); // 100 + 5 + 21
    }

    [Fact]
    public void TaxCalculationService_AppliesAllOrderRoundingModesDistinctly()
    {
        var currencyService = new CurrencyService(Microsoft.Extensions.Options.Options.Create(new Core.Shared.Models.MerchelloSettings()));
        var taxCalc = new TaxCalculationService(currencyService);
        var lineItemFactory = new LineItemFactory(currencyService);
        var lineItemService = new LineItemService(currencyService, taxCalc, lineItemFactory);

        // 3 units at $0.33 with 10% tax across 2 lines:
        // Unit mode: Round(0.33 * 0.10) = 0.03 * 3 = 0.09 per line -> 0.18 total
        // Line mode: Round(0.99 * 0.10) = 0.10 per line -> 0.20 total
        // Total mode: Round(0.099 + 0.099 = 0.198) = 0.20 total
        var makeItems = () => new List<LineItem>
        {
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Bolt A",
                Sku = "BOLT-A",
                Amount = 0.33m,
                Quantity = 3,
                LineItemType = LineItemType.Product,
                IsTaxable = true,
                TaxRate = 10m
            },
            new()
            {
                Id = Guid.NewGuid(),
                Name = "Bolt B",
                Sku = "BOLT-B",
                Amount = 0.33m,
                Quantity = 3,
                LineItemType = LineItemType.Product,
                IsTaxable = true,
                TaxRate = 10m
            }
        };

        var unitResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = makeItems(),
            ShippingAmount = 0m,
            CurrencyCode = "USD",
            RoundingMode = OrderRoundingMode.Unit
        });

        var lineResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = makeItems(),
            ShippingAmount = 0m,
            CurrencyCode = "USD",
            RoundingMode = OrderRoundingMode.Line
        });

        var totalResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = makeItems(),
            ShippingAmount = 0m,
            CurrencyCode = "USD",
            RoundingMode = OrderRoundingMode.Total
        });

        unitResult.Tax.ShouldBe(0.18m);
        lineResult.Tax.ShouldBe(0.20m);
        totalResult.Tax.ShouldBe(0.20m);
    }

    [Fact]
    public async Task InvoiceNumberGenerators_SupportLegacyPrefix_DynamicTemplates_AndCompactSortable()
    {
        var sequential = new SequentialInvoiceNumberGenerator();
        var now = new DateTime(2026, 6, 15, 10, 30, 0, DateTimeKind.Utc);

        // Legacy default without template
        var legacy = sequential.FormatNumber(new InvoiceNumberGenerationContext
        {
            Prefix = "INV-",
            Template = null,
            Sequence = 1,
            UtcNow = now
        });
        legacy.ShouldBe("INV-0001");

        // Dynamic template with date + padded sequence
        var templated = sequential.FormatNumber(new InvoiceNumberGenerationContext
        {
            Prefix = "UK-",
            Template = "{Prefix}{Year}{Month}-{Seq:D5}",
            Sequence = 42,
            UtcNow = now
        });
        templated.ShouldBe("UK-202606-00042");

        // Template missing {Seq} safely appends sequence for uniqueness
        var appended = sequential.FormatNumber(new InvoiceNumberGenerationContext
        {
            Prefix = "EU-",
            Template = "{Prefix}{Year}-",
            Sequence = 7,
            UtcNow = now
        });
        appended.ShouldBe("EU-2026-0007");

        // Compact sortable generator produces unique sortable IDs
        var compact = new CompactSortableInvoiceNumberGenerator();
        var id1 = await compact.GenerateNextAsync(_fixture.DbContext, new InvoiceNumberGenerationContext
        {
            Prefix = "ORD-",
            UtcNow = now
        });
        var id2 = await compact.GenerateNextAsync(_fixture.DbContext, new InvoiceNumberGenerationContext
        {
            Prefix = "ORD-",
            UtcNow = now.AddSeconds(5)
        });
        id1.ShouldStartWith("ORD-");
        id1.Length.ShouldBeGreaterThan(8);
        id2.ShouldNotBe(id1);
        string.CompareOrdinal(id2, id1).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task PriceFreezerService_FreezesAndThawsExpiredPricesFromLiveCatalog()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("VAT", 20m);
        var productType = dataBuilder.CreateProductType("Goods", "goods");
        var productRoot = dataBuilder.CreateProductRoot("Coffee Beans", taxGroup, productType);
        var product = dataBuilder.CreateProduct("Coffee Beans 1kg", productRoot, price: 15.00m);
        product.Sku = "COFFEE-1KG";
        await dataBuilder.SaveChangesAsync();

        var freezer = _fixture.GetService<IPriceFreezerService>();
        var basket = dataBuilder.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        var lineItem = dataBuilder.CreateBasketLineItem(product, 2);
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        freezer.FreezePrice(lineItem, 15.00m, t0);
        basket.LineItems.Add(lineItem);

        // Catalog price increases to $19.50 while frozen
        var tracked = await _fixture.DbContext.Products.FirstAsync(p => p.Id == product.Id);
        tracked.Price = 19.50m;
        await _fixture.DbContext.SaveChangesAsync();

        // Within freeze window (60 min elapsed < 1440 min) -> price stays frozen at $15.00
        var thawedEarly = await freezer.ThawPricesAsync(new ThawPricesParameters
        {
            Basket = basket,
            FreezeDurationMinutes = 1440,
            UtcNow = t0.AddMinutes(60)
        });
        thawedEarly.ShouldBe(0);
        lineItem.Amount.ShouldBe(15.00m);
        lineItem.FrozenUnitPrice.ShouldBe(15.00m);

        // After freeze window expires -> price thaws and refreshes to live $19.50
        var thawedLate = await freezer.ThawPricesAsync(new ThawPricesParameters
        {
            Basket = basket,
            FreezeDurationMinutes = 1440,
            UtcNow = t0.AddMinutes(1500)
        });
        thawedLate.ShouldBe(1);
        lineItem.Amount.ShouldBe(19.50m);
        lineItem.FrozenUnitPrice.ShouldBeNull();
        lineItem.PriceFrozenAtUtc.ShouldBeNull();
    }

    [Fact]
    public async Task StoreSettings_DefaultP1Values_PreserveExactLegacyBehavior()
    {
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync();

        runtime.Merchello.InvoiceNumberTemplate.ShouldBeNull();
        runtime.Merchello.OrderRoundingMode.ShouldBe(OrderRoundingMode.Default);
        runtime.Merchello.TaxCalculationSource.ShouldBe(TaxCalculationSource.Destination);
        runtime.Merchello.MeasurementSystem.ShouldBe(MeasurementSystem.Metric);
        runtime.Merchello.FreezeBasketPrices.ShouldBeFalse();
        runtime.Merchello.PriceFreezeDurationMinutes.ShouldBe(1440);
    }
}
