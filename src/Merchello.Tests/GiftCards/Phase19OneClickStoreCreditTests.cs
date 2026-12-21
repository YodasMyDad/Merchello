using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.GiftCards;

[Collection("Integration Tests")]
public class Phase19OneClickStoreCreditTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IGiftCardService _giftCardService;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly ICustomerService _customerService;
    private readonly ICustomerAccountService _customerAccountService;
    private readonly ICurrencyService _currencyService;
    private readonly IPaymentService _paymentService;

    public Phase19OneClickStoreCreditTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _giftCardService = fixture.GetService<IGiftCardService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
        _customerService = fixture.GetService<ICustomerService>();
        _customerAccountService = fixture.GetService<ICustomerAccountService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    private CheckoutGiftCardsApiController CreateController(
        Mock<IMemberManager>? memberManagerMock = null,
        Mock<ICheckoutService>? checkoutServiceMock = null,
        Mock<IMerchelloStoreSettingsService>? storeSettingsMock = null,
        bool includeCsrfHeader = true,
        string currencyCode = "USD")
    {
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock.Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 20));

        var storefrontMock = new Mock<IStorefrontContextService>();
        storefrontMock.Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext(
                CurrencyCode: currencyCode,
                CurrencySymbol: currencyCode == "GBP" ? "£" : "$",
                DecimalPlaces: 2,
                ExchangeRate: 1m,
                StoreCurrencyCode: currencyCode,
                DisplayPricesIncTax: false,
                TaxCountryCode: "US",
                TaxRegionCode: null));

        var controller = new CheckoutGiftCardsApiController(
            _giftCardService,
            checkoutServiceMock?.Object ?? _checkoutService,
            _checkoutSessionService,
            storefrontMock.Object,
            _currencyService,
            rateLimiterMock.Object,
            memberManager: memberManagerMock?.Object,
            customerService: _customerService,
            storeSettingsService: storeSettingsMock?.Object);

        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("shop.example.com");
        if (includeCsrfHeader)
        {
            http.Request.Headers["X-Requested-With"] = "fetch";
        }
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private static Mock<IMemberManager> MockSignedInMember(Guid memberKey, string email)
    {
        var member = new MemberIdentityUser
        {
            Key = memberKey,
            Email = email,
            UserName = email
        };
        var mock = new Mock<IMemberManager>();
        mock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(member);
        return mock;
    }

    [Fact]
    public async Task GetAvailableStoreCreditForCustomerAsync_OrdersFifoByExpiryAndFiltersStandardPinCurrencyAndForeignCards()
    {
        var builder = _fixture.CreateDataBuilder();
        var customerA = builder.CreateCustomer(email: "credit.a@example.com");
        var customerB = builder.CreateCustomer(email: "credit.b@example.com");
        await builder.SaveChangesAsync();

        // Expiring later ($20)
        var creditLater = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customerA.Id,
            ExpirationDate = DateTime.UtcNow.AddDays(60),
            ActivateImmediately = true
        })).ResultObject!;

        // Expiring sooner ($15) -> should come FIRST (FIFO)
        var creditSooner = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 15m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customerA.Id,
            ExpirationDate = DateTime.UtcNow.AddDays(10),
            ActivateImmediately = true
        })).ResultObject!;

        // Excluded: Standard gift card
        await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            CardType = GiftCardType.Digital,
            IssuedToCustomerId = customerA.Id,
            ActivateImmediately = true
        });

        // Excluded: PIN-protected store credit
        await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 40m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customerA.Id,
            Pin = "1234",
            ActivateImmediately = true
        });

        // Excluded: Different currency (GBP)
        await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 30m,
            CurrencyCode = "GBP",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customerA.Id,
            ActivateImmediately = true
        });

        // Excluded: Belongs to Customer B (even with Customer A's email as RecipientEmail!)
        await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 100m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customerB.Id,
            RecipientEmail = customerA.Email,
            ActivateImmediately = true
        });

        var available = await _giftCardService.GetAvailableStoreCreditForCustomerAsync(customerA.Id, "USD");
        available.Count.ShouldBe(2);
        available[0].Id.ShouldBe(creditSooner.Id);
        available[1].Id.ShouldBe(creditLater.Id);

        // Security fix verification: Customer A's GetGiftCardsForCustomerAsync must NOT see Customer B's card
        var customerACards = await _giftCardService.GetGiftCardsForCustomerAsync(customerA.Id, customerA.Email);
        customerACards.Any(c => c.IssuedToCustomerId == customerB.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task ApplyAndRemoveStoreCredit_EnforcesCsrfAuthAndAppliesFifoWithoutLeakingRawCodes()
    {
        var builder = _fixture.CreateDataBuilder();
        var memberKey = Guid.NewGuid();
        var customer = builder.CreateCustomer(email: "member.credit@example.com");
        customer.MemberKey = memberKey;
        await builder.SaveChangesAsync();

        var credit1 = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 15m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customer.Id,
            ExpirationDate = DateTime.UtcNow.AddDays(5),
            ActivateImmediately = true
        })).ResultObject!;

        var credit2 = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IssuedToCustomerId = customer.Id,
            ExpirationDate = DateTime.UtcNow.AddDays(30),
            ActivateImmediately = true
        })).ResultObject!;

        var standardCard = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 5m,
            CurrencyCode = "USD",
            CardType = GiftCardType.Digital,
            ActivateImmediately = true
        })).ResultObject!;

        var basket = _checkoutService.CreateBasket("USD", "$");
        basket.LineItems.Add(new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "SC-TEST-SKU",
            Name = "Test Item",
            Quantity = 1,
            Amount = 30m,
            LineItemType = LineItemType.Product
        });
        basket.SubTotal = 30m;
        basket.Total = 30m;
        basket.CustomerId = customer.Id;

        var checkoutMock = new Mock<ICheckoutService>();
        checkoutMock.Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        // 1. Missing CSRF header -> 403 Forbidden
        var noCsrfController = CreateController(MockSignedInMember(memberKey, customer.Email), checkoutMock, includeCsrfHeader: false);
        var csrfRes = await noCsrfController.ApplyStoreCredit(null);
        csrfRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 2. Unauthenticated guest -> 401 Unauthorized
        var guestMemberMock = new Mock<IMemberManager>();
        guestMemberMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync((MemberIdentityUser?)null);
        var guestController = CreateController(guestMemberMock, checkoutMock);
        var unauthRes = await guestController.ApplyStoreCredit(null);
        unauthRes.ShouldBeOfType<UnauthorizedObjectResult>();

        // 3. Authenticated member: apply a standard gift card ($5) first, then 1-click apply store credit
        var memberController = CreateController(MockSignedInMember(memberKey, customer.Email), checkoutMock);
        var stdRes = await memberController.ApplyGiftCard(new ApplyGiftCardDto { Code = standardCard.Code });
        stdRes.ShouldBeOfType<OkObjectResult>();

        var applyRes = await memberController.ApplyStoreCredit(null);
        var okApply = applyRes.ShouldBeOfType<OkObjectResult>();
        var dto = okApply.Value.ShouldBeOfType<GiftCardCheckoutResultDto>();

        dto.Success.ShouldBeTrue();
        dto.AppliedGiftCards.Count.ShouldBe(3); // $5 standard + $15 credit1 + $10 from credit2
        dto.GiftCardTotal.ShouldBe(30m);
        dto.RemainingBalanceDue.ShouldBe(0m);
        dto.IsFullyCoveredByGiftCards.ShouldBeTrue();
        dto.AvailableStoreCredit.ShouldNotBeNull();
        dto.AvailableStoreCredit!.TotalBalance.ShouldBe(35m);
        dto.AvailableStoreCredit.AppliedAmount.ShouldBe(25m);
        dto.AvailableStoreCredit.RemainingAvailableBalance.ShouldBe(10m);
        dto.AvailableStoreCredit.IsApplied.ShouldBeTrue();

        // Never leak raw store credit code in serialized response
        var serialized = JsonSerializer.Serialize(dto);
        serialized.ShouldNotContain(credit1.Code);
        serialized.ShouldNotContain(credit2.Code);

        // 4. RemoveStoreCredit removes ONLY account store credit and preserves the manual standard gift card
        var removeRes = await memberController.RemoveStoreCredit();
        var okRemove = removeRes.ShouldBeOfType<OkObjectResult>();
        var afterRemove = okRemove.Value.ShouldBeOfType<GiftCardCheckoutResultDto>();
        afterRemove.AppliedGiftCards.Count.ShouldBe(1);
        afterRemove.AppliedGiftCards[0].GiftCardId.ShouldBe(standardCard.Id);
        afterRemove.AppliedGiftCards[0].IsStoreCredit.ShouldBeFalse();
        afterRemove.AvailableStoreCredit!.IsApplied.ShouldBeFalse();
        afterRemove.AvailableStoreCredit.AppliedAmount.ShouldBe(0m);
    }

    [Fact]
    public async Task PruneForeignAccountStoreCredit_AndAccountPortalMetadata_AndLegacySessionCompatibility()
    {
        var builder = _fixture.CreateDataBuilder();
        var customerA = builder.CreateCustomer(email: "portal.a@example.com");
        var customerB = builder.CreateCustomer(email: "portal.b@example.com");
        await builder.SaveChangesAsync();

        await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 45m,
            CurrencyCode = "USD",
            CardType = GiftCardType.StoreCredit,
            IsReloadable = true,
            IssuedToCustomerId = customerA.Id,
            ActivateImmediately = true
        });

        // Account Portal returns CardType, CardTypeLabel, IsStoreCredit, IsReloadable
        var portalCards = await _customerAccountService.GetGiftCardsAsync(customerA.Id, customerA.Email);
        portalCards.Count.ShouldBe(1);
        portalCards[0].CardType.ShouldBe(GiftCardType.StoreCredit);
        portalCards[0].CardTypeLabel.ShouldBe("Store Credit");
        portalCards[0].IsStoreCredit.ShouldBeTrue();
        portalCards[0].IsReloadable.ShouldBeTrue();

        // PruneForeignAccountStoreCredit removes Customer A's store credit when signed out or switched to Customer B
        var sessionItems = new List<AppliedGiftCardSessionItem>
        {
            new() { GiftCardId = Guid.NewGuid(), Code = "SC-1", MaskedCode = "****-1111", CurrencyCode = "USD", CardType = GiftCardType.StoreCredit, AppliedAmount = 20m, OwnerCustomerId = customerA.Id },
            new() { GiftCardId = Guid.NewGuid(), Code = "GC-1", MaskedCode = "****-2222", CurrencyCode = "USD", CardType = GiftCardType.Digital, AppliedAmount = 10m, OwnerCustomerId = null }
        };

        var (prunedForB, changedForB) = CheckoutGiftCardHelper.PruneForeignAccountStoreCredit(sessionItems, customerB.Id);
        changedForB.ShouldBeTrue();
        prunedForB.Count.ShouldBe(1);
        prunedForB[0].Code.ShouldBe("GC-1");

        // Upgrade compatibility: legacy AppliedGiftCardSessionItem JSON without CardType/OwnerCustomerId deserializes cleanly
        var legacyJson = """{"GiftCardId":"11111111-1111-1111-1111-111111111111","Code":"LEGACY-GC","MaskedCode":"****-GC","CurrencyCode":"USD","AppliedAmount":12.50,"AvailableBalance":25.00}""";
        var deserialized = JsonSerializer.Deserialize<AppliedGiftCardSessionItem>(legacyJson);
        deserialized.ShouldNotBeNull();
        deserialized!.CardType.ShouldBe(GiftCardType.Digital);
        deserialized.OwnerCustomerId.ShouldBeNull();
    }
}
