using System.Net;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Unit and controller tests for Phase 15 Shareable Discount Links (<c>/discount/{code}</c>,
/// <c>?discount=CODE</c> middleware, <see cref="PendingDiscountCodeService"/>) and the unified
/// Checkout Discount / Gift Card promo endpoint (<c>POST /api/merchello/checkout/promo-code/apply</c>).
/// </summary>
public class Phase15DiscountLinksAndUnifiedPromoTests
{
    [Theory]
    [InlineData("/shop", "/shop")]
    [InlineData("/products/classic-tee?color=blue", "/products/classic-tee?color=blue")]
    [InlineData("https://evil.com/phish", "/")]
    [InlineData("//evil.com/phish", "/")]
    [InlineData("/\\evil.com/phish", "/")]
    [InlineData("/discount/LOOP", "/")]
    [InlineData("/shop\r\nSet-Cookie: bad=1", "/")]
    [InlineData("", "/")]
    public async Task DiscountLinkController_ValidatesSafeLocalRedirect_SetsNoStore_AndStoresPendingCode(
        string candidateRedirect,
        string expectedDestination)
    {
        var pendingMock = new Mock<IPendingDiscountCodeService>();
        pendingMock.Setup(p => p.SetPendingCode("SUMMER15")).Returns(true);

        var checkoutMock = new Mock<ICheckoutService>();
        checkoutMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);

        var controller = new DiscountLinkController(
            pendingMock.Object,
            checkoutMock.Object,
            new AtomicRateLimiter(),
            NullLogger<DiscountLinkController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.50");

        var actionResult = await controller.ApplyAndRedirect("SUMMER15", redirect: candidateRedirect);

        var redirect = actionResult.ShouldBeOfType<RedirectResult>();
        redirect.Url.ShouldBe(expectedDestination);
        controller.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        pendingMock.Verify(p => p.SetPendingCode("SUMMER15"), Times.Once);
    }

    [Fact]
    public async Task DiscountLinkMiddleware_CapturesQueryDiscount_StripsParam_PreservesOtherParams_AndSkipsBackoffice()
    {
        var pendingMock = new Mock<IPendingDiscountCodeService>();
        pendingMock.Setup(p => p.SetPendingCode("VIP20")).Returns(true);

        var checkoutMock = new Mock<ICheckoutService>();
        checkoutMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);

        var services = new ServiceCollection();
        services.AddSingleton(pendingMock.Object);
        services.AddSingleton(checkoutMock.Object);
        var provider = services.BuildServiceProvider();

        var nextCalled = false;
        var middleware = new DiscountLinkMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<DiscountLinkMiddleware>.Instance,
            rateLimiter: new AtomicRateLimiter());

        // 1. Storefront GET with ?discount=VIP20&utm_source=email -> redirects without discount param
        var ctx = new DefaultHttpContext
        {
            RequestServices = provider
        };
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Path = "/products/boots";
        ctx.Request.QueryString = new QueryString("?utm_source=email&discount=VIP20&size=10");
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.51");

        await middleware.InvokeAsync(ctx);

        nextCalled.ShouldBeFalse();
        ctx.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        ctx.Response.Headers.Location.ToString().ShouldBe("/products/boots?utm_source=email&size=10");
        ctx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        pendingMock.Verify(p => p.SetPendingCode("VIP20"), Times.Once);

        // 2. Backoffice /umbraco path with ?discount= -> skipped cleanly
        nextCalled = false;
        var backofficeCtx = new DefaultHttpContext { RequestServices = provider };
        backofficeCtx.Request.Method = HttpMethods.Get;
        backofficeCtx.Request.Path = "/umbraco/section/merchello";
        backofficeCtx.Request.QueryString = new QueryString("?discount=SHOULD_SKIP");

        await middleware.InvokeAsync(backofficeCtx);
        nextCalled.ShouldBeTrue();
        pendingMock.Verify(p => p.SetPendingCode("SHOULD_SKIP"), Times.Never);

        // 3. POST request with ?discount= -> skipped cleanly
        nextCalled = false;
        var postCtx = new DefaultHttpContext { RequestServices = provider };
        postCtx.Request.Method = HttpMethods.Post;
        postCtx.Request.Path = "/shop";
        postCtx.Request.QueryString = new QueryString("?discount=POST_SKIP");

        // 4. Repeated ?discount=FIRST&discount=SECOND -> uses first non-empty code ("FIRST")
        nextCalled = false;
        pendingMock.Setup(p => p.SetPendingCode("FIRST")).Returns(true);
        var repeatedCtx = new DefaultHttpContext { RequestServices = provider };
        repeatedCtx.Request.Method = HttpMethods.Get;
        repeatedCtx.Request.Path = "/shop";
        repeatedCtx.Request.QueryString = new QueryString("?discount=&discount=FIRST&discount=SECOND");
        repeatedCtx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.52");

        await middleware.InvokeAsync(repeatedCtx);
        nextCalled.ShouldBeFalse();
        repeatedCtx.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        repeatedCtx.Response.Headers.Location.ToString().ShouldBe("/shop");
        pendingMock.Verify(p => p.SetPendingCode("FIRST"), Times.Once);
    }

    [Fact]
    public async Task PendingDiscountCodeService_PreservesCodeWhenMinSpendNotMet_AppliesWhenReady_AndClearsOnPermanentError()
    {
        var dp = DataProtectionProvider.Create("Merchello.Tests.PendingDiscount");
        var httpContext = new DefaultHttpContext();
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var checkoutMock = new Mock<ICheckoutService>();
        var discountMock = new Mock<ICheckoutDiscountService>();
        var sessionMock = new Mock<ICheckoutSessionService>();

        var service = new PendingDiscountCodeService(
            accessor,
            dp,
            checkoutMock.Object,
            discountMock.Object,
            sessionMock.Object,
            Options.Create(new MerchelloSettings()),
            NullLogger<PendingDiscountCodeService>.Instance);

        // 1. Set pending code and verify it survives empty basket without calling ApplyDiscountCodeAsync
        service.SetPendingCode("  welcome10 ").ShouldBeTrue();
        service.GetPendingCode().ShouldBe("welcome10");

        var emptyBasket = new Basket { Id = Guid.NewGuid(), LineItems = [] };
        (await service.TryApplyPendingCodeToBasketAsync(emptyBasket)).ShouldBeNull();
        service.GetPendingCode().ShouldBe("welcome10");
        discountMock.Verify(
            d => d.ApplyDiscountCodeAsync(It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // 2. Non-empty basket fails with minimum purchase requirement -> pending code MUST stay saved
        var basketWithItem = new Basket
        {
            Id = Guid.NewGuid(),
            LineItems =
            [
                new LineItem { Id = Guid.NewGuid(), Name = "Mug", Quantity = 1, Amount = 10m, LineItemType = LineItemType.Product }
            ]
        };

        var minSpendFailure = new CrudResult<Basket>();
        minSpendFailure.Messages.Add(new ResultMessage
        {
            Message = "Minimum purchase amount of £50.00 required.",
            ResultMessageType = ResultMessageType.Error
        });
        discountMock
            .Setup(d => d.ApplyDiscountCodeAsync(basketWithItem, "welcome10", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(minSpendFailure);

        (await service.TryApplyPendingCodeToBasketAsync(basketWithItem)).ShouldBeNull();
        service.GetPendingCode().ShouldBe("welcome10");

        // 3. Basket now qualifies -> applies discount, saves basket, and clears pending code
        var discountedBasket = new Basket
        {
            Id = basketWithItem.Id,
            LineItems = [.. basketWithItem.LineItems]
        };
        discountMock
            .Setup(d => d.ApplyDiscountCodeAsync(basketWithItem, "welcome10", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Basket> { ResultObject = discountedBasket });

        var applied = await service.TryApplyPendingCodeToBasketAsync(basketWithItem);
        applied.ShouldNotBeNull();
        service.GetPendingCode().ShouldBeNull();
        checkoutMock.Verify(c => c.SaveBasketAsync(It.IsAny<SaveBasketParameters>(), It.IsAny<CancellationToken>()), Times.Once);

        // 4. Permanently expired/invalid code -> cleared immediately so we don't retry every request
        service.SetPendingCode("EXPIRED99").ShouldBeTrue();
        var expiredResult = new CrudResult<Basket>();
        expiredResult.Messages.Add(new ResultMessage
        {
            Message = "Invalid discount code.",
            ResultMessageType = ResultMessageType.Error
        });
        discountMock
            .Setup(d => d.ApplyDiscountCodeAsync(basketWithItem, "EXPIRED99", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expiredResult);

        (await service.TryApplyPendingCodeToBasketAsync(basketWithItem)).ShouldBeNull();
        service.GetPendingCode().ShouldBeNull();
    }

    /// <summary>The code from a link stays with the shopper, also in the store that is no longer the default one.</summary>
    [Theory]
    [InlineData("default", true)]
    [InlineData("uk", false)]
    public void PendingDiscountCodeService_KeepsTheCode_WhenAnotherStoreBecomesTheDefault(string storeKey, bool wasDefault)
    {
        var storeId = Guid.NewGuid();
        var store = new StoreContext();
        store.SetStore(storeId, storeKey, wasDefault, isMultiStoreActive: true);
        var first = new DefaultHttpContext();
        CreateService(first).SetPendingCode("WELCOME10").ShouldBeTrue();
        store.SetStore(storeId, storeKey, !wasDefault, isMultiStoreActive: true);
        var next = new DefaultHttpContext();
        next.Request.Headers.Cookie = first.Response.Headers.SetCookie.ToString().Split(';')[0];

        CreateService(next).GetPendingCode().ShouldBe("WELCOME10");

        PendingDiscountCodeService CreateService(HttpContext context) => new(
            new HttpContextAccessor { HttpContext = context },
            DataProtectionProvider.Create("Merchello.Tests.PendingDiscount.Default"),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<ICheckoutSessionService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<PendingDiscountCodeService>.Instance,
            store);
    }

    [Fact]
    public async Task PendingDiscountCodeService_EnforcesMultiStoreCookieIsolation()
    {
        var dp = DataProtectionProvider.Create("Merchello.Tests.PendingDiscount.MultiStore");
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        var storeContextMock = new Mock<IStoreContext>();
        storeContextMock.SetupGet(s => s.CurrentStoreId).Returns(storeAId);
        storeContextMock.SetupGet(s => s.CurrentStoreKey).Returns("store-a");
        storeContextMock.SetupGet(s => s.IsDefaultStore).Returns(false);

        var httpContextA = new DefaultHttpContext();
        var serviceA = new PendingDiscountCodeService(
            new HttpContextAccessor { HttpContext = httpContextA },
            dp,
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<ICheckoutSessionService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<PendingDiscountCodeService>.Instance,
            storeContextMock.Object);

        serviceA.SetPendingCode("STOREA10").ShouldBeTrue();
        var setCookieHeader = httpContextA.Response.Headers.SetCookie.ToString();
        var storeACookieName = $"{Constants.Cookies.PendingDiscountCode}_store-a";
        setCookieHeader.ShouldContain($"{storeACookieName}=");

        // Extract raw cookie value and replay it under Store B's context -> cryptographically rejected
        var cookiePrefix = $"{storeACookieName}=";
        var startIdx = setCookieHeader.IndexOf(cookiePrefix, StringComparison.Ordinal);
        startIdx.ShouldBeGreaterThanOrEqualTo(0);
        var valStart = startIdx + cookiePrefix.Length;
        var valEnd = setCookieHeader.IndexOf(';', valStart);
        var rawProtected = WebUtility.UrlDecode(setCookieHeader[valStart..valEnd]);

        var storeBContextMock = new Mock<IStoreContext>();
        storeBContextMock.SetupGet(s => s.CurrentStoreId).Returns(storeBId);
        storeBContextMock.SetupGet(s => s.CurrentStoreKey).Returns("store-b");
        storeBContextMock.SetupGet(s => s.IsDefaultStore).Returns(false);

        var httpContextB = new DefaultHttpContext();
        var storeBCookieName = $"{Constants.Cookies.PendingDiscountCode}_store-b";
        httpContextB.Request.Headers.Cookie = $"{storeBCookieName}={rawProtected}";

        var serviceB = new PendingDiscountCodeService(
            new HttpContextAccessor { HttpContext = httpContextB },
            dp,
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<ICheckoutSessionService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<PendingDiscountCodeService>.Instance,
            storeBContextMock.Object);

        serviceB.GetPendingCode().ShouldBeNull();
    }

    [Fact]
    public async Task ApplyPromoCode_AppliesDiscountFirst_FallsBackToGiftCard_AndHonorsHideGiftCardSetting()
    {
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Total = 100m,
            Currency = "GBP",
            LineItems =
            [
                new LineItem { Id = Guid.NewGuid(), Name = "Coat", Quantity = 1, Amount = 100m, LineItemType = LineItemType.Product }
            ]
        };
        var session = new CheckoutSession { BasketId = basket.Id };

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock
            .Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        var discountServiceMock = new Mock<ICheckoutDiscountService>();
        var discountNotFound = new CrudResult<Basket>();
        discountNotFound.Messages.Add(new ResultMessage
        {
            Message = "Invalid discount code.",
            ResultMessageType = ResultMessageType.Error
        });
        discountServiceMock
            .Setup(d => d.ApplyDiscountCodeAsync(basket, "GC-1234", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(discountNotFound);

        var validDiscountResult = new CrudResult<Basket> { ResultObject = basket };
        discountServiceMock
            .Setup(d => d.ApplyDiscountCodeAsync(basket, "SAVE20", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(validDiscountResult);

        var giftCardServiceMock = new Mock<IGiftCardService>();
        var giftCardId = Guid.NewGuid();
        giftCardServiceMock
            .Setup(g => g.CheckBalanceAsync("GC-1234", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckGiftCardBalanceResult
            {
                IsValid = true,
                GiftCardId = giftCardId,
                MaskedCode = "••••-1234",
                CurrencyCode = "GBP",
                CurrentBalance = 40m
            });
        giftCardServiceMock
            .Setup(g => g.CheckBalanceAsync("UNKNOWN-PIN", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckGiftCardBalanceResult { IsValid = false, ErrorMessage = "Invalid gift card code." });

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        var hideWhenUnused = false;
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
            {
                Checkout = new CheckoutSettings { HideGiftCardInputWhenUnused = hideWhenUnused }
            });

        var displayContext = new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", false, "GB", null, false, 0m);
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(displayContext);

        var dtoMapperMock = new Mock<ICheckoutDtoMapper>();
        dtoMapperMock.Setup(m => m.MapBasketToDto(It.IsAny<Basket>(), It.IsAny<StorefrontDisplayContext>()))
            .Returns(new CheckoutBasketDto { DisplayDiscount = 0m });
        dtoMapperMock.Setup(m => m.MapBasketToDtoAsync(It.IsAny<Basket>(), It.IsAny<StorefrontDisplayContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckoutBasketDto { DisplayDiscount = 20m });

        var currencyMock = new Mock<ICurrencyService>();
        currencyMock.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>())).Returns((decimal a, string _) => Math.Round(a, 2));
        currencyMock.Setup(c => c.FormatWithSymbol(It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns((decimal a, string sym, int _) => $"{sym}{a:0.00}");

        var discountCatalogMock = new Mock<IDiscountService>();
        discountCatalogMock.Setup(d => d.HasActiveCodeDiscountsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        giftCardServiceMock.Setup(g => g.HasActiveGiftCardsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var controller = new CheckoutApiController(
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            Mock.Of<ICheckoutValidator>(),
            Mock.Of<ICheckoutMemberService>(),
            discountServiceMock.Object,
            Mock.Of<IAddressLookupService>(),
            new AtomicRateLimiter(),
            storefrontContextMock.Object,
            dtoMapperMock.Object,
            Mock.Of<ICurrencyConversionService>(),
            currencyMock.Object,
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance,
            storeSettingsService: storeSettingsMock.Object,
            giftCardService: giftCardServiceMock.Object,
            discountService: discountCatalogMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.60");

        // 1. Discount code succeeds -> appliedType == "discount"
        var discountRes = (await controller.ApplyPromoCode(new ApplyPromoCodeRequestDto { Code = "SAVE20" }, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ApplyPromoCodeResponseDto>();
        discountRes.Success.ShouldBeTrue();
        discountRes.AppliedType.ShouldBe("discount");

        // 2. Discount not found -> falls back to gift card when HideGiftCardInputWhenUnused == false
        var gcRes = (await controller.ApplyPromoCode(new ApplyPromoCodeRequestDto { Code = "GC-1234" }, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ApplyPromoCodeResponseDto>();
        gcRes.Success.ShouldBeTrue();
        gcRes.AppliedType.ShouldBe("gift_card");
        gcRes.GiftCardResult.ShouldNotBeNull();
        gcRes.GiftCardResult!.GiftCardTotal.ShouldBe(40m);
        gcRes.GiftCardResult.RemainingBalanceDue.ShouldBe(60m);

        // 3. Unknown code with both enabled and no PIN -> generic anti-enumeration error mentioning PIN
        discountServiceMock
            .Setup(d => d.ApplyDiscountCodeAsync(basket, "UNKNOWN-PIN", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(discountNotFound);
        var pinParityRes = (await controller.ApplyPromoCode(new ApplyPromoCodeRequestDto { Code = "UNKNOWN-PIN" }, CancellationToken.None))
            .ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<ApplyPromoCodeResponseDto>();
        pinParityRes.Success.ShouldBeFalse();
        pinParityRes.Message.ShouldNotBeNull();
        pinParityRes.Message!.ShouldContain("PIN");

        // 4. When HideGiftCardInputWhenUnused == true and no active gift cards exist -> does NOT fall back to gift card
        hideWhenUnused = true;
        var hiddenGcRes = (await controller.ApplyPromoCode(new ApplyPromoCodeRequestDto { Code = "GC-1234" }, CancellationToken.None))
            .ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<ApplyPromoCodeResponseDto>();
        hiddenGcRes.Success.ShouldBeFalse();
        hiddenGcRes.Message.ShouldBe("Invalid discount code.");

        // 5. Basket containing a GiftCard line item + invalid discount code (no PIN) -> preserves invalid discount error
        hideWhenUnused = false;
        basket.LineItems.Add(new LineItem
        {
            Id = Guid.NewGuid(),
            Name = "Digital Gift Card",
            Quantity = 1,
            Amount = 50m,
            LineItemType = LineItemType.GiftCard
        });
        discountServiceMock
            .Setup(d => d.ApplyDiscountCodeAsync(basket, "BAD-PROMO", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(discountNotFound);
        giftCardServiceMock
            .Setup(g => g.CheckBalanceAsync("BAD-PROMO", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckGiftCardBalanceResult { IsValid = false, ErrorMessage = "Invalid gift card code." });

        var badPromoWithGiftCardInCart = (await controller.ApplyPromoCode(new ApplyPromoCodeRequestDto { Code = "BAD-PROMO" }, CancellationToken.None))
            .ShouldBeOfType<BadRequestObjectResult>().Value.ShouldBeOfType<ApplyPromoCodeResponseDto>();
        badPromoWithGiftCardInCart.Success.ShouldBeFalse();
        badPromoWithGiftCardInCart.Message.ShouldNotBeNull();
        badPromoWithGiftCardInCart.Message!.ShouldNotContain("purchase other gift cards", Case.Insensitive);
    }
}
