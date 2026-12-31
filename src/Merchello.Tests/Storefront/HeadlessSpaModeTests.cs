using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Storefront;

/// <summary>
/// End-to-end unit and integration tests for Merchello Headless / SPA mode
/// (EnableCheckout = false, EnableProductRendering = false).
/// </summary>
[Collection("Integration Tests")]
public class HeadlessSpaModeTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IBasketCalculationService _basketCalculationService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly ICurrencyService _currencyService;

    public HeadlessSpaModeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();

        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _basketCalculationService = fixture.GetService<IBasketCalculationService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _paymentService = fixture.GetService<IPaymentService>();
        _currencyService = fixture.GetService<ICurrencyService>();
    }

    #region 1. Cookie Policy & SPA Routing Guards

    [Fact]
    public void StorefrontCookieHelper_SameSiteNone_EnforcesSecureAndMatchesDeleteOptions()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "http"; // Even behind TLS-terminating proxy where Request.IsHttps is false

        var cookieSettings = new StorefrontCookieSettings
        {
            SameSite = SameSiteMode.None,
            Domain = ".example.com",
            Path = "/shop"
        };

        var append = StorefrontCookieHelper.BuildAppendOptions(
            cookieSettings,
            httpContext,
            expires: DateTimeOffset.UtcNow.AddDays(30),
            httpOnly: true,
            defaultSameSite: SameSiteMode.Lax);

        append.SameSite.ShouldBe(SameSiteMode.None);
        append.Secure.ShouldBeTrue();
        append.HttpOnly.ShouldBeTrue();
        append.Domain.ShouldBe(".example.com");
        append.Path.ShouldBe("/shop");

        var delete = StorefrontCookieHelper.BuildDeleteOptions(
            cookieSettings,
            httpContext,
            httpOnly: true,
            defaultSameSite: SameSiteMode.Lax);

        delete.SameSite.ShouldBe(append.SameSite);
        delete.Secure.ShouldBe(append.Secure);
        delete.Domain.ShouldBe(append.Domain);
        delete.Path.ShouldBe(append.Path);
    }

    [Fact]
    public void StorefrontCookieHelper_DefaultSettings_PreservesCallerDefaultSameSite()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        var defaults = new StorefrontCookieSettings();

        var lax = StorefrontCookieHelper.BuildAppendOptions(
            defaults,
            httpContext,
            expires: DateTimeOffset.UtcNow.AddDays(30),
            httpOnly: true,
            defaultSameSite: SameSiteMode.Lax);
        lax.SameSite.ShouldBe(SameSiteMode.Lax);
        lax.Secure.ShouldBeTrue();
        lax.Path.ShouldBe("/");
        lax.Domain.ShouldBeNull();

        var strict = StorefrontCookieHelper.BuildAppendOptions(
            defaults,
            httpContext,
            expires: DateTimeOffset.UtcNow.AddHours(24),
            httpOnly: true,
            defaultSameSite: SameSiteMode.Strict);
        strict.SameSite.ShouldBe(SameSiteMode.Strict);
    }

    [Fact]
    public async Task CheckoutPasswordResetController_WhenEnableCheckoutIsFalse_ReturnsNotFound()
    {
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        var controller = new CheckoutPasswordResetController(
            memberServiceMock.Object,
            Options.Create(new MerchelloSettings { EnableCheckout = false }));

        var result = await controller.Index("buyer@example.com", "reset-token", CancellationToken.None);
        result.ShouldBeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task CheckoutPasswordResetController_WhenEnableCheckoutIsTrue_ReturnsView()
    {
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock
            .Setup(x => x.ValidateResetTokenAsync("buyer@example.com", "reset-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidateResetTokenResultDto { IsValid = true });

        var controller = new CheckoutPasswordResetController(
            memberServiceMock.Object,
            Options.Create(new MerchelloSettings { EnableCheckout = true }));

        var result = await controller.Index("buyer@example.com", "reset-token", CancellationToken.None);
        result.ShouldBeOfType<ViewResult>();
    }

    #endregion

    #region 2. Order Confirmation API Endpoint

    [Fact]
    public async Task GetOrderConfirmation_WithValidToken_ReturnsEnrichedDtoUpsellsAndNoStoreHeader()
    {
        var invoiceId = Guid.NewGuid();
        var basketId = Guid.NewGuid();
        var dataProtection = DataProtectionProvider.Create("Merchello.Tests.Spa");
        var validToken = ConfirmationTokenHelper.CreateToken(dataProtection, invoiceId);

        var confirmationDto = new OrderConfirmationDto
        {
            InvoiceId = invoiceId,
            InvoiceNumber = "INV-1001",
            CurrencySymbol = "$",
            DisplayCurrencyCode = "USD",
            DisplayCurrencySymbol = "$",
            SubTotal = 100m,
            Tax = 10m,
            Shipping = 5m,
            Total = 115m,
            FormattedTotal = "$115.00",
            LineItems =
            [
                new CheckoutLineItemDto
                {
                    Sku = "SKU-1",
                    Name = "Sneakers",
                    Quantity = 1,
                    UnitPrice = 100m,
                    LineTotal = 100m,
                    TaxRate = 10m,
                    IsTaxable = true
                }
            ]
        };

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(x => x.GetOrderConfirmationAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(confirmationDto);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice
            {
                Id = invoiceId,
                BasketId = basketId,
                CustomerId = Guid.NewGuid(),
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                SubTotal = 100m,
                Tax = 10m,
                Total = 115m,
                BillingAddress = new Address { CountryCode = "US" },
                ShippingAddress = new Address { CountryCode = "US" }
            });

        var upsellEngineMock = new Mock<IUpsellEngine>();
        upsellEngineMock
            .Setup(x => x.GetSuggestionsForInvoiceLocationAsync(
                invoiceId,
                UpsellDisplayLocation.Confirmation,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new UpsellSuggestion
                {
                    UpsellRuleId = Guid.NewGuid(),
                    Heading = "Pairs well with",
                    Products =
                    [
                        new UpsellProduct
                        {
                            ProductId = Guid.NewGuid(),
                            ProductRootId = Guid.NewGuid(),
                            Name = "Shoe Care Kit",
                            Images = [Guid.NewGuid().ToString()]
                        }
                    ]
                }
            ]);

        var mediaResolverMock = new Mock<IMediaUrlResolver>();
        mediaResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<string?>()))
            .Returns("/media/shoe-care.jpg");

        var controller = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            dataProtection,
            invoiceServiceMock.Object,
            upsellEngine: upsellEngineMock.Object,
            mediaUrlResolver: mediaResolverMock.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = CreateHttpContextWithCookies(new Dictionary<string, string>
            {
                [Constants.Cookies.ConfirmationToken] = validToken,
                [Constants.Cookies.BasketId] = basketId.ToString()
            })
        };

        var result = await controller.GetOrderConfirmation(invoiceId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<OrderConfirmationDto>();
        dto.InvoiceId.ShouldBe(invoiceId);
        dto.CurrencyDecimalPlaces.ShouldBe(2);
        dto.FormattedTotal.ShouldBe("$115.00");
        dto.ConfirmationUpsells.Count.ShouldBe(1);
        dto.ConfirmationUpsells[0].Products[0].ImageUrl.ShouldBe("/media/shoe-care.jpg");
        controller.Response.Headers.CacheControl.ToString().ShouldContain("no-store");
        // Basket cookie matches invoice.BasketId so it should be cleared
        controller.Response.Headers.SetCookie.ToString().ShouldContain(Constants.Cookies.BasketId);
    }

    [Fact]
    public async Task GetOrderConfirmation_WithoutTokenOrOwner_ReturnsForbid()
    {
        var invoiceId = Guid.NewGuid();
        var dataProtection = DataProtectionProvider.Create("Merchello.Tests.Spa");
        var controller = CreateCheckoutApiController(
            new Mock<ICheckoutService>().Object,
            dataProtection,
            new Mock<IInvoiceService>().Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        var result = await controller.GetOrderConfirmation(invoiceId, CancellationToken.None);

        var forbidden = result.ShouldBeOfType<ObjectResult>();
        forbidden.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        controller.Response.Headers.CacheControl.ToString().ShouldContain("no-store");
    }

    [Fact]
    public async Task GetOrderConfirmation_DifferentAuthenticatedMember_IsRejectedEvenWithValidCookie()
    {
        var invoiceId = Guid.NewGuid();
        var ownerCustomerId = Guid.NewGuid();
        var otherCustomerId = Guid.NewGuid();
        var otherMemberKey = Guid.NewGuid();

        var dataProtection = DataProtectionProvider.Create("Merchello.Tests.Spa");
        var token = ConfirmationTokenHelper.CreateToken(dataProtection, invoiceId);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = invoiceId, CustomerId = ownerCustomerId });

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = otherMemberKey, Email = "other@example.com" });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock
            .Setup(x => x.GetByMemberKeyAsync(otherMemberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = otherCustomerId, MemberKey = otherMemberKey });

        var controller = CreateCheckoutApiController(
            new Mock<ICheckoutService>().Object,
            dataProtection,
            invoiceServiceMock.Object,
            customerService: customerServiceMock.Object,
            memberManager: memberManagerMock.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = CreateHttpContextWithCookies(new Dictionary<string, string>
            {
                [Constants.Cookies.ConfirmationToken] = token
            })
        };

        var result = await controller.GetOrderConfirmation(invoiceId, CancellationToken.None);
        var forbidden = result.ShouldBeOfType<ObjectResult>();
        forbidden.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task GetOrderConfirmation_AuthenticatedOwnerWithoutCookie_SucceedsAndKeepsDifferentBasketCookie()
    {
        var invoiceId = Guid.NewGuid();
        var ownerCustomerId = Guid.NewGuid();
        var ownerMemberKey = Guid.NewGuid();
        var oldBasketId = Guid.NewGuid();
        var newBasketId = Guid.NewGuid();

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(x => x.GetOrderConfirmationAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderConfirmationDto
            {
                InvoiceId = invoiceId,
                InvoiceNumber = "INV-2002",
                CurrencySymbol = "$",
                DisplayCurrencyCode = "USD",
                DisplayCurrencySymbol = "$",
                Total = 50m,
                FormattedTotal = "$50.00"
            });

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice
            {
                Id = invoiceId,
                BasketId = oldBasketId,
                CustomerId = ownerCustomerId,
                CurrencyCode = "USD",
                StoreCurrencyCode = "USD",
                Total = 50m
            });

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = ownerMemberKey, Email = "owner@example.com" });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock
            .Setup(x => x.GetByMemberKeyAsync(ownerMemberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = ownerCustomerId, MemberKey = ownerMemberKey });

        var controller = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            DataProtectionProvider.Create("Merchello.Tests.Spa"),
            invoiceServiceMock.Object,
            customerService: customerServiceMock.Object,
            memberManager: memberManagerMock.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = CreateHttpContextWithCookies(new Dictionary<string, string>
            {
                [Constants.Cookies.BasketId] = newBasketId.ToString()
            })
        };

        var result = await controller.GetOrderConfirmation(invoiceId, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        ok.Value.ShouldBeOfType<OrderConfirmationDto>().InvoiceNumber.ShouldBe("INV-2002");
        // Must NOT delete a different active basket cookie
        controller.Response.Headers.SetCookie.ToString().ShouldNotContain(Constants.Cookies.BasketId);
    }

    #endregion

    #region 3. Downloads API JSON 401 & WorldPay 3DS Trusted Origin

    [Fact]
    public async Task DownloadsController_WhenUnauthenticated_Returns401JsonNotRedirect()
    {
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.GetCurrentMemberAsync()).ReturnsAsync((MemberIdentityUser?)null);

        var controller = new DownloadsController(
            new Mock<IDigitalProductService>().Object,
            new Mock<IMediaService>().Object,
            new Mock<ICustomerService>().Object,
            new Mock<IInvoiceService>().Object,
            memberManagerMock.Object);

        (await controller.GetCustomerDownloads(includeExpired: false, CancellationToken.None))
            .ShouldBeOfType<UnauthorizedObjectResult>();
        (await controller.GetInvoiceDownloads(Guid.NewGuid(), CancellationToken.None))
            .ShouldBeOfType<UnauthorizedObjectResult>();
        (await controller.Download("token-123", CancellationToken.None))
            .ShouldBeOfType<UnauthorizedObjectResult>();
    }

    [Fact]
    public async Task WorldPayThreeDsReturn_IncludesConfiguredSpaOriginAndNeverUsesWildcard()
    {
        var settings = new MerchelloSettings
        {
            Store = new StoreSettings
            {
                WebsiteUrl = "https://shop.example.com/storefront"
            }
        };

        var controller = new CheckoutPaymentsApiController(
            new Mock<ICheckoutPaymentsOrchestrationService>().Object,
            Options.Create(settings));

        var result = await controller.WorldPayThreeDsReturn(CancellationToken.None);
        var content = result.ShouldBeOfType<ContentResult>();
        content.ContentType.ShouldNotBeNull();
        content.ContentType.ShouldStartWith("text/html");
        content.Content.ShouldNotBeNull();
        content.Content.ShouldContain("https://shop.example.com");
        content.Content.ShouldContain("window.location.origin");
        content.Content.ShouldNotContain("postMessage(msg, '*')");
        content.Content.ShouldNotContain("postMessage(msg, \"*\")");
    }

    #endregion

    #region 4. Saved Payment Auto-Invoice & Widget / Express ReturnUrl & InvoiceId

    [Fact]
    public async Task ProcessSavedPaymentAsync_WithNullInvoiceId_CreatesInvoiceChargesAndSetsHasPostPurchaseOffers()
    {
        var memberKey = Guid.NewGuid();
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("spa-buyer@example.com", "Alex", "Rivera");
        customer.MemberKey = memberKey;
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts([new ShippingCost { CountryCode = "US", Cost = 5m }]);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 0m);
        var productRoot = dataBuilder.CreateProductRoot("SPA Keyboard", taxGroup);
        var product = dataBuilder.CreateProduct("Mechanical", productRoot, price: 80m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "US" });
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var address = new Address
        {
            Name = "Alex Rivera",
            Email = "spa-buyer@example.com",
            AddressOne = "123 SPA Way",
            TownCity = "Austin",
            CountyState = new CountyState { Name = "Texas", RegionCode = "TX" },
            PostalCode = "78701",
            Country = "United States",
            CountryCode = "US"
        };
        await _checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = address,
            Shipping = address,
            SameAsBilling = true
        });

        var groupingResult = await _checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = await _checkoutSessionService.GetSessionAsync(basket.Id)
        });
        groupingResult.Groups.ShouldNotBeEmpty();
        var groupId = groupingResult.Groups[0].GroupId;

        await _checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = basket.Id,
            Selections = new Dictionary<Guid, string> { [groupId] = $"so:{shippingOption.Id}" }
        });

        var savedMethodId = Guid.NewGuid();
        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock
            .Setup(x => x.GetPaymentMethodAsync(savedMethodId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SavedPaymentMethod
            {
                Id = savedMethodId,
                CustomerId = customer.Id,
                ProviderAlias = "stripe",
                ProviderMethodId = "pm_test_123",
                DisplayLabel = "Visa ending in 4242"
            });
        savedMethodServiceMock
            .Setup(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<PaymentResult>
            {
                ResultObject = new PaymentResult
                {
                    Success = true,
                    TransactionId = "pi_saved_123",
                    Status = PaymentResultStatus.Completed,
                    Amount = 85m
                }
            });

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = memberKey, Email = "spa-buyer@example.com" });

        var postPurchaseMock = new Mock<IPostPurchaseUpsellService>();
        postPurchaseMock
            .Setup(x => x.InitializePostPurchaseAsync(It.IsAny<InitializePostPurchaseParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Merchello.Core.Shared.OperationResult<bool>.Ok(true));

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));
        storefrontContextMock
            .Setup(x => x.GetBasketAvailabilityAsync(
                It.IsAny<IReadOnlyList<LineItem>>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasketLocationAvailability(true, []));

        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            postPurchaseMock.Object,
            new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            new Mock<ILogger<CheckoutPaymentGuardService>>().Object);

        var savedPaymentService = new CheckoutSavedPaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            savedMethodServiceMock.Object,
            _invoiceService,
            _checkoutService,
            _fixture.GetService<ICustomerService>(),
            memberManagerMock.Object,
            guardService,
            new Mock<ILogger<CheckoutSavedPaymentService>>().Object,
            _checkoutSessionService,
            storefrontContextMock.Object);

        var apiResult = await savedPaymentService.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            InvoiceId = null,
            SavedPaymentMethodId = savedMethodId,
            IdempotencyKey = "spa-saved-key-1"
        });

        apiResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var dto = apiResult.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        dto.Success.ShouldBeTrue();
        dto.InvoiceId.ShouldNotBe(Guid.Empty);
        dto.PaymentId.ShouldNotBeNull();
        dto.HasPostPurchaseOffers.ShouldBeTrue();
        dto.RedirectUrl.ShouldNotBeNull();
        dto.RedirectUrl.ShouldContain($"/checkout/post-purchase/{dto.InvoiceId}");
    }

    [Fact]
    public async Task ExpressPaymentService_WidgetCreateAndCapture_ReturnsInvoiceIdHonorsReturnUrlsAndResolvesSessionInvoice()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts([new ShippingCost { CountryCode = "US", Cost = 5m }]);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 0m);
        var productRoot = dataBuilder.CreateProductRoot("SPA Mouse", taxGroup);
        var product = dataBuilder.CreateProduct("Wireless", productRoot, price: 40m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "US" });
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var address = new Address
        {
            Name = "Jamie Lee",
            Email = "jamie@example.com",
            AddressOne = "456 Widget Ave",
            TownCity = "Seattle",
            CountyState = new CountyState { Name = "Washington", RegionCode = "WA" },
            PostalCode = "98101",
            Country = "United States",
            CountryCode = "US"
        };
        await _checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = address,
            Shipping = address,
            SameAsBilling = true
        });

        var groupingResult = await _checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters
        {
            Basket = basket,
            Session = await _checkoutSessionService.GetSessionAsync(basket.Id)
        });
        groupingResult.Groups.ShouldNotBeEmpty();
        var groupId = groupingResult.Groups[0].GroupId;

        await _checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
        {
            BasketId = basket.Id,
            Selections = new Dictionary<Guid, string> { [groupId] = $"so:{shippingOption.Id}" }
        });

        PaymentRequest? capturedCreateRequest = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "paypal",
                DisplayName = "PayPal",
                IntegrationType = PaymentIntegrationType.Widget,
                ShowInCheckoutByDefault = true,
                IsExpressCheckout = true
            }
        ]);
        providerMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((req, _) => capturedCreateRequest = req)
            .ReturnsAsync(new PaymentSessionResult
            {
                Success = true,
                SessionId = "PP-ORDER-42",
                IntegrationType = PaymentIntegrationType.Widget,
                SdkConfiguration = new Dictionary<string, object> { ["orderId"] = "PP-ORDER-42" }
            });
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentResult
            {
                Success = true,
                TransactionId = "PP-CAP-42",
                Status = PaymentResultStatus.Completed,
                Amount = 45m
            });

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("paypal", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true }));

        var postPurchaseMock = new Mock<IPostPurchaseUpsellService>();
        postPurchaseMock
            .Setup(x => x.InitializePostPurchaseAsync(It.IsAny<InitializePostPurchaseParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Merchello.Core.Shared.OperationResult<bool>.Ok(true));

        var expressService = CreateExpressPaymentService(postPurchaseMock.Object);

        // 1. Create widget order with custom SPA return/cancel URLs
        var createResult = await expressService.CreateWidgetOrderAsync("paypal", new CreateWidgetOrderDto
        {
            MethodAlias = "paypal",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });

        createResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var createDto = createResult.Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();
        createDto.Success.ShouldBeTrue();
        createDto.OrderId.ShouldBe("PP-ORDER-42");
        createDto.InvoiceId.ShouldNotBeNull();
        createDto.InvoiceId!.Value.ShouldNotBe(Guid.Empty);
        capturedCreateRequest.ShouldNotBeNull();
        capturedCreateRequest.ReturnUrl.ShouldBe("https://shop.example.com/checkout/return");
        capturedCreateRequest.CancelUrl.ShouldBe("https://shop.example.com/checkout/cancel");

        // 2. Capture widget order WITHOUT passing InvoiceId (resolves from checkout session!)
        var captureResult = await expressService.CaptureWidgetOrderAsync("paypal", new CaptureWidgetOrderDto
        {
            OrderId = "PP-ORDER-42",
            InvoiceId = Guid.Empty
        });

        captureResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var captureDto = captureResult.Payload.ShouldBeOfType<CaptureWidgetOrderResultDto>();
        captureDto.Success.ShouldBeTrue();
        captureDto.InvoiceId.ShouldBe(createDto.InvoiceId.Value);
        captureDto.HasPostPurchaseOffers.ShouldBeTrue();
        captureDto.RedirectUrl.ShouldNotBeNull();
        captureDto.RedirectUrl.ShouldContain($"/checkout/post-purchase/{createDto.InvoiceId.Value}");
    }

    [Fact]
    public async Task CreateExpressPaymentIntentAsync_HonorsCustomSpaReturnAndCancelUrls()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 0m);
        var productRoot = dataBuilder.CreateProductRoot("SPA Mug", taxGroup);
        var product = dataBuilder.CreateProduct("Ceramic", productRoot, price: 25m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 5);
        await dataBuilder.SaveChangesAsync();

        var basket = _checkoutService.CreateBasket("USD", "$");
        var lineItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, lineItem, "US");
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "US" });
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        PaymentRequest? capturedIntentRequest = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "paypal",
                DisplayName = "PayPal",
                IntegrationType = PaymentIntegrationType.Widget,
                ShowInCheckoutByDefault = true,
                IsExpressCheckout = true
            }
        ]);
        providerMock
            .Setup(x => x.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((req, _) => capturedIntentRequest = req)
            .ReturnsAsync(new PaymentSessionResult
            {
                Success = true,
                SessionId = "PP-EXPRESS-99",
                IntegrationType = PaymentIntegrationType.Widget
            });

        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("paypal", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                providerMock.Object,
                new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true }));

        var expressService = CreateExpressPaymentService(new Mock<IPostPurchaseUpsellService>().Object);

        var result = await expressService.CreateExpressPaymentIntentAsync(new ExpressPaymentIntentRequestDto
        {
            ProviderAlias = "paypal",
            MethodAlias = "paypal",
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://shop.example.com/express/return",
            CancelUrl = "https://shop.example.com/express/cancel"
        });

        result.StatusCode.ShouldBe(StatusCodes.Status200OK);
        capturedIntentRequest.ShouldNotBeNull();
        capturedIntentRequest.ReturnUrl.ShouldBe("https://shop.example.com/express/return");
        capturedIntentRequest.CancelUrl.ShouldBe("https://shop.example.com/express/cancel");
    }

    #endregion

    #region Helpers

    private CheckoutApiController CreateCheckoutApiController(
        ICheckoutService checkoutService,
        IDataProtectionProvider dataProtectionProvider,
        IInvoiceService invoiceService,
        ICustomerService? customerService = null,
        IMemberManager? memberManager = null,
        IUpsellEngine? upsellEngine = null,
        IMediaUrlResolver? mediaUrlResolver = null)
    {
        var displayContext = new StorefrontDisplayContext(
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

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(displayContext);

        var currencyConversion = _fixture.GetService<ICurrencyConversionService>();
        var checkoutDtoMapper = new CheckoutDtoMapper(
            storefrontContextMock.Object,
            _currencyService,
            _fixture.GetService<IOptions<MerchelloSettings>>());

        return new CheckoutApiController(
            checkoutService,
            _checkoutSessionService,
            new Mock<ICheckoutValidator>().Object,
            new Mock<ICheckoutMemberService>().Object,
            new Mock<ICheckoutDiscountService>().Object,
            new Mock<IAddressLookupService>().Object,
            new Mock<IRateLimiter>().Object,
            storefrontContextMock.Object,
            checkoutDtoMapper,
            currencyConversion,
            _currencyService,
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            new Mock<ILogger<CheckoutApiController>>().Object,
            customerService: customerService,
            memberManager: memberManager,
            dataProtectionProvider: dataProtectionProvider,
            invoiceService: invoiceService,
            upsellEngine: upsellEngine,
            mediaUrlResolver: mediaUrlResolver);
    }

    private CheckoutExpressPaymentService CreateExpressPaymentService(IPostPurchaseUpsellService postPurchaseUpsellService)
    {
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("USD", "$", 2, 1m, "USD"));
        storefrontContextMock
            .Setup(x => x.GetBasketAvailabilityAsync(
                It.IsAny<IReadOnlyList<LineItem>>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasketLocationAvailability(true, []));
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: "USD",
                CurrencySymbol: "$",
                DecimalPlaces: 2,
                ExchangeRate: 1m,
                StoreCurrencyCode: "USD",
                DisplayPricesIncTax: false,
                TaxCountryCode: "US",
                TaxRegionCode: null,
                IsShippingTaxable: false,
                ShippingTaxRate: null));

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.IsLoggedIn()).Returns(false);

        var httpContextAccessor = _fixture.GetService<IHttpContextAccessor>();

        var guardService = new CheckoutPaymentGuardService(
            _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            postPurchaseUpsellService,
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

    private static DefaultHttpContext CreateHttpContextWithCookies(Dictionary<string, string> cookies)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Headers.Cookie = string.Join("; ", cookies.Select(kvp => $"{kvp.Key}={kvp.Value}"));
        return httpContext;
    }

    #endregion
}
