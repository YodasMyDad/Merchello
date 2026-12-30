using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
/// Phase 2 checkout decomposition, canonical CheckoutStateDto, express quote API,
/// confirmation instant downloads, unpaid invoice expiration, and session read optimization tests.
/// </summary>
[Collection("Integration Tests")]
public class CheckoutPhase2DecompositionAndStateTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IBasketCalculationService _basketCalculationService;
    private readonly IOrderConfirmationService _orderConfirmationService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly IInventoryService _inventoryService;
    private readonly IDigitalProductService _digitalProductService;
    private readonly IUnpaidInvoiceExpirationService _unpaidInvoiceExpirationService;
    private readonly ICurrencyService _currencyService;

    public CheckoutPhase2DecompositionAndStateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _fixture.ResetMocks();

        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _basketCalculationService = fixture.GetService<IBasketCalculationService>();
        _orderConfirmationService = fixture.GetService<IOrderConfirmationService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _inventoryService = fixture.GetService<IInventoryService>();
        _digitalProductService = fixture.GetService<IDigitalProductService>();
        _unpaidInvoiceExpirationService = fixture.GetService<IUnpaidInvoiceExpirationService>();
        _currencyService = fixture.GetService<ICurrencyService>();
    }

    #region CheckoutDtoMapper — Grouped Discounts & Delivery Date Metadata

    [Fact]
    public void MapBasketToDto_MultiLinePromotionalDiscountsWithSameDiscountId_GroupedIntoSinglePill()
    {
        // Arrange
        var discountId = Guid.NewGuid();
        var manualDiscountId1 = Guid.NewGuid();
        var manualDiscountId2 = Guid.NewGuid();

        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.SubTotal = 100m;
        basket.Discount = 25m;
        basket.AdjustedSubTotal = 75m;
        basket.Total = 75m;

        var lineItemFactory = _fixture.GetService<LineItemFactory>();
        var promoLine1 = lineItemFactory.CreateAutoAddProductLineItem(Guid.NewGuid(), "Summer 10%", "DISC-1", -10m);
        promoLine1.LineItemType = LineItemType.Discount;
        promoLine1.ExtendedData[Constants.ExtendedDataKeys.DiscountId] = discountId.ToString();
        promoLine1.ExtendedData[Constants.ExtendedDataKeys.DiscountCode] = "SUMMER10";

        var promoLine2 = lineItemFactory.CreateAutoAddProductLineItem(Guid.NewGuid(), "Summer 10%", "DISC-2", -5m);
        promoLine2.LineItemType = LineItemType.Discount;
        promoLine2.ExtendedData[Constants.ExtendedDataKeys.DiscountId] = discountId.ToString();
        promoLine2.ExtendedData[Constants.ExtendedDataKeys.DiscountCode] = "SUMMER10";

        var manual1 = lineItemFactory.CreateAutoAddProductLineItem(Guid.NewGuid(), "Manual Goodwill 1", "MAN-1", -4m);
        manual1.Id = manualDiscountId1;
        manual1.LineItemType = LineItemType.Discount;

        var manual2 = lineItemFactory.CreateAutoAddProductLineItem(Guid.NewGuid(), "Manual Goodwill 2", "MAN-2", -6m);
        manual2.Id = manualDiscountId2;
        manual2.LineItemType = LineItemType.Discount;

        basket.LineItems = [promoLine1, promoLine2, manual1, manual2];

        var mapper = CreateDtoMapper();
        var displayContext = CreateUsdDisplayContext();

        // Act
        var dto = mapper.MapBasketToDto(basket, displayContext);

        // Assert — the two promo lines sharing DiscountId collapse to one $15 pill, while manual discounts stay distinct
        dto.AppliedDiscounts.Count.ShouldBe(3);

        var promo = dto.AppliedDiscounts.Single(d => d.Id == discountId);
        promo.Code.ShouldBe("SUMMER10");
        promo.Amount.ShouldBe(15m);
        promo.FormattedAmount.ShouldBe("$15.00");
        promo.IsAutomatic.ShouldBeFalse();

        dto.AppliedDiscounts.ShouldContain(d => d.Id == manualDiscountId1 && d.Amount == 4m);
        dto.AppliedDiscounts.ShouldContain(d => d.Id == manualDiscountId2 && d.Amount == 6m);
    }

    [Fact]
    public async Task MapOrderGroupsToDto_PropagatesDeliveryDateConfigAndSelectedDeliveryDate()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("London Hub", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Scheduled Delivery", warehouse, fixedCost: 9.99m);
        shippingOption.AllowsDeliveryDateSelection = true;
        shippingOption.MinDeliveryDays = 2;
        shippingOption.MaxDeliveryDays = 14;
        shippingOption.AllowedDaysOfWeek = "1,2,3,4,5";
        shippingOption.IsDeliveryDateGuaranteed = true;

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Artisan Hamper", taxGroup);
        var product = dataBuilder.CreateProduct("Standard Hamper", productRoot, price: 50m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "GB");
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            ShippingAddress = _fixture.GetService<AddressFactory>().CreateCountryOnly("GB")
        };

        var groupingResult = await _checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = session
        });

        groupingResult.Success.ShouldBeTrue();
        groupingResult.Groups.Count.ShouldBe(1);
        var groupId = groupingResult.Groups[0].GroupId;
        var chosenDate = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
        var selectedDeliveryDates = new Dictionary<Guid, DateTime> { [groupId] = chosenDate };

        var mapper = CreateDtoMapper();

        // Act
        var groupDtos = mapper.MapOrderGroupsToDto(
            groupingResult,
            selectedOptions: null,
            displayContext: CreateUsdDisplayContext(),
            effectiveShippingTaxRate: null,
            selectedDeliveryDates: selectedDeliveryDates);

        // Assert
        groupDtos.Count.ShouldBe(1);
        groupDtos[0].SelectedDeliveryDate.ShouldBe(chosenDate);
        var optionDto = groupDtos[0].ShippingOptions.Single(o => o.Id == shippingOption.Id);
        optionDto.AllowsDeliveryDateSelection.ShouldBeTrue();
        optionDto.MinDeliveryDays.ShouldBe(2);
        optionDto.MaxDeliveryDays.ShouldBe(14);
        optionDto.AllowedDaysOfWeek.ShouldBe("1,2,3,4,5");
        optionDto.IsDeliveryDateGuaranteed.ShouldBeTrue();
    }

    #endregion

    #region Canonical CheckoutStateDto

    [Fact]
    public async Task CheckoutStateService_ReturnsVersionedState_AndDestinationOverrideDoesNotMutateSession()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("US Warehouse", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var usOption = dataBuilder.CreateShippingOption("US Ground", warehouse, fixedCost: 8m);
        usOption.SetShippingCosts([new ShippingCost { CountryCode = "US", Cost = 8m }]);
        var gbOption = dataBuilder.CreateShippingOption("UK Express", warehouse, fixedCost: 0m);
        gbOption.FixedCost = null;
        gbOption.SetShippingCosts([new ShippingCost { CountryCode = "GB", Cost = 22m }]);

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 10m);
        var productRoot = dataBuilder.CreateProductRoot("Espresso Machine", taxGroup);
        var product = dataBuilder.CreateProduct("Pro", productRoot, price: 200m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 5);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        basket.BillingAddress = _fixture.GetService<AddressFactory>().CreateFromFormData(
            "Jane", "Doe", "100 Main St", null, "Austin", "78701", "US", "TX", "555-0100", "jane@example.com");
        basket.ShippingAddress = basket.BillingAddress;
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _checkoutSessionService.CacheBasket(basket);

        await _checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = basket.BillingAddress,
            SameAsBilling = true
        });

        var stateService = CreateCheckoutStateService(isSimpleMode: true);

        // Act 1 — default US state
        var usState = await stateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            IncludePaymentOptions = true,
            IncludeUpsells = false
        });

        // Act 2 — preview GB destination override (read-only)
        var gbPreviewState = await stateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            CountryCode = "GB",
            IncludePaymentOptions = false,
            IncludeUpsells = false
        });

        // Assert
        usState.StateVersion.ShouldNotBeNullOrWhiteSpace();
        usState.StateVersion.ShouldNotBe("empty");
        usState.IsSimpleMode.ShouldBeTrue();
        usState.RequiresShipping.ShouldBeTrue();
        usState.IsDigitalOnly.ShouldBeFalse();
        usState.DefaultCountryCode.ShouldBe("US");
        usState.DefaultRegionCode.ShouldBe("TX");
        usState.ShippingGroups.Count.ShouldBe(1);
        usState.ShippingGroups[0].ShippingOptions.ShouldContain(o => o.Id == usOption.Id);

        gbPreviewState.DefaultCountryCode.ShouldBe("GB");
        gbPreviewState.StateVersion.ShouldNotBe(usState.StateVersion);
        gbPreviewState.ShippingGroups.Count.ShouldBe(1);
        gbPreviewState.ShippingGroups[0].ShippingOptions.ShouldContain(o => o.Id == gbOption.Id);

        // Session address MUST remain untouched ("US")
        var sessionAfterPreview = await _checkoutSessionService.GetSessionAsync(basket.Id);
        sessionAfterPreview.ShippingAddress.CountryCode.ShouldBe("US");
        sessionAfterPreview.ShippingAddress.CountyState.RegionCode.ShouldBe("TX");
    }

    [Fact]
    public async Task DigitalOnlyBasket_StateAndExpressQuote_ReportNoShippingRequiredAndZeroShipping()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Digital Hub", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var productRoot = dataBuilder.CreateProductRoot("Video Course", taxGroup);
        productRoot.IsDigitalProduct = true;
        var product = dataBuilder.CreateProduct("HD Stream", productRoot, price: 49m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100, trackStock: false);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _checkoutSessionService.CacheBasket(basket);

        var stateService = CreateCheckoutStateService(isSimpleMode: false);
        var expressService = CreateExpressPaymentService();

        // Act
        var state = await stateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            IncludePaymentOptions = false,
            IncludeUpsells = false
        });

        var quoteResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US"
        });

        // Assert
        state.HasDigitalProducts.ShouldBeTrue();
        state.RequiresShipping.ShouldBeFalse();
        state.IsDigitalOnly.ShouldBeTrue();
        state.ShippingGroups.ShouldBeEmpty();

        quoteResult.StatusCode.ShouldBe(200);
        var quote = quoteResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote.Success.ShouldBeTrue();
        quote.IsShippable.ShouldBeTrue();
        quote.Shipping.ShouldBe(0m);
        quote.Total.ShouldBe(49m);
        quote.ShippingOptions.ShouldBeEmpty();
    }

    [Fact]
    public void CheckoutSession_DefaultsShippingSameAsBillingToTrue()
    {
        var session = new CheckoutSession { BasketId = Guid.NewGuid() };
        session.ShippingSameAsBilling.ShouldBeTrue();
    }

    [Fact]
    public async Task InitializeCheckoutAsync_WithUnshippableItem_PreservesBasketShippingErrorsAndSameAsBillingFlag()
    {
        // Arrange — UK-only warehouse & product + US warehouse with US product
        var dataBuilder = _fixture.CreateDataBuilder();
        var ukWarehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        dataBuilder.AddServiceRegion(ukWarehouse, "GB");
        dataBuilder.CreateShippingOption("UK Standard", ukWarehouse, fixedCost: 5m);

        var usWarehouse = dataBuilder.CreateWarehouse("US Hub", "US");
        dataBuilder.AddServiceRegion(usWarehouse, "US");
        dataBuilder.CreateShippingOption("US Ground", usWarehouse, fixedCost: 8m);

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 10m);
        var ukOnlyRoot = dataBuilder.CreateProductRoot("UK Exclusive Tee", taxGroup);
        var ukOnlyProduct = dataBuilder.CreateProduct("Black / S", ukOnlyRoot, price: 30m);
        dataBuilder.AddWarehouseToProductRoot(ukOnlyRoot, ukWarehouse);
        dataBuilder.CreateProductWarehouse(ukOnlyProduct, ukWarehouse, stock: 10);

        var usRoot = dataBuilder.CreateProductRoot("US Cap", taxGroup);
        var usProduct = dataBuilder.CreateProduct("Navy", usRoot, price: 20m);
        dataBuilder.AddWarehouseToProductRoot(usRoot, usWarehouse);
        dataBuilder.CreateProductWarehouse(usProduct, usWarehouse, stock: 10);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD", "$");
        await _checkoutService.AddToBasketAsync(basket, _checkoutService.CreateLineItem(ukOnlyProduct, 1), "US");
        await _checkoutService.AddToBasketAsync(basket, _checkoutService.CreateLineItem(usProduct, 1), "US");
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _checkoutSessionService.CacheBasket(basket);

        // Act — Initialize checkout for US (UK Exclusive Tee cannot ship to US)
        var initResult = await _checkoutService.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "US",
            AutoSelectShipping = true
        });

        // Assert — basket.Errors MUST preserve the unshippable shipping error after CalculateBasket & discount refresh
        initResult.ResultObject.ShouldNotBeNull();
        initResult.ResultObject.Basket.Errors.ShouldContain(e =>
            e.IsShippingError &&
            e.Message != null &&
            e.Message.Contains("UK Exclusive Tee", StringComparison.OrdinalIgnoreCase));

        // ShippingSameAsBilling MUST remain true when switching countries
        var session = await _checkoutSessionService.GetSessionAsync(basket.Id);
        session.ShippingSameAsBilling.ShouldBeTrue();
        session.BillingAddress.CountryCode.ShouldBe("US");

        // Canonical CheckoutStateDto MUST also surface both the unshippable error and the shippable US group
        var stateService = CreateCheckoutStateService(isSimpleMode: false);
        var state = await stateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            CountryCode = "US",
            IncludePaymentOptions = false,
            IncludeUpsells = false
        });
        state.Basket.Errors.ShouldContain(e =>
            e.IsShippingError &&
            e.Message != null &&
            e.Message.Contains("UK Exclusive Tee", StringComparison.OrdinalIgnoreCase));
        state.ShippingGroups.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PaymentService_ProcessPaymentAsync_PreservesRequiresActionAndPendingWithoutRecordingPaidPayment()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("worldpay@example.com");
        var invoice = dataBuilder.CreateInvoice(customer.Email, 100m, customer);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "worldpay",
            DisplayName = "WorldPay",
            SupportsRefunds = true
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Card",
                IntegrationType = PaymentIntegrationType.HostedFields,
                MethodType = PaymentMethodTypes.Cards
            }
        ]);

        // 1) Simulate 3DS challenge response (RequiresAction)
        providerMock
            .Setup(p => p.ProcessPaymentAsync(It.Is<ProcessPaymentRequest>(r => r.Metadata != null && !r.Metadata.ContainsKey("challengeReference")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentResult
            {
                Success = false,
                Status = PaymentResultStatus.RequiresAction,
                ErrorMessage = "3D Secure challenge required",
                ActionRequired = new PaymentActionRequired
                {
                    Type = "3ds_challenge",
                    ChallengeUrl = "https://acs.example/challenge",
                    ChallengeData = new Dictionary<string, string?>
                    {
                        ["reference"] = "ref-3ds-1",
                        ["jwt"] = "jwt-token"
                    }
                }
            });

        // 2) Simulate async pending response (e.g. SEPA / ACH)
        providerMock
            .Setup(p => p.ProcessPaymentAsync(It.Is<ProcessPaymentRequest>(r => r.Metadata != null && r.Metadata.ContainsKey("challengeReference")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentResult
            {
                Success = true,
                Status = PaymentResultStatus.Pending,
                TransactionId = "tx-pending-1",
                Amount = 100m
            });

        var registered = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "worldpay", IsEnabled = true });

        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("worldpay", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        // Act 1 — RequiresAction
        var challengeResult = await _paymentService.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "worldpay",
            MethodAlias = "cards",
            PaymentMethodToken = "tok-1",
            Amount = 100m,
            Metadata = new Dictionary<string, string> { ["userAgent"] = "test" }
        });

        // Assert 1 — Fail-closed Success==false, ActionRequired preserved, ZERO paid payments recorded
        challengeResult.Success.ShouldBeFalse();
        challengeResult.ResultObject.ShouldNotBeNull();
        challengeResult.ResultObject.PaymentSuccess.ShouldBeFalse();
        challengeResult.ResultObject.PaymentResult.ShouldNotBeNull();
        challengeResult.ResultObject.PaymentResult.Status.ShouldBe(PaymentResultStatus.RequiresAction);
        challengeResult.ResultObject.PaymentResult.ActionRequired.ShouldNotBeNull();
        challengeResult.ResultObject.PaymentResult.ActionRequired.Type.ShouldBe("3ds_challenge");
        challengeResult.ResultObject.PaymentResult.ActionRequired.ChallengeUrl.ShouldBe("https://acs.example/challenge");

        // Act 2 — Pending async confirmation
        var pendingResult = await _paymentService.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "worldpay",
            MethodAlias = "cards",
            PaymentMethodToken = "tok-1",
            Amount = 100m,
            Metadata = new Dictionary<string, string> { ["challengeReference"] = "ref-3ds-1" }
        });

        // Assert 2 — Success==true with Pending status carrier, still ZERO persisted paid payments in DB
        pendingResult.Success.ShouldBeTrue();
        pendingResult.ResultObject.ShouldNotBeNull();
        pendingResult.ResultObject.PaymentSuccess.ShouldBeFalse();
        pendingResult.ResultObject.TransactionId.ShouldBe("tx-pending-1");
        pendingResult.ResultObject.PaymentResult.ShouldNotBeNull().Status.ShouldBe(PaymentResultStatus.Pending);

        var recordedPayments = await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id);
        recordedPayments.ShouldBeEmpty();
    }

    #endregion

    #region Express Quote API (Non-Mutating)

    [Fact]
    public async Task QuoteExpressCheckoutAsync_CalculatesLiveOptionsAndTotals_WithoutMutatingBasketOrSession()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        var standard = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var overnight = dataBuilder.CreateShippingOption("Overnight", warehouse, fixedCost: 25m);
        var blockedPostcodeOption = dataBuilder.CreateShippingOption("Restricted", warehouse, fixedCost: 3m);
        blockedPostcodeOption.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                CountryCode = "US",
                Pattern = "995",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Block,
                Description = "Alaska remote ZIP blocked"
            }
        ]);

        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 10m);
        var productRoot = dataBuilder.CreateProductRoot("Studio Headphones", taxGroup);
        var product = dataBuilder.CreateProduct("Black", productRoot, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        basket.ShippingAddress = _fixture.GetService<AddressFactory>().CreateCountryOnly("US", "CA");
        basket.Shipping = 0m;
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _checkoutSessionService.CacheBasket(basket);

        var originalShipping = basket.Shipping;
        var originalTotal = basket.Total;
        var originalPostal = basket.ShippingAddress.PostalCode;

        var expressService = CreateExpressPaymentService();

        // Act 1 — quote for standard US ZIP (auto-selects cheapest non-blocked option: $3 Restricted)
        var quote1Result = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001"
        });

        // Act 2 — customer switches to Overnight ($25) inside the wallet sheet
        var quote2Result = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            SelectedSelectionKey = $"so:{overnight.Id}"
        });

        // Act 3 — quote for Alaska ZIP (99501) blocks the $3 option, leaving Standard ($5) and Overnight ($25)
        var quote3Result = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "US",
            RegionCode = "AK",
            PostalCode = "99501"
        });

        // Act 4 — quote for unshippable country returns IsShippable = false cleanly
        var unshippableResult = await expressService.QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
        {
            CountryCode = "AQ",
            PostalCode = "00000"
        });

        // Assert
        quote1Result.StatusCode.ShouldBe(200);
        var quote1 = quote1Result.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote1.Success.ShouldBeTrue();
        quote1.IsShippable.ShouldBeTrue();
        quote1.Shipping.ShouldBe(3m);
        quote1.ShippingOptions.Count.ShouldBe(3);
        quote1.TotalMinorUnits.ShouldBe(_currencyService.ToMinorUnits(quote1.Total, "USD"));

        quote2Result.StatusCode.ShouldBe(200);
        var quote2 = quote2Result.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote2.Success.ShouldBeTrue();
        quote2.Shipping.ShouldBe(25m);
        quote2.SelectedSelectionKey.ShouldBe($"so:{overnight.Id}");
        quote2.Total.ShouldBeGreaterThan(quote1.Total);
        quote2.ShippingOptions.Single(o => o.SelectionKey == $"so:{overnight.Id}").IsSelected.ShouldBeTrue();

        quote3Result.StatusCode.ShouldBe(200);
        var quote3 = quote3Result.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        quote3.Success.ShouldBeTrue();
        quote3.ShippingOptions.ShouldNotContain(o => o.SelectionKey == $"so:{blockedPostcodeOption.Id}");
        quote3.Shipping.ShouldBe(5m);
        quote3.SelectedSelectionKey.ShouldBe($"so:{standard.Id}");

        unshippableResult.StatusCode.ShouldBe(200);
        var unshippable = unshippableResult.Payload.ShouldBeOfType<ExpressQuoteResponseDto>();
        unshippable.Success.ShouldBeFalse();
        unshippable.IsShippable.ShouldBeFalse();
        unshippable.ErrorCode.ShouldBe("INVALID_SHIPPING_ADDRESS");

        // Persisted basket and in-memory cached basket MUST NOT be mutated
        basket.Shipping.ShouldBe(originalShipping);
        basket.Total.ShouldBe(originalTotal);
        basket.ShippingAddress.PostalCode.ShouldBe(originalPostal);
        basket.ShippingAddress.CountyState.RegionCode.ShouldBe("CA");

        var dbBasket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id });
        dbBasket.ShouldNotBeNull();
        dbBasket.ShippingAddress.PostalCode.ShouldBe(originalPostal);
    }

    #endregion

    #region OrderConfirmationService — Instant Digital Downloads

    [Fact]
    public async Task GetOrderConfirmationAsync_PaidDigitalInvoice_IncludesDownloadLinks_UnpaidAndCancelledOmitThem()
    {
        // Arrange — create a digital product with a media file
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Digital Warehouse", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Zero Tax", 0m);
        var productRoot = dataBuilder.CreateProductRoot("E-Book", taxGroup);
        productRoot.IsDigitalProduct = true;
        var mediaKey = Guid.NewGuid();
        productRoot.ExtendedData[Constants.ExtendedDataKeys.DigitalDeliveryMethod] = "InstantDownload";
        productRoot.ExtendedData[Constants.ExtendedDataKeys.DigitalFileIds] = JsonSerializer.Serialize(new[] { mediaKey.ToString() });
        var product = dataBuilder.CreateProduct("PDF Edition", productRoot, price: 29.99m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100, trackStock: false);

        var customer = dataBuilder.CreateCustomer("reader@example.com", "Alex", "Reader");
        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 29.99m, customer: customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption: null, status: OrderStatus.ReadyToFulfill);
        var orderLine = dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 29.99m);
        orderLine.ExtendedData["IsDigital"] = true;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Pre-create download links on the invoice so we can test paid vs unpaid gating strictly
        var linkResult = await _digitalProductService.CreateDownloadLinksAsync(
            new CreateDownloadLinksParameters { InvoiceId = invoice.Id });
        linkResult.Success.ShouldBeTrue();
        linkResult.ResultObject.ShouldNotBeNull();
        linkResult.ResultObject.Count.ShouldBe(1);

        // Act 1 — invoice is still UNPAID: confirmation MUST NOT expose download links
        var unpaidConfirmation = await _orderConfirmationService.GetOrderConfirmationAsync(invoice.Id);
        unpaidConfirmation.ShouldNotBeNull();
        unpaidConfirmation.HasDigitalProducts.ShouldBeTrue();
        unpaidConfirmation.DownloadLinks.ShouldBeEmpty();

        // Act 2 — record full payment: confirmation MUST expose instant download links
        var payResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            TransactionId = $"txn_{Guid.NewGuid():N}",
            Amount = 29.99m,
            Description = "Paid in full"
        });
        payResult.Success.ShouldBeTrue();

        var paidConfirmation = await _orderConfirmationService.GetOrderConfirmationAsync(invoice.Id);
        paidConfirmation.ShouldNotBeNull();
        paidConfirmation.HasDigitalProducts.ShouldBeTrue();
        paidConfirmation.DownloadLinks.Count.ShouldBe(1);
        paidConfirmation.DownloadLinks[0].DownloadUrl.ShouldContain("/api/merchello/downloads/");
        paidConfirmation.DownloadLinks[0].FileName.ShouldNotBeNullOrWhiteSpace();
        paidConfirmation.DownloadLinks[0].ProductName.ShouldNotBeNullOrWhiteSpace();

        // Act 3 — cancel invoice: confirmation MUST stop exposing download links
        await _fixture.DbContext.Invoices
            .Where(i => i.Id == invoice.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.IsCancelled, true)
                .SetProperty(i => i.CancellationReason, "Fraud review"));
        _fixture.DbContext.ChangeTracker.Clear();

        var cancelledConfirmation = await _orderConfirmationService.GetOrderConfirmationAsync(invoice.Id);
        cancelledConfirmation.ShouldNotBeNull();
        cancelledConfirmation.IsCancelled.ShouldBeTrue();
        cancelledConfirmation.DownloadLinks.ShouldBeEmpty();
    }

    #endregion

    #region UnpaidInvoiceExpirationService — Ghost Invoice Cleanup & Reservation Release

    [Fact]
    public async Task ExpireUnpaidCheckoutInvoicesAsync_CancelsExpiredGhostInvoicesAndReleasesStock_LeavesProtectedInvoicesIntact()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Central Warehouse", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Ground", warehouse, fixedCost: 10m);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var productRoot = dataBuilder.CreateProductRoot("Limited Edition Mug", taxGroup);
        var product = dataBuilder.CreateProduct("Ceramic", productRoot, price: 25m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        var customer = dataBuilder.CreateCustomer("buyer@example.com", "Sam", "Buyer");

        var staleTime = DateTime.UtcNow.AddHours(-36);
        var recentTime = DateTime.UtcNow.AddHours(-2);

        // 1. Stale unpaid checkout ghost invoice (SHOULD be expired & stock released)
        var staleGhost = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 50m, customer: customer);
        staleGhost.BasketId = Guid.NewGuid();
        staleGhost.DateCreated = staleTime;
        var staleGhostOrder = dataBuilder.CreateOrder(staleGhost, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(staleGhostOrder, product, quantity: 2, amount: 25m);

        // 2. Recent unpaid checkout invoice (MUST NOT be expired yet)
        var recentGhost = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 25m, customer: customer);
        recentGhost.BasketId = Guid.NewGuid();
        recentGhost.DateCreated = recentTime;
        var recentOrder = dataBuilder.CreateOrder(recentGhost, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(recentOrder, product, quantity: 1, amount: 25m);

        // 3. Stale backoffice/manual invoice with BasketId == null (MUST NOT be expired)
        var backofficeInvoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 25m, customer: customer);
        backofficeInvoice.BasketId = null;
        backofficeInvoice.DateCreated = staleTime;
        var backofficeOrder = dataBuilder.CreateOrder(backofficeInvoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(backofficeOrder, product, quantity: 1, amount: 25m);

        // 4. Stale Purchase Order checkout invoice (MUST NOT be expired)
        var poInvoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 25m, customer: customer);
        poInvoice.BasketId = Guid.NewGuid();
        poInvoice.PurchaseOrder = "PO-2026-999";
        poInvoice.DateCreated = staleTime;
        poInvoice.ExtendedData["NotificationsPublished"] = true;
        var poOrder = dataBuilder.CreateOrder(poInvoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(poOrder, product, quantity: 1, amount: 25m);

        // 5. Stale paid checkout invoice (MUST NOT be expired)
        var paidInvoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 25m, customer: customer);
        paidInvoice.BasketId = Guid.NewGuid();
        paidInvoice.DateCreated = staleTime;
        var paidOrder = dataBuilder.CreateOrder(paidInvoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        dataBuilder.CreateLineItem(paidOrder, product, quantity: 1, amount: 25m);

        await dataBuilder.SaveChangesAsync();

        // Reserve stock matching the invoices (2 + 1 + 1 + 1 + 1 = 6 reserved)
        var reserveResult = await _inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 6);
        reserveResult.ResultObject.ShouldBeTrue();

        // Record payment on paidInvoice
        await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = paidInvoice.Id,
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            TransactionId = $"paid_{Guid.NewGuid():N}",
            Amount = 25m
        });

        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var expiredCount = await _unpaidInvoiceExpirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24));

        // Assert
        expiredCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedGhost = await _invoiceService.GetInvoiceAsync(staleGhost.Id);
        reloadedGhost.ShouldNotBeNull();
        reloadedGhost.IsCancelled.ShouldBeTrue();
        reloadedGhost.CancelledBy.ShouldBe("System");
        reloadedGhost.Orders!.Single().Status.ShouldBe(OrderStatus.Cancelled);

        // Stock reservation of 2 units was released (6 -> 4)
        var pw = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(4);

        // All protected invoices MUST remain active
        (await _invoiceService.GetInvoiceAsync(recentGhost.Id))!.IsCancelled.ShouldBeFalse();
        (await _invoiceService.GetInvoiceAsync(backofficeInvoice.Id))!.IsCancelled.ShouldBeFalse();
        (await _invoiceService.GetInvoiceAsync(poInvoice.Id))!.IsCancelled.ShouldBeFalse();
        (await _invoiceService.GetInvoiceAsync(paidInvoice.Id))!.IsCancelled.ShouldBeFalse();
    }

    #endregion

    #region CheckoutSessionService — Sliding Write Throttle

    [Fact]
    public async Task CheckoutSessionService_GetSessionAsync_ThrottlesWritesOnPureReads_YetPersistsPastWindowAndEnforcesExpiry()
    {
        // Arrange — spy session counting ISession.Set calls
        var basketId = Guid.NewGuid();
        var spySession = new CountingSession();
        var httpContext = new DefaultHttpContext { Session = spySession };
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(x => x.HttpContext).Returns(httpContext);

        var sessionService = new CheckoutSessionService(
            accessor.Object,
            Options.Create(new CheckoutSettings
            {
                SessionSlidingTimeoutMinutes = 30,
                SessionAbsoluteTimeoutMinutes = 240,
                LogSessionExpirations = false
            }),
            new Mock<ILogger<CheckoutSessionService>>().Object);

        // Save once so the session exists in storage
        await sessionService.SaveEmailAsync(basketId, "shopper@example.com");
        spySession.SetCallCount.ShouldBe(1);

        // Act 1 — 5 immediate pure reads MUST NOT trigger any ISession.Set write
        for (var i = 0; i < 5; i++)
        {
            var s = await sessionService.GetSessionAsync(basketId);
            s.BillingAddress.Email.ShouldBe("shopper@example.com");
        }
        spySession.SetCallCount.ShouldBe(1);

        // Act 2 — simulate LastActivityAt being 2 minutes old (past 1-minute throttle, within 30-minute timeout)
        var sessionKey = $"MerchelloCheckout_{basketId}";
        var storedJson = spySession.GetString(sessionKey)!;
        var parsed = JsonSerializer.Deserialize<CheckoutSession>(storedJson, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        })!;
        parsed.LastActivityAt = DateTime.UtcNow.AddMinutes(-2);
        spySession.SeedRaw(sessionKey, JsonSerializer.Serialize(parsed, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));

        var refreshed = await sessionService.GetSessionAsync(basketId);
        refreshed.BillingAddress.Email.ShouldBe("shopper@example.com");
        spySession.SetCallCount.ShouldBe(2); // Persisted sliding refresh once

        // Act 3 — simulate expired session (> 30 min inactive): MUST clear and return fresh session
        parsed.LastActivityAt = DateTime.UtcNow.AddMinutes(-45);
        spySession.SeedRaw(sessionKey, JsonSerializer.Serialize(parsed, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));

        var expired = await sessionService.GetSessionAsync(basketId);
        expired.BillingAddress.Email.ShouldBeNullOrEmpty();
    }

    #endregion

    #region Helpers

    private CheckoutDtoMapper CreateDtoMapper()
    {
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateUsdDisplayContext());

        return new CheckoutDtoMapper(
            storefrontContextMock.Object,
            _currencyService,
            _fixture.GetService<IOptions<MerchelloSettings>>());
    }

    private static StorefrontDisplayContext CreateUsdDisplayContext() => new(
        CurrencyCode: "USD",
        CurrencySymbol: "$",
        DecimalPlaces: 2,
        ExchangeRate: 1m,
        StoreCurrencyCode: "USD",
        DisplayPricesIncTax: false,
        TaxCountryCode: "US",
        TaxRegionCode: null,
        IsShippingTaxable: false,
        ShippingTaxRate: null);

    private CheckoutExpressPaymentService CreateExpressPaymentService()
    {
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateUsdDisplayContext());

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.IsLoggedIn()).Returns(false);

        var httpContextAccessor = _fixture.GetService<IHttpContextAccessor>();

        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<IPostPurchaseUpsellService>(),
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            httpContextAccessor,
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

        return new CheckoutExpressPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _fixture.GetService<ISavedPaymentMethodService>(),
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _basketCalculationService,
            _fixture.GetService<ICustomerService>(),
            storefrontContextMock.Object,
            _currencyService,
            _fixture.GetService<IExchangeRateCache>(),
            memberManagerMock.Object,
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            guardService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            httpContextAccessor,
            new Mock<ILogger<CheckoutExpressPaymentService>>().Object);
    }

    private CheckoutStateService CreateCheckoutStateService(bool isSimpleMode)
    {
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateUsdDisplayContext());
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));
        storefrontContextMock
            .Setup(x => x.GetShippingLocationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShippingLocation("US", "United States", null, null));

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.IsLoggedIn()).Returns(false);

        var httpContextAccessor = _fixture.GetService<IHttpContextAccessor>();
        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<IPostPurchaseUpsellService>(),
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            httpContextAccessor,
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

        var savedPaymentService = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _fixture.GetService<ISavedPaymentMethodService>(),
            _invoiceService,
            _checkoutService,
            _fixture.GetService<ICustomerService>(),
            memberManagerMock.Object,
            guardService,
            new Mock<ILogger<CheckoutSavedPaymentService>>().Object);

        var expressPaymentService = CreateExpressPaymentService();

        var addressLookupMock = new Mock<IAddressLookupService>();
        addressLookupMock
            .Setup(x => x.GetClientConfigAsync(It.IsAny<GetAddressLookupClientConfigParameters?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AddressLookupClientConfigDto { IsEnabled = false });

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                StoreMode = isSimpleMode ? StoreMode.Simple : StoreMode.Advanced,
                Merchello = _fixture.GetService<IOptions<MerchelloSettings>>().Value,
                Checkout = new CheckoutSettings { BillingPhoneRequired = true }
            });

        var discountServiceMock = new Mock<IDiscountService>();
        discountServiceMock
            .Setup(x => x.HasActiveCodeDiscountsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        return new CheckoutStateService(
            _checkoutService,
            _checkoutSessionService,
            CreateDtoMapper(),
            guardService,
            savedPaymentService,
            expressPaymentService,
            storefrontContextMock.Object,
            _currencyService,
            discountServiceMock.Object,
            addressLookupMock.Object,
            _fixture.GetService<AddressFactory>(),
            memberManagerMock.Object,
            Options.Create(new CheckoutSettings()),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            new Mock<ILogger<CheckoutStateService>>().Object,
            storeSettingsService: storeSettingsMock.Object);
    }

    private sealed class CountingSession : ISession
    {
        private readonly Dictionary<string, byte[]> _store = new();
        public int SetCallCount { get; private set; }
        public bool IsAvailable => true;
        public string Id => "counting-session";
        public IEnumerable<string> Keys => _store.Keys;
        public void Clear() => _store.Clear();
        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Remove(string key) => _store.Remove(key);
        public void Set(string key, byte[] value)
        {
            SetCallCount++;
            _store[key] = value;
        }
        public void SeedRaw(string key, string value) => _store[key] = Encoding.UTF8.GetBytes(value);
        public bool TryGetValue(string key, out byte[] value) => _store.TryGetValue(key, out value!);
    }

    #endregion
}
