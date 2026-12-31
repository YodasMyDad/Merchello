using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Regression tests covering Phase 1 P0 security, shipping rule unification,
/// digital product & tax/discount math, and stock/hold integrity fixes.
/// </summary>
[Collection("Integration Tests")]
public class CheckoutPhase1SecurityAndIntegrityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;
    private readonly IInvoiceEditService _invoiceEditService;
    private readonly IPaymentService _paymentService;
    private readonly ILineItemService _lineItemService;
    private readonly ICurrencyService _currencyService;
    private readonly IDiscountEngine _discountEngine;
    private readonly LineItemFactory _lineItemFactory;

    public CheckoutPhase1SecurityAndIntegrityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();

        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _invoiceEditService = fixture.GetService<IInvoiceEditService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _lineItemService = fixture.GetService<ILineItemService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _discountEngine = fixture.GetService<IDiscountEngine>();
        _lineItemFactory = fixture.GetService<LineItemFactory>();
    }

    #region Step 1 — Payment Security & Add-on Integrity

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown-method")]
    public async Task ManualPaymentProvider_ProcessPayment_RequiresExplicitKnownMethodAlias(string? methodAlias)
    {
        var provider = new ManualPaymentProvider(_invoiceService);

        var sessionResult = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = methodAlias,
            Amount = 50m,
            Currency = "GBP",
            ReturnUrl = "https://example.test/return",
            CancelUrl = "https://example.test/cancel"
        });
        sessionResult.Success.ShouldBeFalse();

        var processResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = methodAlias,
            Amount = 50m
        });
        processResult.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CheckoutPaymentsOrchestration_ProcessDirectPayment_BlocksBackofficeManualMethod()
    {
        var realManualProvider = new ManualPaymentProvider(_invoiceService);
        var registeredManual = new RegisteredPaymentProvider(
            realManualProvider,
            new PaymentProviderSetting
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                IsEnabled = true
            });

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredManual);

        var orchestration = CreateOrchestrationService();

        var result = await orchestration.ProcessDirectPaymentAsync(new ProcessDirectPaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.Manual,
            FormData = new Dictionary<string, string> { ["paymentMethod"] = "cash" }
        });

        result.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var payload = result.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        payload.Success.ShouldBeFalse();
        payload.ErrorMessage.ShouldNotBeNull();
    }

    [Fact]
    public async Task CheckoutPaymentsOrchestration_InitiatePayment_BlocksMethodDisabledForStorefront()
    {
        var realManualProvider = new ManualPaymentProvider(_invoiceService);
        var providerSetting = new PaymentProviderSetting
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            IsEnabled = true
        };
        providerSetting.SetMethodSettings(
        [
            new PaymentMethodSetting
            {
                MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
                IsEnabled = false,
                ShowInCheckout = false
            }
        ]);
        var registeredManual = new RegisteredPaymentProvider(realManualProvider, providerSetting);

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredManual);

        var (basket, session) = await SeedSinglePhysicalProductBasketAsync(stock: 5);
        await PersistBasketAndSessionAsync(basket, session);

        var orchestration = CreateOrchestrationService();

        var result = await orchestration.InitiatePaymentAsync(new InitiatePaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            ReturnUrl = "https://example.test/return",
            CancelUrl = "https://example.test/cancel"
        });

        result.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var payload = result.Payload.ShouldBeOfType<PaymentSessionResultDto>();
        payload.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task PaymentService_RecordPayment_KeepsGatewayMoneyAndLeavesInvoiceCancelled()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        invoice.IsCancelled = true;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "txn_cancelled_1",
            Amount = 100m
        });

        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        var stored = await _fixture.DbContext.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
        stored.IsCancelled.ShouldBeTrue();
        stored.Payments!.Single().TransactionId.ShouldBe("txn_cancelled_1");
    }

    [Fact]
    public async Task InvoiceEditService_PreviewAddProduct_UsesDatabaseAddonPriceInsteadOfTamperedClientPrice()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);
        var warehouse = builder.CreateWarehouse("Main Warehouse", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = builder.CreateInvoice(total: 50m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, name: "Existing Item", quantity: 1, amount: 50m, taxRate: 0m);

        var productRoot = builder.CreateProductRoot("Custom Shirt", taxGroup);
        var product = builder.CreateProduct("Custom Shirt - M", productRoot, price: 40m);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);

        var optionFactory = new ProductOptionFactory();
        var addonOption = optionFactory.CreateEmpty();
        addonOption.Name = "Monogram";
        addonOption.IsVariant = false;
        var addonValue = optionFactory.CreateEmptyValue();
        addonValue.Name = "Gold Stitch";
        addonValue.PriceAdjustment = 15m;
        addonOption.ProductOptionValues = [addonValue];
        productRoot.ProductOptions = [addonOption];

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var preview = await _invoiceEditService.PreviewInvoiceEditAsync(invoice.Id, new EditInvoiceDto
        {
            ProductsToAdd =
            [
                new AddProductToOrderDto
                {
                    WarehouseId = warehouse.Id,
                    ShippingOptionId = shippingOption.Id,
                    ProductId = product.Id,
                    Quantity = 1,
                    Addons =
                    [
                        new OrderAddonDto
                        {
                            OptionId = addonOption.Id,
                            OptionValueId = addonValue.Id,
                            Name = "Monogram: Gold Stitch",
                            PriceAdjustment = -999m // Tampered negative price from client
                        }
                    ]
                }
            ]
        });

        preview.ShouldNotBeNull();
        // Existing 50 + Product 40 + Real DB Addon 15 = 105 (NOT 50 + 40 - 999)
        preview!.SubTotal.ShouldBe(105m);
    }

    #endregion

    #region Step 2 — Shipping Rules, Postcodes & Product Restrictions

    [Fact]
    public void ShippingCostResolver_NullFixedCostWithCountryCosts_ReturnsNullForUnlistedCountry()
    {
        var resolver = new ShippingCostResolver();
        var option = new ShippingOption
        {
            Name = "US Only Flat Rate",
            ProviderKey = "flat-rate",
            FixedCost = null
        };
        option.SetShippingCosts([new ShippingCost { CountryCode = "US", Cost = 10m }]);

        resolver.GetTotalShippingCost(option, "US", null).ShouldBe(10m);
        resolver.GetTotalShippingCost(option, "GB", null).ShouldBeNull();
    }

    [Fact]
    public void ShippingCostResolver_EvaluatesPostcodeBlockAndSurchargeRules()
    {
        var resolver = new ShippingCostResolver();
        var option = new ShippingOption
        {
            Name = "UK Courier",
            ProviderKey = "flat-rate",
            FixedCost = 5m
        };
        option.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                CountryCode = "GB",
                Pattern = "ZE",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Block
            },
            new ShippingPostcodeRule
            {
                CountryCode = "GB",
                Pattern = "IV21-IV28",
                MatchType = PostcodeMatchType.OutcodeRange,
                Action = PostcodeRuleAction.Surcharge,
                Surcharge = 12.50m
            }
        ]);

        resolver.GetTotalShippingCost(option, "GB", null, postalCode: "SW1A 1AA").ShouldBe(5m);
        resolver.GetTotalShippingCost(option, "GB", null, postalCode: "ZE1 0AA").ShouldBeNull();
        resolver.GetTotalShippingCost(option, "GB", null, postalCode: "IV24 3AA").ShouldBe(17.50m);
    }

    [Fact]
    public async Task CheckoutService_InitializeCheckout_EnforcesPostcodeBlockAndSurcharge()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);
        var warehouse = builder.CreateWarehouse("UK Warehouse", "GB");
        builder.AddServiceRegion(warehouse, "GB");

        var option = builder.CreateShippingOption("Standard UK", warehouse, fixedCost: 5m);
        option.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                CountryCode = "GB",
                Pattern = "ZE",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Block
            },
            new ShippingPostcodeRule
            {
                CountryCode = "GB",
                Pattern = "HS",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Surcharge,
                Surcharge = 10m
            }
        ]);

        var productRoot = builder.CreateProductRoot("Widget", taxGroup);
        var product = builder.CreateProduct("Widget - Default", productRoot, price: 25m);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        // Surcharge postcode (HS1 2AA) -> 5 + 10 = 15
        var surchargeInit = await _checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            PostalCode = "HS1 2AA",
            AutoSelectShipping = true
        });
        surchargeInit.Success.ShouldBeTrue();
        surchargeInit.ResultObject!.CombinedShippingTotal.ShouldBe(15m);

        // Blocked postcode (ZE1 0AA) -> option excluded
        var blockedInit = await _checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = surchargeInit.ResultObject.Basket,
            CountryCode = "GB",
            PostalCode = "ZE1 0AA",
            AutoSelectShipping = true
        });
        blockedInit.Success.ShouldBeTrue();
        blockedInit.ResultObject!.GroupingResult.Groups[0].AvailableShippingOptions.ShouldBeEmpty();
    }

    [Fact]
    public async Task CheckoutService_GetOrderGroups_RespectsProductExcludedShippingOptions()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("No Tax", 0m);
        var warehouse = builder.CreateWarehouse("UK Warehouse", "GB");
        builder.AddServiceRegion(warehouse, "GB");

        var standard = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var fragileBlocked = builder.CreateShippingOption("Envelope Post", warehouse, fixedCost: 2m);

        var productRoot = builder.CreateProductRoot("Glass Vase", taxGroup);
        var product = builder.CreateProduct("Glass Vase - Default", productRoot, price: 50m);
        product.ShippingRestrictionMode = ShippingRestrictionMode.ExcludeList;
        product.ExcludedShippingOptions = [fragileBlocked];
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        basket.LineItems.Add(_checkoutService.CreateLineItem(product, 1));
        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            ShippingAddress = new AddressFactory().CreateFromFormData("A", "B", "1 High St", null, "London", "SW1A 1AA", "GB")
        };

        var groupsResult = await _checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = session
        });

        groupsResult.Success.ShouldBeTrue();
        var options = groupsResult.Groups.Single().AvailableShippingOptions;
        options.ShouldContain(o => o.ShippingOptionId == standard.Id);
        options.ShouldNotContain(o => o.ShippingOptionId == fragileBlocked.Id);
    }

    [Fact]
    public void CheckoutValidator_RequiresShippingAddressWhenNotSameAsBilling_AndPreservesMultiGroupWarehouseSelections()
    {
        var validator = new CheckoutValidator(Options.Create(new CheckoutSettings()));

        var errors = validator.ValidateAddressRequest(new SaveAddressesRequestDto
        {
            Email = "buyer@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Jane Doe",
                AddressOne = "1 High St",
                TownCity = "London",
                CountryCode = "GB",
                PostalCode = "SW1A 1AA"
            },
            ShippingSameAsBilling = false,
            ShippingAddress = null
        });

        errors.ShouldContainKey("shippingAddress");

        var sharedWarehouseId = Guid.NewGuid();
        var group1Id = Guid.NewGuid();
        var group2Id = Guid.NewGuid();
        var opt1 = new ShippingOptionInfo { ShippingOptionId = Guid.NewGuid(), Name = "Std", Cost = 5m };
        var opt2 = new ShippingOptionInfo { ShippingOptionId = Guid.NewGuid(), Name = "Freight", Cost = 25m };

        var groups = new List<OrderGroup>
        {
            new() { GroupId = group1Id, WarehouseId = sharedWarehouseId, GroupName = "G1", AvailableShippingOptions = [opt1] },
            new() { GroupId = group2Id, WarehouseId = sharedWarehouseId, GroupName = "G2", AvailableShippingOptions = [opt2] }
        };

        var augmented = validator.AugmentShippingSelections(groups, new Dictionary<Guid, string>
        {
            [group1Id] = opt1.SelectionKey,
            [group2Id] = opt2.SelectionKey
        });

        augmented[group1Id].ShouldBe(opt1.SelectionKey);
        augmented[group2Id].ShouldBe(opt2.SelectionKey);
        augmented.ShouldNotContainKey(sharedWarehouseId);
    }

    #endregion

    #region Step 3 — Digital Products, Tax & Discount Math

    [Fact]
    public async Task CheckoutService_BasketHasDigitalProducts_DetectsDigitalVariant_AndInitializeAllowsGuestLoad()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        var digitalRoot = builder.CreateProductRoot("E-Book", taxGroup);
        digitalRoot.IsDigitalProduct = true;
        var digitalVariant = builder.CreateProduct("E-Book PDF", digitalRoot, price: 15m);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        basket.CustomerId = null; // Guest shopper
        basket.LineItems.Add(_checkoutService.CreateLineItem(digitalVariant, 1));
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var hasDigital = await _checkoutService.BasketHasDigitalProductsAsync(new BasketHasDigitalProductsParameters
        {
            Basket = basket
        });
        hasDigital.ShouldBeTrue();

        // Guest must be able to load checkout so they can sign in or create an account before payment
        var initResult = await _checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true
        });
        initResult.Success.ShouldBeTrue();
        initResult.ResultObject.ShouldNotBeNull();
        initResult.ResultObject!.GroupingResult.Groups.ShouldBeEmpty();
    }

    [Fact]
    public void LineItemService_PromotionalApplyAfterTax_DoesNotDoubleDivideTax()
    {
        // £100 product @ 20% VAT = £120 gross.
        // DiscountEngine already converted £24 after-tax off -> £20 pre-tax FixedAmount.
        var product = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(), "Product", "SKU-1", 100m, 0m, 1, isTaxable: true, taxRate: 20m);
        product.LineItemType = LineItemType.Product;

        var promoDiscount = _lineItemFactory.CreateDiscountLineItem(
            name: "£24 off inc VAT",
            sku: "DISCOUNT-PROMO",
            amount: -20m,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountId] = Guid.NewGuid().ToString(),
                [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                [Constants.ExtendedDataKeys.DiscountValue] = 20m,
                [Constants.ExtendedDataKeys.ApplyAfterTax] = "True",
                ["PromotionalDiscountValueType"] = nameof(DiscountValueType.FixedAmount),
                ["PromotionalDiscountValue"] = "24"
            });

        var result = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [product, promoDiscount],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false
        });

        // Must apply £20 pre-tax (NOT £20 / 1.20 = £16.67)
        result.Discount.ShouldBe(20m);
        result.AdjustedSubTotal.ShouldBe(80m);
        result.Tax.ShouldBe(16m); // 20% of 80
        result.Total.ShouldBe(96m); // £120 - £24 = £96 exact
    }

    [Fact]
    public void LineItemService_FreeShippingDiscount_ReducesShippingAndShippingTaxOnly()
    {
        // Product £10 @ 20% VAT, Shipping £15 @ 20% VAT, FreeShipping discount £15.
        // Product subtotal < shipping cost also proves shipping discount is NOT capped at product subtotal.
        var product = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(), "Sticker", "STICKER-1", 10m, 0m, 1, isTaxable: true, taxRate: 20m);
        product.LineItemType = LineItemType.Product;

        var freeShipping = _lineItemFactory.CreateDiscountLineItem(
            name: "Free Shipping",
            sku: "DISCOUNT-FREESHIP",
            amount: -15m,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountId] = Guid.NewGuid().ToString(),
                [Constants.ExtendedDataKeys.DiscountCategory] = nameof(DiscountCategory.FreeShipping),
                [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                [Constants.ExtendedDataKeys.DiscountValue] = 15m
            });

        var result = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [product, freeShipping],
            ShippingAmount = 15m,
            CurrencyCode = "GBP",
            IsShippingTaxable = true,
            ShippingTaxRate = 20m
        });

        result.SubTotal.ShouldBe(10m);
        result.AdjustedSubTotal.ShouldBe(10m); // Product subtotal untouched
        result.ShippingDiscount.ShouldBe(15m);
        result.Discount.ShouldBe(15m);
        result.NetShipping.ShouldBe(0m);
        result.Tax.ShouldBe(2m); // 20% of £10 product ONLY (zero shipping tax)
        result.Total.ShouldBe(12m);
    }

    [Fact]
    public async Task CheckoutService_CalculateBasket_EmptyTaxGroupIdStaysNonTaxable()
    {
        var basket = _checkoutService.CreateBasket("GBP");
        var nonTaxableItem = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(), "Gift Voucher", "GIFT-1", 50m, 0m, 1, isTaxable: false, taxRate: 0m);
        nonTaxableItem.LineItemType = LineItemType.Product;
        nonTaxableItem.TaxGroupId = Guid.Empty;
        basket.LineItems.Add(nonTaxableItem);

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 0m
        });

        nonTaxableItem.IsTaxable.ShouldBeFalse();
        basket.Tax.ShouldBe(0m);
    }

    [Fact]
    public void LineItemTaxCalculationExtensions_BuildDiscountedTaxableLineItems_PassesNetDiscountedAmountsToExternalTax()
    {
        var product = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(), "Jacket", "JKT-1", 100m, 0m, 2, isTaxable: true, taxRate: 15m);
        product.LineItemType = LineItemType.Product;

        var orderDiscount = _lineItemFactory.CreateDiscountLineItem(
            name: "$40 Off",
            sku: "DISC-40",
            amount: -40m,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                [Constants.ExtendedDataKeys.DiscountValue] = 40m
            });

        var taxableLines = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            [product, orderDiscount],
            _currencyService,
            "USD");

        taxableLines.Count.ShouldBe(1);
        // Gross = 200, discount = 40 -> net = 160 across qty 2 -> unit amount = 80
        taxableLines[0].Amount.ShouldBe(80m);
        (taxableLines[0].Amount * taxableLines[0].Quantity).ShouldBe(160m);
    }

    [Fact]
    public async Task DiscountEngine_FreeShipping_AllowedOptions_FailsClosedWhenDynamicCarrierPresent()
    {
        var allowedFlatOptionId = Guid.NewGuid();
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Free Standard Shipping",
            Status = DiscountStatus.Active,
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        discount.SetFreeShippingConfig(new DiscountFreeShippingConfig
        {
            CountryScope = FreeShippingCountryScope.AllCountries,
            AllowedShippingOptionIds = System.Text.Json.JsonSerializer.Serialize(new[] { allowedFlatOptionId })
        });

        // Multi-warehouse basket: Group 1 has allowed flat option, Group 2 has dynamic carrier sentinel (Guid.Empty)
        var context = new DiscountContext
        {
            SubTotal = 100m,
            ShippingTotal = 25m,
            CurrencyCode = "USD",
            SelectedShippingOptionId = allowedFlatOptionId,
            SelectedShippingOptionIds = [allowedFlatOptionId, Guid.Empty],
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    Sku = "ITEM-1",
                    Quantity = 1,
                    UnitPrice = 100m,
                    LineTotal = 100m
                }
            ]
        };

        var result = await _discountEngine.CalculateAsync(discount, context);

        result.Success.ShouldBeTrue();
        result.ShippingDiscountAmount.ShouldBe(0m);
    }

    #endregion

    #region Step 4 — Stock Retry, Atomic Deferred Notifications & Post-Purchase Holds

    [Fact]
    public async Task CheckoutPaymentsOrchestration_InitiatePayment_LastUnitInStock_SucceedsOnRetryAfterBasketEdit()
    {
        ConfigureHostedFieldsManualProvider();
        var (basket, session) = await SeedSinglePhysicalProductBasketAsync(stock: 1);
        await PersistBasketAndSessionAsync(basket, session);

        var orchestration = CreateOrchestrationService();

        // First attempt creates unpaid invoice and reserves the ONLY remaining unit in stock
        var first = await orchestration.InitiatePaymentAsync(new InitiatePaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.Manual,
            ReturnUrl = "https://example.test/return",
            CancelUrl = "https://example.test/cancel"
        });
        first.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var firstPayload = first.Payload.ShouldBeOfType<PaymentSessionResultDto>();
        firstPayload.Success.ShouldBeTrue();

        // Simulate basket edit so GetUnpaidInvoiceForBasketAsync returns null (stale invoice must be superseded)
        basket.DateUpdated = DateTime.UtcNow.AddSeconds(5);
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;

        // Second attempt must NOT self-lock on the customer's own reserved last unit
        var second = await orchestration.InitiatePaymentAsync(new InitiatePaymentDto
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            MethodAlias = Constants.PaymentProviders.Aliases.Manual,
            ReturnUrl = "https://example.test/return",
            CancelUrl = "https://example.test/cancel"
        });
        second.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var secondPayload = second.Payload.ShouldBeOfType<PaymentSessionResultDto>();
        secondPayload.Success.ShouldBeTrue();
        secondPayload.InvoiceId.ShouldNotBeNull();
        secondPayload.InvoiceId.ShouldNotBe(firstPayload.InvoiceId);
    }

    [Fact]
    public void PaymentPostPurchaseHandler_PriorityRunsBeforeFulfilmentSubmissionHandler()
    {
        var postPurchaseAttr = (NotificationHandlerPriorityAttribute?)Attribute.GetCustomAttribute(
            typeof(PaymentPostPurchaseHandler),
            typeof(NotificationHandlerPriorityAttribute));
        var fulfilmentAttr = (NotificationHandlerPriorityAttribute?)Attribute.GetCustomAttribute(
            typeof(FulfilmentOrderSubmissionHandler),
            typeof(NotificationHandlerPriorityAttribute));

        postPurchaseAttr.ShouldNotBeNull();
        fulfilmentAttr.ShouldNotBeNull();
        postPurchaseAttr!.Priority.ShouldBeLessThan(fulfilmentAttr!.Priority);
    }

    [Fact]
    public async Task FulfilmentHoldReleaseHandler_SubmitsPaidOrderWhenReleasedFromOnHoldToReadyToFulfill()
    {
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetInvoicePaymentStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var fulfilmentSubmissionMock = new Mock<IFulfilmentSubmissionService>();
        fulfilmentSubmissionMock
            .Setup(x => x.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Order>());

        var handler = new FulfilmentHoldReleaseHandler(
            paymentServiceMock.Object,
            fulfilmentSubmissionMock.Object,
            NullLogger<FulfilmentHoldReleaseHandler>.Instance);

        var order = new Order
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            WarehouseId = Guid.NewGuid(),
            Status = OrderStatus.ReadyToFulfill
        };

        await handler.HandleAsync(
            new OrderStatusChangedNotification(order, OrderStatus.OnHold, OrderStatus.ReadyToFulfill),
            CancellationToken.None);

        fulfilmentSubmissionMock.Verify(
            x => x.SubmitOrderAsync(
                It.Is<SubmitFulfilmentOrderParameters>(p =>
                    p.OrderId == order.Id &&
                    p.Source == FulfilmentSubmissionSource.PaymentCreated &&
                    p.RequirePaidInvoice),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PostPurchaseUpsellService_SkipUpsells_RejectsManualReviewFlaggedInvoice()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        var invoice = builder.CreateInvoice(total: 100m);
        invoice.ExtendedData["PostPurchaseNeedsReview"] = true;
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.OnHold);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = _fixture.GetService<IPostPurchaseUpsellService>();
        var skipResult = await service.SkipUpsellsAsync(invoice.Id);

        skipResult.Success.ShouldBeFalse();
        var reloaded = await _invoiceService.GetInvoiceAsync(invoice.Id);
        reloaded!.Orders!.Single(o => o.Id == order.Id).Status.ShouldBe(OrderStatus.OnHold);
    }

    #endregion

    #region Helpers

    private CheckoutPaymentsOrchestrationService CreateOrchestrationService()
    {
        var mediaServiceMock = new Mock<IMediaService>();
        var mediaUrlGenerators = new MediaUrlGeneratorCollection(() => []);
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.IsLoggedIn()).Returns(false);

        var savedPaymentMethodService = _fixture.GetService<ISavedPaymentMethodService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var storefrontContextService = _fixture.GetService<IStorefrontContextService>();
        var httpContextAccessor = _fixture.GetService<IHttpContextAccessor>();

        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            customerService,
            _fixture.GetService<IPostPurchaseUpsellService>(),
            mediaServiceMock.Object,
            mediaUrlGenerators,
            memberManagerMock.Object,
            httpContextAccessor,
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

        var expressService = new CheckoutExpressPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<IBasketCalculationService>(),
            customerService,
            storefrontContextService,
            _currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            memberManagerMock.Object,
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<Merchello.Core.Checkout.Factories.BasketFactory>(),
            _fixture.GetService<Merchello.Core.Accounting.Factories.LineItemFactory>(),
            guardService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            httpContextAccessor,
            new Mock<ILogger<CheckoutExpressPaymentService>>().Object);

        var savedService = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            customerService,
            memberManagerMock.Object,
            guardService,
            new Mock<ILogger<CheckoutSavedPaymentService>>().Object);

        return new CheckoutPaymentsOrchestrationService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            savedPaymentMethodService,
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            customerService,
            storefrontContextService,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            memberManagerMock.Object,
            httpContextAccessor,
            guardService,
            expressService,
            savedService,
            _fixture.GetService<ILogger<CheckoutPaymentsOrchestrationService>>());
    }

    private void ConfigureHostedFieldsManualProvider()
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = Constants.PaymentProviders.Aliases.Manual,
            DisplayName = "Test Manual",
            SupportsRefunds = true
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = Constants.PaymentProviders.Aliases.Manual,
                DisplayName = "Card Test",
                IntegrationType = PaymentIntegrationType.HostedFields,
                ShowInCheckoutByDefault = true
            }
        ]);
        providerMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentRequest req, CancellationToken _) => PaymentSessionResult.HostedFields(
                providerAlias: Constants.PaymentProviders.Aliases.Manual,
                methodAlias: req.MethodAlias ?? Constants.PaymentProviders.Aliases.Manual,
                sessionId: $"sess_{req.InvoiceId:N}",
                adapterUrl: "/App_Plugins/Merchello/js/checkout/adapters/test.js",
                jsSdkUrl: "https://example.test/sdk.js",
                sdkConfig: new Dictionary<string, object>()));

        var registered = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting
            {
                ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
                IsEnabled = true
            });

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(Constants.PaymentProviders.Aliases.Manual, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
    }

    private async Task<(Basket Basket, CheckoutSession Session)> SeedSinglePhysicalProductBasketAsync(int stock)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UK Warehouse", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        option.SetShippingCosts([new ShippingCost { ShippingOptionId = option.Id, CountryCode = "GB", Cost = 5m }]);

        var taxGroup = builder.CreateTaxGroup("Standard VAT", 20m);
        var productRoot = builder.CreateProductRoot("Limited Edition Item", taxGroup);
        var product = builder.CreateProduct("Limited Edition Item - One", productRoot, price: 50m);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: stock, trackStock: true);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("GBP");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB"
        });

        var address = builder.CreateTestAddress(email: "buyer@example.com", countryCode: "GB", firstName: "Jane", lastName: "Buyer");
        basket.BillingAddress = address;
        basket.ShippingAddress = address;

        var shippingService = _fixture.GetService<IShippingService>();
        var shippingResult = await shippingService.GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = address
        });

        var group = shippingResult.WarehouseGroups.Single();
        var selectedOpt = group.AvailableShippingOptions.Single();

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = address,
            ShippingAddress = address,
            ShippingSameAsBilling = true,
            CurrentStep = CheckoutStep.Payment,
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [group.GroupId] = SelectionKeyExtensions.ForShippingOption(selectedOpt.ShippingOptionId)
            }
        };

        return (basket, session);
    }

    private async Task PersistBasketAndSessionAsync(Basket basket, CheckoutSession session)
    {
        _fixture.DbContext.Baskets.Add(basket);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        await _checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = session.BillingAddress,
            Shipping = session.ShippingAddress,
            SameAsBilling = session.ShippingSameAsBilling
        });
        await _checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = basket.Id,
            Selections = session.SelectedShippingOptions
        });
        await _checkoutSessionService.SetCurrentStepAsync(basket.Id, CheckoutStep.Payment);
        _fixture.MockHttpContext.HttpContext!.Items["merchello:Basket"] = basket;
    }

    #endregion
}
