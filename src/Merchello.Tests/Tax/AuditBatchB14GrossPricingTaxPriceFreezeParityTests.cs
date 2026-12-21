using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Tax;

[Collection("Integration Tests")]
public class AuditBatchB14GrossPricingTaxPriceFreezeParityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB14GrossPricingTaxPriceFreezeParityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S03_01_MarketShippingPricesIncludeTaxOverride_SurvivesBasketCalcInvoiceCreationConfirmationAndEdit()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevShipInc = runtime.Merchello.ShippingPricesIncludeTax;
        var prevHomeCountry = runtime.Merchello.HomeTaxCountryCode;
        var prevDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        var prevStoreCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            // US NET store (PricesIncludeTax=false, ShippingPricesIncludeTax=false)
            runtime.Merchello.PricesIncludeTax = false;
            runtime.Merchello.ShippingPricesIncludeTax = false;
            runtime.Merchello.HomeTaxCountryCode = "US";
            runtime.Merchello.DefaultShippingCountry = "US";
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var marketService = _fixture.GetService<IMarketService>();
            var checkoutService = _fixture.GetService<ICheckoutService>();
            var invoiceService = _fixture.GetService<IInvoiceService>();
            var invoiceEditService = _fixture.GetService<IInvoiceEditService>();
            var confirmationService = _fixture.GetService<IOrderConfirmationService>();

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("UK VAT 20%", 20m);
            var warehouse = builder.CreateWarehouse("Main WH", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Gross Jacket", taxGroup, productType);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("Gross Jacket M", root, price: 100m);
            builder.CreateProductWarehouse(product, warehouse, stock: 25);
            builder.CreateShippingOption("UK Standard", warehouse, fixedCost: 12m);
            await builder.SaveChangesAsync();

            // Create UK Market overriding BOTH PricesIncludeTax=true AND ShippingPricesIncludeTax=true
            var ukMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
            {
                Name = "United Kingdom",
                CountryCodes = ["GB"],
                CurrencyCode = "GBP",
                PricesIncludeTax = true,
                ShippingPricesIncludeTax = true,
                IsActive = true
            })).ResultObject!;

            var basket = checkoutService.CreateBasket("GBP", "£");
            basket.MarketId = ukMarket.Id;
            basket.PricesIncludeTax = true;
            var lineItem = checkoutService.CreateLineItem(product, 1);
            await checkoutService.AddToBasketAsync(basket, lineItem, "GB");
            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = "GB",
                ShippingAmountOverride = 12m
            });

            // 1. Basket must preserve ShippingPricesIncludeTaxOverride = "true" after PersistRawShippingMetadata
            var protectedData = basket.GetProtectedExtendedData();
            protectedData.TryGetValue(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var overrideVal).ShouldBeTrue();
            overrideVal.ShouldBe("true");
            basket.Total.ShouldBe(112.00m);

            Address CreateGbAddress() => new()
            {
                Name = "Alice Buyer",
                Email = "alice@example.co.uk",
                AddressOne = "10 High Street",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            };

            var session = new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = CreateGbAddress(),
                ShippingAddress = CreateGbAddress(),
                ShippingSameAsBilling = true
            };

            var invoiceResult = await invoiceService.CreateOrderFromBasketAsync(basket, session);
            invoiceResult.Success.ShouldBeTrue(string.Join("; ", invoiceResult.Messages.Select(m => m.Message)));
            var invoice = invoiceResult.ResultObject!;

            // 2. Invoice must honor Market ShippingPricesIncludeTax=true (Total=112.00m, NOT double-taxed 114.40m!)
            invoice.Total.ShouldBe(112.00m);
            invoice.Tax.ShouldBe(18.67m);

            // 3. OrderConfirmationService must report ShippingPricesIncludeTax == true
            var confirmation = await confirmationService.GetOrderConfirmationAsync(invoice.Id);
            confirmation.ShouldNotBeNull();
            confirmation.ShippingPricesIncludeTax.ShouldBeTrue();
            confirmation.Total.ShouldBe(112.00m);

            // 4. InvoiceEditService must honor ShippingPricesIncludeTaxOverride on GetInvoiceForEdit & Preview
            var editDto = await invoiceEditService.GetInvoiceForEditAsync(invoice.Id);
            editDto.ShouldNotBeNull();
            editDto.Total.ShouldBe(112.00m);

            var preview = await invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto());
            preview.ShouldNotBeNull();
            preview.Total.ShouldBe(112.00m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.ShippingPricesIncludeTax = prevShipInc;
            runtime.Merchello.HomeTaxCountryCode = prevHomeCountry;
            runtime.Merchello.DefaultShippingCountry = prevDefaultCountry;
            runtime.Merchello.StoreCurrencyCode = prevStoreCurrency;
        }
    }

    [Fact]
    public void S03_02_TaxCalculationService_RespectsHomeTaxRateZero_AndIncludesZeroRatedInProportionalHomeShipping()
    {
        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        var taxCalc = new TaxCalculationService(currencyService);

        // Case 1: HomeTaxRate == 0m (NotTaxed home shipping) under B2B Tax-Exempt must NOT strip VAT from £10 shipping,
        // while custom taxable line item (HomeTaxRate=null, TaxRate=20%) MUST still strip its embedded 20% VAT.
        var exemptNotTaxedShip = taxCalc.CalculateOrderTax(new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts { ItemTotal = 120m, Quantity = 1, TaxRate = 20m, IsTaxable = true, HomeTaxRate = null }
            ],
            TotalTaxableAmount = 120m,
            ShippingAmount = 10m,
            IsShippingTaxable = false,
            ShippingTaxRate = 0m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsTaxExempt = true,
            HomeTaxRate = 0m
        }, "GBP");

        exemptNotTaxedShip.GrossShippingAdjustment.ShouldBe(0m);
        exemptNotTaxedShip.GrossSubtotalAdjustment.ShouldBe(-20m);

        // Case 2: HomeTaxRate == 0m under EnableCrossBorderDynamicVat must NOT strip VAT from £10 shipping.
        var dynamicNotTaxedShip = taxCalc.CalculateOrderTax(new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts { ItemTotal = 120m, Quantity = 1, TaxRate = 20m, IsTaxable = true, HomeTaxRate = 20m }
            ],
            TotalTaxableAmount = 120m,
            ShippingAmount = 10m,
            IsShippingTaxable = false,
            ShippingTaxRate = 0m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            EnableCrossBorderDynamicVat = true,
            IsTaxExempt = false,
            HomeTaxRate = 0m
        }, "GBP");

        dynamicNotTaxedShip.GrossShippingAdjustment.ShouldBe(0m);

        // Case 3: Purely domestic mixed-rate basket (£120 @ 20% + £100 @ 0%) + £11 proportional shipping under dynamic VAT:
        // Both home and destination proportional rates are (100*20 + 100*0) / 200 = 10% -> zero shipping adjustment, £1.00 tax.
        var domesticMixed = taxCalc.CalculateOrderTax(new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts { ItemTotal = 120m, Quantity = 1, TaxRate = 20m, IsTaxable = true, HomeTaxRate = 20m },
                new TaxableItemWithDiscounts { ItemTotal = 100m, Quantity = 1, TaxRate = 0m, IsTaxable = true, HomeTaxRate = 0m }
            ],
            TotalTaxableAmount = 220m,
            ShippingAmount = 11m,
            IsShippingTaxable = true,
            ShippingTaxRate = null,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            EnableCrossBorderDynamicVat = true,
            IsTaxExempt = false,
            HomeTaxRate = null
        }, "GBP");

        domesticMixed.GrossShippingAdjustment.ShouldBe(0m);
        domesticMixed.ShippingTax.ShouldBe(1.00m);

        // Case 4: B2B tax-exempt version of the same mixed-rate basket strips 10% (£1.00 -> £10.00), NOT 20% (£9.17).
        var exemptMixed = taxCalc.CalculateOrderTax(new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts { ItemTotal = 120m, Quantity = 1, TaxRate = 20m, IsTaxable = true, HomeTaxRate = 20m },
                new TaxableItemWithDiscounts { ItemTotal = 100m, Quantity = 1, TaxRate = 0m, IsTaxable = true, HomeTaxRate = 0m }
            ],
            TotalTaxableAmount = 220m,
            ShippingAmount = 11m,
            IsShippingTaxable = false,
            ShippingTaxRate = 0m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsTaxExempt = true,
            HomeTaxRate = null
        }, "GBP");

        exemptMixed.GrossShippingAdjustment.ShouldBe(-1.00m);
    }

    [Fact]
    public async Task S03_02_TaxJarTaxProvider_RespectsExplicitHomeTaxRateZero_WithoutStrippingShipping()
    {
        decimal? sentShipping = null;
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        var handler = new DelegateHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v2/taxes", StringComparison.Ordinal) && !string.IsNullOrEmpty(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("shipping", out var shipEl))
                {
                    sentShipping = shipEl.GetDecimal();
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"tax":{"amount_to_collect":0,"rate":0,"shipping":10,"freight_taxable":false,"breakdown":{"line_items":[]}}}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));
        var provider = new TaxJarTaxProvider(
            currencyService,
            httpFactoryMock.Object,
            NullLogger<TaxJarTaxProvider>.Instance);

        await provider.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiToken"] = "test_token",
            ["fromCountry"] = "US",
            ["fromState"] = "CA",
            ["fromZip"] = "90210"
        }));

        var taxGroupId = Guid.NewGuid();
        var result = await provider.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            CurrencyCode = "USD",
            ShippingAddress = new Address { CountryCode = "US", CountyState = new CountyState { RegionCode = "NY" }, PostalCode = "10001" },
            LineItems =
            [
                new TaxableLineItem { Sku = "SKU-1", Name = "Item", Amount = 120m, Quantity = 1, IsTaxable = true, TaxGroupId = taxGroupId }
            ],
            ShippingAmount = 10.00m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            HomeTaxRate = 0m,
            HomeTaxRatesByGroup = new Dictionary<Guid, decimal> { [taxGroupId] = 20m }
        });

        result.Success.ShouldBeTrue();
        sentShipping.ShouldBe(10.00m);
    }

    [Fact]
    public async Task S03_03_PriceFreezerAndHasMatchingPresentmentOverride_StampClearAndFailClosedAcrossCurrencies()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Frozen Jacket", taxGroup, productType);
        var product = builder.CreateProduct("Frozen Jacket L", root, price: 100m);
        await builder.SaveChangesAsync();

        // 1. HasMatchingPresentmentOverride MUST fail closed when override currency tag is missing and target currency is specified
        var untaggedLine = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Untagged", "UNT-1", 100m, 50m, 1, true, 0m);
        untaggedLine.PresentmentUnitPriceOverride = 15000m;
        untaggedLine.HasMatchingPresentmentOverride("USD").ShouldBeFalse();
        untaggedLine.HasMatchingPresentmentOverride(null).ShouldBeTrue();

        // 2. PriceFreezerService.ThawPricesAsync stamps PresentmentPriceOverrideCurrency = "JPY"
        var priceResMock = new Mock<IPriceResolutionService>();
        priceResMock
            .Setup(p => p.ResolveProductPriceAsync(It.IsAny<PriceResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProductPrice
            {
                UnitPrice = 15000m,
                CurrencyCode = "JPY",
                IsFixedPresentmentOverride = true,
                PriceListId = Guid.NewGuid(),
                PricesIncludeTax = false,
                Source = "PriceList"
            });

        var fxMock = new Mock<IExchangeRateCache>();
        fxMock.Setup(f => f.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(0.0067m);

        var freezer = new PriceFreezerService(
            scopeProvider,
            priceResMock.Object,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            fxMock.Object,
            currencyService);

        var basket = new Basket { Id = Guid.NewGuid(), Currency = "JPY", ShippingAddress = new Address { CountryCode = "JP" } };
        var lineItem = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Frozen Jacket L", "FJ-L", 100m, 50m, 1, true, 0m);
        lineItem.LineItemType = LineItemType.Product;
        lineItem.ProductId = product.Id;
        freezer.FreezePrice(lineItem, 100m, DateTime.UtcNow.AddHours(-2));
        basket.LineItems = [lineItem];

        var thawed = await freezer.ThawPricesAsync(new ThawPricesParameters
        {
            Basket = basket,
            FreezeDurationMinutes = 30
        });

        thawed.ShouldBe(1);
        lineItem.PresentmentUnitPriceOverride.ShouldBe(15000m);
        lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency].ShouldBe("JPY");
        lineItem.HasMatchingPresentmentOverride("JPY").ShouldBeTrue();
        lineItem.HasMatchingPresentmentOverride("USD").ShouldBeFalse();

        // 3. Switching away from a fixed override removes stale PresentmentPriceOverrideCurrency
        priceResMock
            .Setup(p => p.ResolveProductPriceAsync(It.IsAny<PriceResolutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedProductPrice
            {
                UnitPrice = 100m,
                CurrencyCode = "USD",
                IsFixedPresentmentOverride = false,
                PricesIncludeTax = false,
                Source = "LiveExchangeRate"
            });

        basket.Currency = "USD";
        freezer.FreezePrice(lineItem, 100m, DateTime.UtcNow.AddHours(-2));
        await freezer.ThawPricesAsync(new ThawPricesParameters
        {
            Basket = basket,
            FreezeDurationMinutes = 30
        });

        lineItem.PresentmentUnitPriceOverride.ShouldBeNull();
        lineItem.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency).ShouldBeFalse();
    }

    [Fact]
    public async Task S03_04_B2bTaxExemptGrossInvoice_ReconcilesOrderShippingCostAndNeverDoubleStripsOnEdit()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevShipInc = runtime.Merchello.ShippingPricesIncludeTax;
        var prevHomeCountry = runtime.Merchello.HomeTaxCountryCode;
        var prevDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        var prevStoreCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.ShippingPricesIncludeTax = true;
            runtime.Merchello.HomeTaxCountryCode = "GB";
            runtime.Merchello.DefaultShippingCountry = "GB";
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var checkoutService = _fixture.GetService<ICheckoutService>();
            var invoiceService = _fixture.GetService<IInvoiceService>();
            var invoiceEditService = _fixture.GetService<IInvoiceEditService>();
            var confirmationService = _fixture.GetService<IOrderConfirmationService>();

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("UK VAT 20%", 20m);
            var warehouse = builder.CreateWarehouse("UK WH", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("B2B Drill", taxGroup, productType);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("B2B Drill Pro", root, price: 120m);
            builder.CreateProductWarehouse(product, warehouse, stock: 50);
            builder.CreateShippingOption("UK Courier", warehouse, fixedCost: 12m);

            var customer = builder.CreateCustomer("b2b@exempt.co.uk", "B2B", "Buyer");
            customer.TaxExempt = true;
            customer.MemberKey = Guid.NewGuid();
            await builder.SaveChangesAsync();

            var basket = checkoutService.CreateBasket("GBP", "£");
            basket.CustomerId = customer.Id;
            basket.PricesIncludeTax = true;
            var lineItem = checkoutService.CreateLineItem(product, 1);
            await checkoutService.AddToBasketAsync(basket, lineItem, "GB");
            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = "GB",
                ShippingAmountOverride = 12m
            });

            Address CreateGbAddress() => new()
            {
                Name = "B2B Buyer",
                Email = "b2b@exempt.co.uk",
                AddressOne = "1 Commerce Way",
                TownCity = "Manchester",
                PostalCode = "M1 1AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            };

            var session = new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = CreateGbAddress(),
                ShippingAddress = CreateGbAddress(),
                ShippingSameAsBilling = true
            };

            var invoiceResult = await invoiceService.CreateOrderFromBasketAsync(basket, session);
            invoiceResult.Success.ShouldBeTrue(string.Join("; ", invoiceResult.Messages.Select(m => m.Message)));
            var invoice = invoiceResult.ResultObject!;

            // 1. Invoice & persisted Order.ShippingCost reconcile accurately: £100 net item + £10 net shipping = £110 total
            invoice.Total.ShouldBe(110.00m);
            invoice.AdjustedSubTotal.ShouldBe(100.00m);
            invoice.Tax.ShouldBe(0m);
            invoice.Orders!.Sum(o => o.ShippingCost).ShouldBe(10.00m);

            // 2. OrderConfirmationDto sums cleanly: SubTotal (100) + Shipping (10) == Total (110)
            var confirmation = await confirmationService.GetOrderConfirmationAsync(invoice.Id);
            confirmation.ShouldNotBeNull();
            confirmation.SubTotal.ShouldBe(100.00m);
            confirmation.Shipping.ShouldBe(10.00m);
            (confirmation.SubTotal + confirmation.Shipping).ShouldBe(confirmation.Total);

            // 3. Re-editing the invoice without changing shipping MUST NOT double-strip VAT (£10 -> £8.33)
            var editResult = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
            {
                InvoiceId = invoice.Id,
                Request = new EditInvoiceDto { ShouldRemoveTax = true },
                AuthorId = Guid.NewGuid(),
                AuthorName = "Admin"
            });
            editResult.Success.ShouldBeTrue(editResult.ErrorMessage);

            _fixture.DbContext.ChangeTracker.Clear();
            var reloaded = await _fixture.DbContext.Invoices
                .Include(i => i.Orders)
                .FirstAsync(i => i.Id == invoice.Id);
            reloaded.Total.ShouldBe(110.00m);
            reloaded.Orders!.Sum(o => o.ShippingCost).ShouldBe(10.00m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.ShippingPricesIncludeTax = prevShipInc;
            runtime.Merchello.HomeTaxCountryCode = prevHomeCountry;
            runtime.Merchello.DefaultShippingCountry = prevDefaultCountry;
            runtime.Merchello.StoreCurrencyCode = prevStoreCurrency;
        }
    }

    [Theory]
    [InlineData(true, true, "100.00")]
    [InlineData(true, false, "83.33")]
    [InlineData(false, true, "120.00")]
    [InlineData(false, false, "100.00")]
    public void S12_04_DisplayPriceExtensions_GetCatalogPriceDisplayMultiplier_HonorsCatalogPricesIncludeTax(
        bool catalogPricesIncludeTax,
        bool displayPricesIncTax,
        string expectedDisplayPrice)
    {
        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: displayPricesIncTax,
            TaxCountryCode: "GB",
            TaxRegionCode: null)
        {
            CatalogPricesIncludeTax = catalogPricesIncludeTax
        };

        var multiplier = displayContext.GetCatalogPriceDisplayMultiplier(taxRate: 20m, hasMixedTaxRates: false);
        var displayed = Math.Round(100m * multiplier, 2, MidpointRounding.AwayFromZero);

        displayed.ShouldBe(decimal.Parse(expectedDisplayPrice, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void S12_04_StarterSiteViews_DelegateToDisplayPriceExtensionsWithoutHandRolledTaxMultiplier()
    {
        var repoRoot = FindRepoRoot();
        var pdpView = File.ReadAllText(Path.Combine(repoRoot, "src", "Merchello.Site", "Views", "Products", "Default.cshtml"));
        var categoryView = File.ReadAllText(Path.Combine(repoRoot, "src", "Merchello.Site", "Views", "Category.cshtml"));
        var sliderVc = File.ReadAllText(Path.Combine(repoRoot, "src", "Merchello.Site", "Shared", "Components", "PriceRangeSlider", "PriceRangeSliderViewComponent.cs"));

        pdpView.ShouldNotContain("CalculateDisplayPrice");
        pdpView.ShouldContain("ResolveDisplayPriceAsync");
        pdpView.ShouldContain("GetDisplayPriceAdjustment");
        categoryView.ShouldContain("GetCatalogPriceDisplayMultiplier");
        sliderVc.ShouldContain("GetCatalogPriceDisplayMultiplier");
    }

    [Fact]
    public void XB_11_DisplayCurrencyExtensions_ReconcilesTaxExemptGrossSubTotalAndDiscountWhenDiscountPositive()
    {
        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null)
        {
            CatalogPricesIncludeTax = true
        };

        // £120 gross item (20% VAT), 10% discount (£12 gross), £0 shipping -> VAT stripped net total = £90.00
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            PricesIncludeTax = true,
            IsTaxExempt = true,
            SubTotal = 120.00m,
            Discount = 12.00m,
            AdjustedSubTotal = 90.00m,
            Shipping = 0.00m,
            Tax = 0.00m,
            Total = 90.00m,
            LineItems =
            [
                new LineItem { Id = Guid.NewGuid(), LineItemType = LineItemType.Product, Amount = 120m, Quantity = 1, IsTaxable = true, TaxRate = 20m },
                new LineItem { Id = Guid.NewGuid(), LineItemType = LineItemType.Discount, Amount = -12m, Quantity = 1 }
            ]
        };

        var display = basket.GetDisplayAmounts(displayContext, currencyService);

        display.SubTotal.ShouldBe(100.00m);
        display.Discount.ShouldBe(10.00m);
        display.Total.ShouldBe(90.00m);
        (display.SubTotal - display.Discount + display.Shipping).ShouldBe(display.Total);
    }

    [Theory]
    [InlineData(true, 100.00, 0.00)]
    [InlineData(false, 105.00, 5.00)]
    public async Task XB_01_GrossShipping_TaxExemptMember_WithFreeShippingDiscount_ChargesExactNetAndIsIdempotent(
        bool isFullFreeShipping,
        decimal expectedTotal,
        decimal expectedNetShipping)
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevShipInc = runtime.Merchello.ShippingPricesIncludeTax;
        var prevHomeCountry = runtime.Merchello.HomeTaxCountryCode;
        var prevDefaultCountry = runtime.Merchello.DefaultShippingCountry;
        var prevStoreCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.ShippingPricesIncludeTax = true;
            runtime.Merchello.HomeTaxCountryCode = "GB";
            runtime.Merchello.DefaultShippingCountry = "GB";
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var checkoutService = _fixture.GetService<ICheckoutService>();
            var checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
            var discountService = _fixture.GetService<IDiscountService>();
            var invoiceService = _fixture.GetService<IInvoiceService>();

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("UK VAT 20%", 20m);
            var warehouse = builder.CreateWarehouse("UK WH", "GB");
            builder.AddServiceRegion(warehouse, "GB");
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("B2B Saw", taxGroup, productType);
            builder.AddWarehouseToProductRoot(root, warehouse);
            var product = builder.CreateProduct("B2B Saw Pro", root, price: 120m);
            builder.CreateProductWarehouse(product, warehouse, stock: 50);
            builder.CreateShippingOption("UK Courier", warehouse, fixedCost: 12m);

            var customer = builder.CreateCustomer("b2b-free-ship@exempt.co.uk", "B2B", "Buyer");
            customer.TaxExempt = true;
            customer.MemberKey = Guid.NewGuid();
            await builder.SaveChangesAsync();

            var createdDiscount = await discountService.CreateAsync(new CreateDiscountParameters
            {
                Name = isFullFreeShipping ? "100% Free Shipping" : "50% Off Shipping",
                Category = DiscountCategory.FreeShipping,
                Method = DiscountMethod.Automatic,
                ValueType = isFullFreeShipping ? DiscountValueType.Free : DiscountValueType.Percentage,
                Value = isFullFreeShipping ? 0m : 50m,
                StartsAt = DateTime.UtcNow.AddDays(-1),
                FreeShippingConfig = new CreateFreeShippingParameters
                {
                    CountryScope = FreeShippingCountryScope.AllCountries
                }
            });
            createdDiscount.Success.ShouldBeTrue();

            var basket = checkoutService.CreateBasket("GBP", "£");
            basket.CustomerId = customer.Id;
            basket.PricesIncludeTax = true;
            var lineItem = checkoutService.CreateLineItem(product, 1);
            await checkoutService.AddToBasketAsync(basket, lineItem, "GB");
            await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = basket,
                CountryCode = "GB",
                ShippingAmountOverride = 12m
            });

            // Pass 1 & Pass 2 must produce identical totals (no oscillation across refreshes).
            var pass1 = await checkoutDiscountService.RefreshPromotionalDiscountsAsync(basket, "GB");
            pass1.Success.ShouldBeTrue();
            basket.Total.ShouldBe(expectedTotal);
            basket.Tax.ShouldBe(0m);
            var pass1ShippingDiscount = basket.LineItems.Where(li => li.IsShippingDiscount()).Sum(li => Math.Abs(li.Amount));
            (basket.Shipping - pass1ShippingDiscount).ShouldBe(expectedNetShipping);

            var pass2 = await checkoutDiscountService.RefreshPromotionalDiscountsAsync(basket, "GB");
            pass2.Success.ShouldBeTrue();
            basket.Total.ShouldBe(expectedTotal);
            basket.Tax.ShouldBe(0m);
            var pass2ShippingDiscount = basket.LineItems.Where(li => li.IsShippingDiscount()).Sum(li => Math.Abs(li.Amount));
            (basket.Shipping - pass2ShippingDiscount).ShouldBe(expectedNetShipping);

            Address CreateGbAddress() => new()
            {
                Name = "B2B Buyer",
                Email = "b2b-free-ship@exempt.co.uk",
                AddressOne = "1 Commerce Way",
                TownCity = "Manchester",
                PostalCode = "M1 1AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            };

            var session = new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = CreateGbAddress(),
                ShippingAddress = CreateGbAddress(),
                ShippingSameAsBilling = true
            };

            var invoiceResult = await invoiceService.CreateOrderFromBasketAsync(basket, session);
            invoiceResult.Success.ShouldBeTrue(string.Join("; ", invoiceResult.Messages.Select(m => m.Message)));
            var invoice = invoiceResult.ResultObject!;

            invoice.Total.ShouldBe(expectedTotal);
            invoice.Tax.ShouldBe(0m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.ShippingPricesIncludeTax = prevShipInc;
            runtime.Merchello.HomeTaxCountryCode = prevHomeCountry;
            runtime.Merchello.DefaultShippingCountry = prevDefaultCountry;
            runtime.Merchello.StoreCurrencyCode = prevStoreCurrency;
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Merchello.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing src/Merchello.sln.");
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return handler(request, body);
        }
    }
}
