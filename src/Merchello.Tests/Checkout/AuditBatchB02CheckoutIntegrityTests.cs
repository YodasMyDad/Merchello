using System.Net;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Providers.BuiltIn;
using Merchello.Core.Discounts.Providers.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

[Collection("Integration Tests")]
public class AuditBatchB02CheckoutIntegrityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutDiscountService _checkoutDiscountService;
    private readonly IInvoiceService _invoiceService;
    private readonly IDiscountService _discountService;
    private readonly IPriceListService _priceListService;
    private readonly ICustomerSegmentService _customerSegmentService;

    public AuditBatchB02CheckoutIntegrityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _checkoutService = _fixture.GetService<ICheckoutService>();
        _checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
        _invoiceService = _fixture.GetService<IInvoiceService>();
        _discountService = _fixture.GetService<IDiscountService>();
        _priceListService = _fixture.GetService<IPriceListService>();
        _customerSegmentService = _fixture.GetService<ICustomerSegmentService>();
    }

    [Fact]
    public async Task S04_01_UpdateQuantityAndRemove_OnAddonLineItem_RejectedAndInvoiceNormalizesTamperedAddonQty()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);

        var rootWithAddon = dataBuilder.CreateProductRoot("Base Widget", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(rootWithAddon, warehouse);
        var productWithAddon = dataBuilder.CreateProduct("Base Widget", rootWithAddon, price: 20m);
        dataBuilder.CreateProductWarehouse(productWithAddon, warehouse, stock: 100);

        var optionFactory = new ProductOptionFactory();
        var requiredOption = optionFactory.CreateEmpty();
        requiredOption.Name = "Mandatory Fee";
        requiredOption.Alias = "mandatory-fee";
        requiredOption.IsVariant = false;
        requiredOption.IsRequired = true;
        requiredOption.InputType = OptionInputType.Select;

        var feeValue = optionFactory.CreateEmptyValue();
        feeValue.Name = "Core Deposit";
        feeValue.PriceAdjustment = 5m;
        requiredOption.ProductOptionValues = [feeValue];
        rootWithAddon.ProductOptions = [requiredOption];

        var expensiveRoot = dataBuilder.CreateProductRoot("Expensive Gear", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(expensiveRoot, warehouse);
        var expensiveProduct = dataBuilder.CreateProduct("Expensive Gear", expensiveRoot, price: 475m);
        dataBuilder.CreateProductWarehouse(expensiveProduct, warehouse, stock: 100);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var discountResult = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "10% Off Order",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = "SAVE10B02",
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        discountResult.Success.ShouldBeTrue();

        var addResult1 = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = productWithAddon.Id,
            Quantity = 1,
            Addons = [new AddonSelectionDto { OptionId = requiredOption.Id, ValueId = feeValue.Id }]
        });
        addResult1.Success.ShouldBeTrue();

        var addResult2 = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = expensiveProduct.Id,
            Quantity = 1
        });
        addResult2.Success.ShouldBeTrue();

        var basket = await _checkoutService.GetBasket(new GetBasketParameters());
        basket.ShouldNotBeNull();
        var addonLine = basket.LineItems.Single(li => li.LineItemType == LineItemType.Addon);
        addonLine.Quantity.ShouldBe(1);

        // 1. Direct quantity manipulation on add-on must be rejected and leave DB quantity untouched
        await _checkoutService.UpdateLineItemQuantity(addonLine.Id, 1000, "US");
        var afterUpdate = await _checkoutService.GetBasket(new GetBasketParameters());
        afterUpdate!.Errors.ShouldNotBeEmpty();
        afterUpdate.LineItems.Single(li => li.Id == addonLine.Id).Quantity.ShouldBe(1);

        // 2. Direct removal of required add-on must be rejected and keep add-on attached
        afterUpdate.Errors.Clear();
        await _checkoutService.RemoveLineItem(addonLine.Id, "US");
        var afterRemove = await _checkoutService.GetBasket(new GetBasketParameters());
        afterRemove!.Errors.ShouldNotBeEmpty();
        afterRemove.LineItems.ShouldContain(li => li.Id == addonLine.Id);

        // 3. Apply SAVE10B02 and simulate a tampered basket reaching CreateOrderFromBasketAsync with addon.Quantity = 1000
        afterRemove.Errors.Clear();
        var freshBasket = (await _checkoutService.GetBasket(new GetBasketParameters()))!;
        var applyDiscount = await _checkoutDiscountService.ApplyDiscountCodeAsync(freshBasket, "SAVE10B02", "US");
        applyDiscount.Success.ShouldBeTrue();
        freshBasket = applyDiscount.ResultObject!;

        freshBasket.LineItems.Single(li => li.LineItemType == LineItemType.Addon).Quantity = 1000;

        var session = new CheckoutSession
        {
            BasketId = freshBasket.Id,
            BillingAddress = CreateUsAddress("buyer@example.com"),
            ShippingAddress = CreateUsAddress("buyer@example.com"),
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [warehouse.Id] = $"so:{shippingOption.Id}"
            }
        };

        var orderResult = await _invoiceService.CreateOrderFromBasketAsync(freshBasket, session);
        orderResult.Success.ShouldBeTrue(string.Join("; ", orderResult.Messages.Select(m => m.Message)));
        var invoice = orderResult.ResultObject!;

        // True goods subtotal = $20 + $5 + $475 = $500; 10% discount = $50; Total = $450 (NOT $0!)
        invoice.SubTotal.ShouldBe(500m);
        invoice.Discount.ShouldBe(50m);
        invoice.Total.ShouldBe(450m);

        // 4. Even if a tampered basket omits the required add-on entirely, CreateOrderFromBasketAsync must reject it
        var tamperedBasket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            BillingAddress = CreateUsAddress("buyer2@example.com"),
            ShippingAddress = CreateUsAddress("buyer2@example.com"),
            LineItems =
            [
                _checkoutService.CreateLineItem(productWithAddon, 1)
            ]
        };
        var tamperedSession = new CheckoutSession
        {
            BasketId = tamperedBasket.Id,
            BillingAddress = CreateUsAddress("buyer2@example.com"),
            ShippingAddress = CreateUsAddress("buyer2@example.com"),
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [warehouse.Id] = $"so:{shippingOption.Id}"
            }
        };

        var missingRequiredResult = await _invoiceService.CreateOrderFromBasketAsync(tamperedBasket, tamperedSession);
        missingRequiredResult.Success.ShouldBeFalse();
        missingRequiredResult.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("Mandatory Fee", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task S04_02_InvoicePaymentMethodParity_BlocksMethodSwapAndRefreshesDiscountsForSavedPayment()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var root = dataBuilder.CreateProductRoot("Desk", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        var product = dataBuilder.CreateProduct("Desk", root, price: 100m);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            BillingAddress = CreateUsAddress("swap@example.com"),
            ShippingAddress = CreateUsAddress("swap@example.com"),
            LineItems = [_checkoutService.CreateLineItem(product, 1)]
        };

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            BillingAddress = CreateUsAddress("swap@example.com"),
            ShippingAddress = CreateUsAddress("swap@example.com"),
            SelectedPaymentProviderAlias = "manual",
            SelectedPaymentMethodAlias = "bank-transfer",
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                [warehouse.Id] = $"so:{shippingOption.Id}"
            }
        };

        var invoiceResult = await _invoiceService.CreateOrderFromBasketAsync(basket, session);
        invoiceResult.Success.ShouldBeTrue();
        var invoice = invoiceResult.ResultObject!;

        // Invoice must persist pricing provider and method aliases
        invoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutPaymentProviderAlias].ToString().ShouldBe("manual");
        invoice.ExtendedData[Constants.ExtendedDataKeys.CheckoutPaymentMethodAlias].ToString().ShouldBe("bank-transfer");

        var guardService = new CheckoutPaymentGuardService(
            _fixture.GetService<IPaymentService>(),
            _checkoutService,
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IMemberManager>(),
            _fixture.GetService<IHttpContextAccessor>(),
            Mock.Of<ILogger<CheckoutPaymentGuardService>>(),
            Mock.Of<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>());

        // Matching provider & method passes
        guardService.ValidateInvoicePaymentMethodParity(invoice, "manual", "bank-transfer").ShouldBeNull();

        // Swapping provider or method is blocked
        guardService.ValidateInvoicePaymentMethodParity(invoice, "stripe", "cards").ShouldNotBeNull();
        guardService.ValidateInvoicePaymentMethodParity(invoice, "manual", "purchase-order").ShouldNotBeNull();

        // ProcessSavedPaymentAsync must block explicit InvoiceId priced for another provider
        // AND must invoke RefreshPromotionalDiscountsAsync when switching method without InvoiceId
        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("saved@example.com", "Saved", "Buyer");
        customer.MemberKey = memberKey;
        await dataBuilder.SaveChangesAsync();

        var savedMethod = new SavedPaymentMethod
        {
            Id = Guid.NewGuid(),
            CustomerId = customer.Id,
            ProviderAlias = "stripe",
            MethodType = SavedPaymentMethodType.Card,
            ProviderMethodId = "pm_test_123",
            DisplayLabel = "Visa 4242",
            ExpiryMonth = 12,
            ExpiryYear = DateTime.UtcNow.Year + 2
        };

        var memberIdentity = new MemberIdentityUser(1) { Key = memberKey, Email = "saved@example.com", UserName = "saved@example.com" };
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(memberIdentity);

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(s => s.GetPaymentMethodAsync(savedMethod.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(savedMethod);

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                MethodType = PaymentMethodTypes.Cards,
                IntegrationType = PaymentIntegrationType.DirectForm
            }
        ]);
        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true, IsVaultingEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(pm => pm.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var discountServiceMock = new Mock<ICheckoutDiscountService>();
        discountServiceMock
            .Setup(d => d.RefreshPromotionalDiscountsAsync(It.IsAny<Basket>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket b, string? _, CancellationToken _) => new CrudResult<Basket> { ResultObject = b });

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutServiceMock
            .Setup(c => c.CalculateBasketAsync(It.IsAny<CalculateBasketParameters>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        checkoutServiceMock
            .Setup(c => c.SaveBasketAsync(It.IsAny<SaveBasketParameters>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(i => i.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);
        invoiceServiceMock
            .Setup(i => i.GetUnpaidInvoiceForBasketAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Invoice?)null);
        invoiceServiceMock
            .Setup(i => i.CreateOrderFromBasketAsync(It.IsAny<Basket>(), It.IsAny<CheckoutSession>(), It.IsAny<InvoiceSource?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync(new CrudResult<Invoice> { Messages = [new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "stop-after-refresh" }] });

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock
            .Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        var savedCheckoutService = new CheckoutSavedPaymentService(
            providerManagerMock.Object,
            _fixture.GetService<IPaymentService>(),
            savedMethodServiceMock.Object,
            invoiceServiceMock.Object,
            checkoutServiceMock.Object,
            _fixture.GetService<ICustomerService>(),
            memberManagerMock.Object,
            guardService,
            Mock.Of<ILogger<CheckoutSavedPaymentService>>(),
            checkoutSessionService: sessionServiceMock.Object,
            checkoutDiscountService: discountServiceMock.Object);

        // 1. Explicit InvoiceId priced for manual/bank-transfer must be rejected for saved stripe/cards
        var swapResult = await savedCheckoutService.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = savedMethod.Id
        });
        swapResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        // 2. Omitting InvoiceId while switching from manual/bank-transfer to saved stripe/cards must refresh discounts
        var refreshResult = await savedCheckoutService.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            SavedPaymentMethodId = savedMethod.Id
        });
        discountServiceMock.Verify(
            d => d.RefreshPromotionalDiscountsAsync(basket, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task S04_04_SpoofedCustomProperties_DoNotMatchDefaultLineItemPropertyDiscountRule()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var root = dataBuilder.CreateProductRoot("Regular Tee", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        var product = dataBuilder.CreateProduct("Regular Tee", root, price: 50m);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Shopper attempts to spoof both a reserved server key and an arbitrary custom property
        var addResult = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = 1,
            CustomProperties = new Dictionary<string, string>
            {
                ["AutoAddedByUpsellRule"] = "spoofed",
                ["IsSubscription"] = "true",
                ["clearance_tier"] = "vip"
            }
        });
        addResult.Success.ShouldBeTrue();

        var basket = (await _checkoutService.GetBasket(new GetBasketParameters()))!;
        var lineItem = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);

        // Reserved server ExtendedData keys must never enter CustomPropertiesJson
        var storedCustomProps = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(lineItem.CustomPropertiesJson);
        storedCustomProps.ContainsKey("AutoAddedByUpsellRule").ShouldBeFalse();
        storedCustomProps.ContainsKey("IsSubscription").ShouldBeFalse();
        storedCustomProps["clearance_tier"].ShouldBe("vip");

        // Configure an automatic discount targeting trusted line-item property clearance_tier=vip
        var ruleNode = new DiscountRuleNode
        {
            NodeType = "Rule",
            RuleAlias = "line-item-property",
            Settings = new Dictionary<string, string>
            {
                ["key"] = "clearance_tier",
                ["operator"] = "equals",
                ["value"] = "vip"
            }
        };
        var discountResult = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Trusted VIP Tier Only",
            Category = DiscountCategory.AmountOffProducts,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            StartsAt = DateTime.UtcNow.AddHours(-1),
            RuleTree = ruleNode
        });
        discountResult.Success.ShouldBeTrue();

        var refreshResult = await _checkoutDiscountService.RefreshPromotionalDiscountsAsync(basket, "US");
        refreshResult.Success.ShouldBeTrue();
        var updatedBasket = refreshResult.ResultObject!;

        // Spoofed CustomProperty must NOT trigger the trusted ExtendedData discount rule
        updatedBasket.Discount.ShouldBe(0m);
        updatedBasket.LineItems.ShouldNotContain(li => li.LineItemType == LineItemType.Discount);

        // Direct rule check: explicit source=customProperty matches CustomProperties, while default requires ExtendedData
        var rule = new LineItemPropertyDiscountRule();
        var ctxItem = new DiscountContextLineItem
        {
            LineItemId = lineItem.Id,
            Sku = lineItem.Sku ?? string.Empty,
            Quantity = 1,
            UnitPrice = 50m,
            LineTotal = 50m,
            ExtendedData = new Dictionary<string, object>(),
            CustomProperties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["clearance_tier"] = "vip" }
        };
        var baseContext = new DiscountContext { CurrencyCode = "USD", SubTotal = 50m, LineItems = [ctxItem] };

        rule.Evaluate(new DiscountRuleEvaluationContext
        {
            Discount = discountResult.ResultObject!,
            DiscountContext = baseContext,
            CandidateLineItems = [ctxItem],
            Settings = new Dictionary<string, string> { ["key"] = "clearance_tier", ["operator"] = "equals", ["value"] = "vip" }
        }).IsMatch.ShouldBeFalse();

        rule.Evaluate(new DiscountRuleEvaluationContext
        {
            Discount = discountResult.ResultObject!,
            DiscountContext = baseContext,
            CandidateLineItems = [ctxItem],
            Settings = new Dictionary<string, string>
            {
                ["key"] = "clearance_tier",
                ["operator"] = "equals",
                ["value"] = "vip",
                ["source"] = "customProperty"
            }
        }).IsMatch.ShouldBeTrue();
    }

    [Fact]
    public async Task S04_11_AddToBasket_AuthenticatedTaxExemptSegmentMemberFirstAdd_AppliesSegmentPriceFreezeAndTaxExempt()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard 20%", 20m);
        var root = dataBuilder.CreateProductRoot("Wholesale Desk", taxGroup);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        var product = dataBuilder.CreateProduct("Wholesale Desk", root, price: 100m);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50);

        var memberKey = Guid.NewGuid();
        var customer = dataBuilder.CreateCustomer("vip-b2b@example.com", "VIP", "Buyer");
        customer.MemberKey = memberKey;
        customer.TaxExempt = true;
        await dataBuilder.SaveChangesAsync();

        var segmentResult = await _customerSegmentService.CreateAsync(new CreateSegmentParameters
        {
            Name = "Wholesale VIP",
            SegmentType = CustomerSegmentType.Manual
        });
        segmentResult.Success.ShouldBeTrue();
        var segment = segmentResult.ResultObject!;

        var addMembersResult = await _customerSegmentService.AddMembersAsync(new AddSegmentMembersParameters
        {
            SegmentId = segment.Id,
            CustomerIds = [customer.Id]
        });
        addMembersResult.Success.ShouldBeTrue();

        var priceListResult = await _priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "Wholesale List",
            Alias = "wholesale-list-b02",
            CurrencyCode = "USD",
            IsActive = true,
            Assignments =
            [
                new PriceListAssignmentInputDto
                {
                    AssignmentType = PriceListAssignmentType.CustomerSegment,
                    CustomerSegmentId = segment.Id
                }
            ]
        });
        priceListResult.Success.ShouldBeTrue();
        var priceList = priceListResult.ResultObject!;

        var entryResult = await _priceListService.UpsertEntriesAsync(
            priceList.Id,
            [
                new UpsertPriceListEntryDto
                {
                    ProductId = product.Id,
                    Price = 70m,
                    MinQuantity = 1
                }
            ]);
        entryResult.Success.ShouldBeTrue();

        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(m => m.GetCurrentMemberKeyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(memberKey);

        // Enable FreezeBasketPrices on the fixture's runtime settings so both CheckoutService and BasketCalculationService honor it
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync();
        var prevFreeze = runtimeSettings.Merchello.FreezeBasketPrices;
        var prevDuration = runtimeSettings.Merchello.PriceFreezeDurationMinutes;
        runtimeSettings.Merchello.FreezeBasketPrices = true;
        runtimeSettings.Merchello.PriceFreezeDurationMinutes = 60;

        try
        {
            var baseSettings = _fixture.GetService<IOptions<MerchelloSettings>>().Value;
            var freezeSettings = new MerchelloSettings
            {
                StoreCurrencyCode = baseSettings.StoreCurrencyCode,
                DefaultShippingCountry = "US",
                FreezeBasketPrices = true,
                PriceFreezeDurationMinutes = 60
            };

            var checkoutServiceWithAuthMember = new CheckoutService(
                _fixture.GetService<ILineItemService>(),
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IHttpContextAccessor>(),
                _fixture.GetService<IBasketCalculationService>(),
                _fixture.GetService<IOrderConfirmationService>(),
                _fixture.GetService<ICheckoutProtocolStateService>(),
                _fixture.GetService<IShippingCostResolver>(),
                _fixture.GetService<BasketFactory>(),
                _fixture.GetService<Core.Accounting.Factories.LineItemFactory>(),
                _fixture.GetService<AddressFactory>(),
                _fixture.GetService<IMerchelloNotificationPublisher>(),
                Options.Create(freezeSettings),
                _fixture.GetService<IOrderGroupingStrategyResolver>(),
                _fixture.GetService<IProductService>(),
                _fixture.GetService<IWarehouseService>(),
                _fixture.GetService<IInvoiceService>(),
                _fixture.GetService<ILocalityCatalog>(),
                _fixture.GetService<ICheckoutSessionService>(),
                _fixture.GetService<IExchangeRateCache>(),
                _fixture.GetService<ICurrencyService>(),
                Mock.Of<ILogger<CheckoutService>>(),
                checkoutMemberService: memberServiceMock.Object,
                customerService: _fixture.GetService<ICustomerService>(),
                storeSettingsService: storeSettingsService,
                priceFreezerService: _fixture.GetService<IPriceFreezerService>(),
                priceResolutionService: _fixture.GetService<IPriceResolutionService>(),
                customerSegmentService: _customerSegmentService);

            // First AddToBasket call with CustomerId = null (just like StorefrontApiController.AddToBasket)
            var lineItem = checkoutServiceWithAuthMember.CreateLineItem(product, 1);
            await checkoutServiceWithAuthMember.AddToBasket(new AddToBasketParameters
            {
                ItemToAdd = lineItem,
                CustomerId = null
            });

            var basket = await checkoutServiceWithAuthMember.GetBasket(new GetBasketParameters());
            basket.ShouldNotBeNull();
            basket.CustomerId.ShouldBe(customer.Id);

            var addedLine = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
            addedLine.Amount.ShouldBe(70m);
            addedLine.FrozenUnitPrice.ShouldBe(70m);
            basket.Tax.ShouldBe(0m);
            basket.Total.ShouldBe(70m);
        }
        finally
        {
            runtimeSettings.Merchello.FreezeBasketPrices = prevFreeze;
            runtimeSettings.Merchello.PriceFreezeDurationMinutes = prevDuration;
        }
    }

    [Fact]
    public void S04_16_CheckoutLogApiController_CapsCriticalLevelAtWarningAndStripsControlCharacters()
    {
        var recordedLogs = new List<(LogLevel Level, string Message)>();
        var loggerMock = new Mock<ILogger<CheckoutLogApiController>>();
        loggerMock
            .Setup(l => l.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(invocation =>
            {
                var level = (LogLevel)(invocation.Arguments[0] ?? LogLevel.None);
                var state = invocation.Arguments[2];
                recordedLogs.Add((level, state?.ToString() ?? string.Empty));
            }));

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var controller = new CheckoutLogApiController(
            loggerMock.Object,
            new AtomicRateLimiter(),
            accessor);

        var response = controller.IngestLogs(new CheckoutLogBatchDto
        {
            Entries =
            [
                new CheckoutLogEntryDto
                {
                    Level = "critical",
                    Category = "payment",
                    Message = "Forged failure\r\n[ERR] Injected server line\u0007",
                    CheckoutStep = "payment\r\nstep",
                    ErrorCode = "E01\nFAKE",
                    Url = "/checkout\r\n/evil",
                    SessionId = "sess\n1",
                    UserAgent = "Mozilla\r\nFake"
                },
                new CheckoutLogEntryDto
                {
                    Level = "error",
                    Category = "api",
                    Message = "Client error message"
                }
            ]
        });

        response.ShouldBeOfType<NoContentResult>();
        recordedLogs.Count.ShouldBe(2);
        recordedLogs.ShouldAllBe(entry => entry.Level <= LogLevel.Warning);
        recordedLogs[0].Level.ShouldBe(LogLevel.Warning);
        recordedLogs[1].Level.ShouldBe(LogLevel.Warning);
        recordedLogs[0].Message.ShouldNotContain("\r");
        recordedLogs[0].Message.ShouldNotContain("\n");
        recordedLogs[0].Message.ShouldNotContain("\u0007");
        recordedLogs[0].Message.ShouldContain("ClientLevel=critical");
    }

    private static Address CreateUsAddress(string email) => new()
    {
        Name = "Test Buyer",
        Email = email,
        AddressOne = "123 Market St",
        TownCity = "Austin",
        CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
        PostalCode = "78701",
        Country = "United States",
        CountryCode = "US"
    };
}
