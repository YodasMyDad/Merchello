using System.Net;
using System.Security.Claims;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
/// Verifies that <see cref="GuestCheckoutPolicy.GuestOnly"/> hides/blocks account auth flows and
/// completely decouples standard physical checkouts from existing Umbraco Member sessions, while
/// preserving account requirements for digital and subscription baskets.
/// </summary>
[Collection("Integration Tests")]
public class GuestOnlyCheckoutPolicyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GuestOnlyCheckoutPolicyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task IsGuestOnlyCheckoutAsync_TrueForPhysicalBasket_FalseForDigitalSubscriptionOrAllowGuest()
    {
        var storeSettingsMock = CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly);
        var checkoutServiceMock = new Mock<ICheckoutService>();
        var physicalBasket = CreatePhysicalBasket();
        var digitalBasket = CreatePhysicalBasket();
        var subscriptionBasket = CreateSubscriptionBasket();

        checkoutServiceMock
            .Setup(x => x.BasketHasDigitalProductsAsync(
                It.Is<BasketHasDigitalProductsParameters>(p => p.Basket == physicalBasket),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        checkoutServiceMock
            .Setup(x => x.BasketHasDigitalProductsAsync(
                It.Is<BasketHasDigitalProductsParameters>(p => p.Basket == digitalBasket),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var guard = CreateGuardService(checkoutServiceMock.Object, storeSettingsMock.Object);

        (await guard.IsGuestOnlyCheckoutAsync(physicalBasket)).ShouldBeTrue();
        (await guard.IsGuestOnlyCheckoutAsync(digitalBasket)).ShouldBeFalse();
        (await guard.IsGuestOnlyCheckoutAsync(subscriptionBasket)).ShouldBeFalse();

        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Checkout = new CheckoutSettings { GuestCheckoutPolicy = GuestCheckoutPolicy.AllowGuest }
            });
        (await guard.IsGuestOnlyCheckoutAsync(physicalBasket)).ShouldBeFalse();
    }

    [Fact]
    public async Task CheckoutStateService_GuestOnly_DecouplesLoggedInSiteMemberForPhysicalBasket_ButKeepsMemberForDigital()
    {
        var memberKey = Guid.NewGuid();
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.IsLoggedIn()).Returns(true);
        memberManagerMock.Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = memberKey, Email = "site-member@example.com" });

        var physicalBasket = CreatePhysicalBasket();
        physicalBasket.BillingAddress.Email = "guest-buyer@example.com";

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(x => x.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(physicalBasket);
        checkoutServiceMock.Setup(x => x.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock.Setup(x => x.GetSessionAsync(physicalBasket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutSession
            {
                BasketId = physicalBasket.Id,
                BillingAddress = new Address { Email = "guest-buyer@example.com" },
                ShippingAddress = new Address()
            });

        var savedPaymentServiceMock = new Mock<ICheckoutSavedPaymentService>();
        savedPaymentServiceMock.Setup(x => x.GetPaymentOptionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckoutApiResult.Ok(new CheckoutPaymentOptionsDto
            {
                Providers = [],
                CanSavePaymentMethods = true,
                SavedPaymentMethods =
                [
                    new StorefrontSavedMethodDto
                    {
                        Id = Guid.NewGuid(),
                        ProviderAlias = "stripe",
                        DisplayLabel = "Visa ending in 4242"
                    }
                ]
            }));

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock.Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));
        storefrontContextMock.Setup(x => x.GetShippingLocationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShippingLocation("US", "United States", null, null));

        var discountServiceMock = new Mock<IDiscountService>();
        discountServiceMock.Setup(x => x.HasActiveCodeDiscountsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var addressLookupMock = new Mock<IAddressLookupService>();
        addressLookupMock.Setup(x => x.GetClientConfigAsync(It.IsAny<Merchello.Core.AddressLookup.Services.Parameters.GetAddressLookupClientConfigParameters?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AddressLookupClientConfigDto { IsEnabled = false });

        var dtoMapperMock = new Mock<ICheckoutDtoMapper>();
        dtoMapperMock.Setup(x => x.MapBasketToDtoAsync(physicalBasket, It.IsAny<StorefrontDisplayContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutBasketDto { Id = physicalBasket.Id, Currency = "USD", CurrencySymbol = "$", DisplayTotal = 50m });
        dtoMapperMock.Setup(x => x.MapAddressToDto(It.IsAny<Address>())).Returns(new AddressDto());

        var storeSettingsMock = CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly);
        var guard = CreateGuardService(checkoutServiceMock.Object, storeSettingsMock.Object, memberManagerMock.Object);

        var stateService = new CheckoutStateService(
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            dtoMapperMock.Object,
            guard,
            savedPaymentServiceMock.Object,
            Mock.Of<ICheckoutExpressPaymentService>(),
            storefrontContextMock.Object,
            _fixture.GetService<ICurrencyService>(),
            discountServiceMock.Object,
            addressLookupMock.Object,
            _fixture.GetService<AddressFactory>(),
            memberManagerMock.Object,
            Options.Create(new CheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutStateService>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        // 1. Physical basket under GuestOnly: completely decoupled from Umbraco Member session
        var physicalState = await stateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            IncludePaymentOptions = true,
            IncludeUpsells = false,
            PrecomputedShippingGroups = []
        });

        physicalState.GuestCheckoutPolicy.ShouldBe("GuestOnly");
        physicalState.IsLoggedIn.ShouldBeFalse();
        physicalState.MemberEmail.ShouldBeNull();
        physicalState.Email.ShouldBe("guest-buyer@example.com");
        physicalState.SavedPaymentMethods.ShouldBeEmpty();
        physicalState.CanSavePaymentMethods.ShouldBeFalse();

        // 2. Digital basket under GuestOnly: member session remains active because digital orders require an account
        var digitalState = await stateService.GetCheckoutStateAsync(new GetCheckoutStateParameters
        {
            IncludePaymentOptions = true,
            IncludeUpsells = false,
            PrecomputedShippingGroups = [],
            PrecomputedHasDigitalProducts = true
        });

        digitalState.IsLoggedIn.ShouldBeTrue();
        digitalState.MemberEmail.ShouldBe("site-member@example.com");
        digitalState.Email.ShouldBe("site-member@example.com");
        digitalState.SavedPaymentMethods.Count.ShouldBe(1);
        digitalState.CanSavePaymentMethods.ShouldBeTrue();
    }

    [Fact]
    public async Task CheckoutApiController_GuestOnly_BlocksAuthEndpointsPreservesGuestEmailAndHidesSavedAddresses()
    {
        var memberKey = Guid.NewGuid();
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.IsLoggedIn()).Returns(true);
        memberManagerMock.Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = memberKey, Email = "site-member@example.com" });

        var physicalBasket = CreatePhysicalBasket();
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(x => x.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(physicalBasket);
        checkoutServiceMock.Setup(x => x.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        var customerAddressServiceMock = new Mock<ICustomerAddressService>();
        var storeSettingsMock = CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly);

        var controller = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            memberServiceMock.Object,
            memberManagerMock.Object,
            storeSettingsMock.Object,
            customerAddressService: customerAddressServiceMock.Object);

        // SignIn blocked
        var signInResult = await controller.SignIn(new SignInRequestDto { Email = "a@example.com", Password = "Password123!" }, CancellationToken.None);
        var signInBad = signInResult.ShouldBeOfType<BadRequestObjectResult>();
        signInBad.Value.ShouldBeOfType<SignInResultDto>().Success.ShouldBeFalse();
        memberServiceMock.Verify(x => x.SignInAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // SignOut blocked (must not log the shopper out of the host site's Umbraco Members area)
        var signOutResult = await controller.SignOut(CancellationToken.None);
        signOutResult.ShouldBeOfType<BadRequestObjectResult>();
        memberServiceMock.Verify(x => x.SignOutAsync(It.IsAny<CancellationToken>()), Times.Never);

        // ForgotPassword suppressed cleanly without calling Umbraco Identity
        var forgotResult = await controller.ForgotPassword(new ForgotPasswordRequestDto { Email = "site-member@example.com" }, CancellationToken.None);
        forgotResult.ShouldBeOfType<OkObjectResult>();
        memberServiceMock.Verify(x => x.InitiatePasswordResetAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        // SavedAddresses returns empty list without touching customer addresses
        var savedAddressesResult = await controller.GetSavedAddresses(CancellationToken.None);
        var savedOk = savedAddressesResult.ShouldBeOfType<OkObjectResult>();
        savedOk.Value.ShouldBeOfType<List<CustomerAddressDto>>().ShouldBeEmpty();
        customerAddressServiceMock.Verify(x => x.GetByCustomerIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        // CaptureEmail keeps the typed guest email rather than overwriting with the site member's email
        string? capturedEmail = null;
        sessionServiceMock
            .Setup(x => x.SaveEmailAsync(physicalBasket.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, CancellationToken>((_, email, _) => capturedEmail = email)
            .Returns(Task.CompletedTask);
        var captureResult = await controller.CaptureEmail(new CheckEmailRequestDto { Email = "guest-checkout@example.com" }, CancellationToken.None);
        captureResult.ShouldBeOfType<OkObjectResult>();
        capturedEmail.ShouldBe("guest-checkout@example.com");
        physicalBasket.BillingAddress.Email.ShouldBe("guest-checkout@example.com");

        // Digital basket under GuestOnly still allows SignIn
        checkoutServiceMock.Setup(x => x.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        memberServiceMock.Setup(x => x.SignInAsync("digital@example.com", "Password123!", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SignInResultDto { Success = true, MemberKey = memberKey });
        var digitalSignIn = await controller.SignIn(new SignInRequestDto { Email = "digital@example.com", Password = "Password123!" }, CancellationToken.None);
        digitalSignIn.ShouldBeOfType<OkObjectResult>()
            .Value.ShouldBeOfType<SignInResultDto>().Success.ShouldBeTrue();
    }

    [Fact]
    public async Task GetOrderConfirmation_LoggedInUnlinkedSiteMemberWithValidToken_SucceedsForGuestOnlyAndGuestOrders_RejectsOtherMemberOrders()
    {
        var dataProtection = DataProtectionProvider.Create("Merchello.Tests.GuestOnly");
        var siteMemberKey = Guid.NewGuid();
        var otherMemberKey = Guid.NewGuid();
        var guestCustomerId = Guid.NewGuid();
        var memberCustomerId = Guid.NewGuid();
        var guestInvoiceId = Guid.NewGuid();
        var memberInvoiceId = Guid.NewGuid();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = siteMemberKey, Email = "site-member@example.com" });

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(x => x.GetOrderConfirmationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => new OrderConfirmationDto
            {
                InvoiceId = id,
                InvoiceNumber = "INV-GUEST-1",
                CurrencySymbol = "$",
                DisplayCurrencyCode = "USD",
                DisplayCurrencySymbol = "$",
                Total = 25m,
                FormattedTotal = "$25.00"
            });

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(x => x.GetInvoiceAsync(guestInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = guestInvoiceId, CustomerId = guestCustomerId, CurrencyCode = "USD", StoreCurrencyCode = "USD", Total = 25m });
        invoiceServiceMock.Setup(x => x.GetInvoiceAsync(memberInvoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = memberInvoiceId, CustomerId = memberCustomerId, CurrencyCode = "USD", StoreCurrencyCode = "USD", Total = 25m });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock.Setup(x => x.GetByMemberKeyAsync(siteMemberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Customer?)null);
        customerServiceMock.Setup(x => x.GetByIdAsync(guestCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = guestCustomerId, Email = "guest@example.com", MemberKey = null });
        customerServiceMock.Setup(x => x.GetByIdAsync(memberCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = memberCustomerId, Email = "other@example.com", MemberKey = otherMemberKey });

        // 1. GuestOnly policy + valid token -> 200 OK even when logged into a separate Umbraco Members area
        var guestOnlyController = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutMemberService>(),
            memberManagerMock.Object,
            CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly).Object,
            dataProtection: dataProtection,
            invoiceService: invoiceServiceMock.Object,
            customerService: customerServiceMock.Object,
            cookies: new Dictionary<string, string>
            {
                [Constants.Cookies.ConfirmationToken] = ConfirmationTokenHelper.CreateToken(dataProtection, guestInvoiceId)
            });

        (await guestOnlyController.GetOrderConfirmation(guestInvoiceId, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();

        // 2. GuestOnly policy + missing token -> 403 Forbidden (site member login does not authorize guest-only confirmation)
        var guestOnlyNoTokenController = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutMemberService>(),
            memberManagerMock.Object,
            CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly).Object,
            dataProtection: dataProtection,
            invoiceService: invoiceServiceMock.Object,
            customerService: customerServiceMock.Object);

        var noTokenRes = (await guestOnlyNoTokenController.GetOrderConfirmation(guestInvoiceId, CancellationToken.None))
            .ShouldBeOfType<ObjectResult>();
        noTokenRes.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 3. AllowGuest policy + unlinked site member + valid token for guest order -> 200 OK
        var allowGuestController = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutMemberService>(),
            memberManagerMock.Object,
            CreateStoreSettingsMock(GuestCheckoutPolicy.AllowGuest).Object,
            dataProtection: dataProtection,
            invoiceService: invoiceServiceMock.Object,
            customerService: customerServiceMock.Object,
            cookies: new Dictionary<string, string>
            {
                [Constants.Cookies.ConfirmationToken] = ConfirmationTokenHelper.CreateToken(dataProtection, guestInvoiceId)
            });

        (await allowGuestController.GetOrderConfirmation(guestInvoiceId, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();

        // 4. AllowGuest policy + unlinked site member + valid token for another member's order -> 403 Forbidden
        var allowGuestOtherMemberController = CreateCheckoutApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutMemberService>(),
            memberManagerMock.Object,
            CreateStoreSettingsMock(GuestCheckoutPolicy.AllowGuest).Object,
            dataProtection: dataProtection,
            invoiceService: invoiceServiceMock.Object,
            customerService: customerServiceMock.Object,
            cookies: new Dictionary<string, string>
            {
                [Constants.Cookies.ConfirmationToken] = ConfirmationTokenHelper.CreateToken(dataProtection, memberInvoiceId)
            });

        var otherMemberRes = (await allowGuestOtherMemberController.GetOrderConfirmation(memberInvoiceId, CancellationToken.None))
            .ShouldBeOfType<ObjectResult>();
        otherMemberRes.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task CheckoutService_SaveAddressesAsync_GuestOnly_SkipsMemberCreationForPhysicalBasket_AllowsForSubscriptionBasket()
    {
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        memberServiceMock.Setup(x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        var storeSettingsMock = CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly);

        var checkoutService = new CheckoutService(
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Merchello.Core.Data.MerchelloDbContext>>(),
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<IBasketCalculationService>(),
            _fixture.GetService<IOrderConfirmationService>(),
            _fixture.GetService<ICheckoutProtocolStateService>(),
            _fixture.GetService<Merchello.Core.Shipping.Services.Interfaces.IShippingCostResolver>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new MerchelloSettings()),
            _fixture.GetService<IOrderGroupingStrategyResolver>(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IWarehouseService>(),
            _fixture.GetService<IInvoiceService>(),
            _fixture.GetService<ILocalityCatalog>(),
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            NullLogger<CheckoutService>.Instance,
            checkoutMemberService: memberServiceMock.Object,
            customerService: _fixture.GetService<ICustomerService>(),
            storeSettingsService: storeSettingsMock.Object);

        var billingDto = new AddressDto
        {
            Name = "Guest Shopper",
            AddressOne = "10 High Street",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB",
            Country = "United Kingdom"
        };

        // 1. Physical basket under GuestOnly: Password is ignored and CreateMemberAsync is never called
        var physicalBasket = checkoutService.CreateBasket("USD", "$");
        physicalBasket.LineItems.Add(CreatePhysicalLineItem());
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = physicalBasket });

        var physicalResult = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = physicalBasket,
            Email = "physical-guest@example.com",
            BillingAddress = billingDto,
            ShippingSameAsBilling = true,
            Password = "StrongPassword123!"
        });

        physicalResult.Success.ShouldBeTrue();
        memberServiceMock.Verify(
            x => x.CreateMemberAsync(It.IsAny<CreateCheckoutMemberParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // 2. Subscription basket under GuestOnly: CreateMemberAsync is still invoked because subscriptions require an account
        var subBasket = checkoutService.CreateBasket("USD", "$");
        subBasket.LineItems.Add(CreateSubscriptionLineItem());
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = subBasket });

        var subResult = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = subBasket,
            Email = "sub-buyer@example.com",
            BillingAddress = billingDto,
            ShippingSameAsBilling = true,
            Password = "StrongPassword123!"
        });

        subResult.Success.ShouldBeTrue();
        memberServiceMock.Verify(
            x => x.CreateMemberAsync(
                It.Is<CreateCheckoutMemberParameters>(p => p.Email == "sub-buyer@example.com"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CheckoutSavedPaymentService_GuestOnly_HidesSavedMethodsAndRejectsSavedPaymentCharge()
    {
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var savedMethodId = Guid.NewGuid();
        var physicalBasket = CreatePhysicalBasket();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(x => x.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { Key = memberKey, Email = "site-member@example.com" });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock.Setup(x => x.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, MemberKey = memberKey, Email = "site-member@example.com" });

        var savedMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedMethodServiceMock.Setup(x => x.GetPaymentMethodAsync(savedMethodId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SavedPaymentMethod
            {
                Id = savedMethodId,
                CustomerId = customerId,
                ProviderAlias = "stripe",
                ProviderMethodId = "pm_test_1",
                DisplayLabel = "Visa ending in 4242"
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(x => x.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new PaymentMethodDto
                {
                    ProviderAlias = "stripe",
                    MethodAlias = "cards",
                    DisplayName = "Card",
                    SupportsVaulting = true,
                    ShowInCheckout = true
                }
            ]);
        providerManagerMock.Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerManagerMock.Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                IsEnabled = true,
                IsVaultingEnabled = true
            }));

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock.Setup(x => x.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(physicalBasket);
        checkoutServiceMock.Setup(x => x.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var guard = CreateGuardService(
            checkoutServiceMock.Object,
            CreateStoreSettingsMock(GuestCheckoutPolicy.GuestOnly).Object,
            memberManagerMock.Object);

        var savedPaymentService = new CheckoutSavedPaymentService(
            providerManagerMock.Object,
            Mock.Of<IPaymentService>(),
            savedMethodServiceMock.Object,
            Mock.Of<IInvoiceService>(),
            checkoutServiceMock.Object,
            customerServiceMock.Object,
            memberManagerMock.Object,
            guard,
            NullLogger<CheckoutSavedPaymentService>.Instance);

        var optionsResult = await savedPaymentService.GetPaymentOptionsAsync();
        var optionsDto = optionsResult.Payload.ShouldBeOfType<CheckoutPaymentOptionsDto>();
        optionsDto.CanSavePaymentMethods.ShouldBeFalse();
        optionsDto.SavedPaymentMethods.ShouldBeEmpty();
        savedMethodServiceMock.Verify(x => x.GetCustomerPaymentMethodsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        var processResult = await savedPaymentService.ProcessSavedPaymentAsync(new ProcessSavedPaymentMethodDto
        {
            SavedPaymentMethodId = savedMethodId
        });
        processResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        savedMethodServiceMock.Verify(x => x.ChargeAsync(It.IsAny<ChargeSavedMethodParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Mock<IMerchelloStoreSettingsService> CreateStoreSettingsMock(GuestCheckoutPolicy policy)
    {
        var mock = new Mock<IMerchelloStoreSettingsService>();
        mock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Checkout = new CheckoutSettings { GuestCheckoutPolicy = policy },
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD" }
            });
        return mock;
    }

    private static CheckoutPaymentGuardService CreateGuardService(
        ICheckoutService checkoutService,
        IMerchelloStoreSettingsService storeSettingsService,
        IMemberManager? memberManager = null)
    {
        return new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(),
            checkoutService,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManager ?? Mock.Of<IMemberManager>(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal() } },
            NullLogger<CheckoutPaymentGuardService>.Instance,
            storeSettingsService: storeSettingsService);
    }

    private CheckoutApiController CreateCheckoutApiController(
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        ICheckoutMemberService checkoutMemberService,
        IMemberManager memberManager,
        IMerchelloStoreSettingsService storeSettingsService,
        IDataProtectionProvider? dataProtection = null,
        IInvoiceService? invoiceService = null,
        ICustomerService? customerService = null,
        ICustomerAddressService? customerAddressService = null,
        Dictionary<string, string>? cookies = null)
    {
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 100));

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(x => x.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));

        var controller = new CheckoutApiController(
            checkoutService,
            checkoutSessionService,
            new CheckoutValidator(Options.Create(new CheckoutSettings())),
            checkoutMemberService,
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            rateLimiterMock.Object,
            storefrontContextMock.Object,
            Mock.Of<ICheckoutDtoMapper>(),
            _fixture.GetService<ICurrencyConversionService>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance,
            customerService: customerService,
            storeSettingsService: storeSettingsService,
            memberManager: memberManager,
            dataProtectionProvider: dataProtection,
            invoiceService: invoiceService,
            customerAddressService: customerAddressService);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        if (cookies is { Count: > 0 })
        {
            httpContext.Request.Headers.Cookie = string.Join("; ", cookies.Select(kvp => $"{kvp.Key}={kvp.Value}"));
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static Basket CreatePhysicalBasket() => new()
    {
        Id = Guid.NewGuid(),
        Currency = "USD",
        CurrencySymbol = "$",
        LineItems = [CreatePhysicalLineItem()]
    };

    private static Basket CreateSubscriptionBasket() => new()
    {
        Id = Guid.NewGuid(),
        Currency = "USD",
        CurrencySymbol = "$",
        LineItems = [CreateSubscriptionLineItem()]
    };

    private static LineItem CreatePhysicalLineItem() => new()
    {
        Id = Guid.NewGuid(),
        Sku = "TEE-001",
        Name = "Classic Tee",
        Quantity = 1,
        Amount = 25m,
        LineItemType = LineItemType.Product
    };

    private static LineItem CreateSubscriptionLineItem() => new()
    {
        Id = Guid.NewGuid(),
        Sku = "SUB-001",
        Name = "Monthly Coffee Box",
        Quantity = 1,
        Amount = 25m,
        LineItemType = LineItemType.Product,
        ExtendedData = new Dictionary<string, object>
        {
            [Constants.ExtendedDataKeys.IsSubscription] = true
        }
    };
}
