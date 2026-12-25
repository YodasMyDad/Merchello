using System.Net;
using Merchello.Controllers;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Dtos;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.GiftCards;

[Collection("Integration Tests")]
public class GiftCardAuditHardeningTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public GiftCardAuditHardeningTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task RedeemAsync_DisposesEfCoreScopeBeforePublishingRedeemedNotification_AndDoesNotRepublishOnIdempotentReplay()
    {
        var baseService = _fixture.GetService<IGiftCardService>();
        var created = await baseService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 100m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        });
        created.Success.ShouldBeTrue();
        var card = created.ResultObject!;

        var openScopeCount = 0;
        var lastScopeCompleted = false;
        var lastScopeDisposed = false;

        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref openScopeCount);
                lastScopeCompleted = false;
                lastScopeDisposed = false;
                var disposed = false;
                var dbContext = _fixture.CreateDbContext();
                var scopeMock = new Mock<IEFCoreScope<MerchelloDbContext>>();

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<GiftCard?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<GiftCard?>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<GiftCardRedemptionResult>>>()))
                    .Returns((Func<MerchelloDbContext, Task<GiftCardRedemptionResult>> func) => func(dbContext));

                scopeMock
                    .Setup(s => s.Complete())
                    .Callback(() => lastScopeCompleted = true)
                    .Returns(true);

                scopeMock
                    .Setup(s => s.Dispose())
                    .Callback(() =>
                    {
                        if (!disposed)
                        {
                            disposed = true;
                            lastScopeDisposed = true;
                            Interlocked.Decrement(ref openScopeCount);
                            dbContext.Dispose();
                        }
                    });

                return scopeMock.Object;
            });

        var publishedCount = 0;
        var openScopesDuringPublish = -1;
        var scopeCompletedDuringPublish = false;
        var scopeDisposedDuringPublish = false;
        var lockCountDuringPublish = -1;
        decimal? dbBalanceDuringPublish = null;

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<GiftCardRedeemingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<GiftCardRedeemedNotification>(), It.IsAny<CancellationToken>()))
            .Returns<GiftCardRedeemedNotification, CancellationToken>(async (notification, ct) =>
            {
                publishedCount++;
                openScopesDuringPublish = Volatile.Read(ref openScopeCount);
                scopeCompletedDuringPublish = lastScopeCompleted;
                scopeDisposedDuringPublish = lastScopeDisposed;
                lockCountDuringPublish = GiftCardService.ActiveCardLockCount;

                await using var verifyDb = _fixture.CreateDbContext();
                var persisted = await verifyDb.GiftCards
                    .AsNoTracking()
                    .FirstAsync(g => g.Id == notification.GiftCard.Id, ct);
                dbBalanceDuringPublish = persisted.CurrentBalance;
            });

        var spyService = new GiftCardService(
            scopeProviderMock.Object,
            _fixture.GetService<GiftCardFactory>(),
            _fixture.GetService<ICurrencyService>(),
            publisherMock.Object,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            NullLogger<GiftCardService>.Instance);

        var txRef = $"async04-{Guid.NewGuid():N}";
        var redeem = await spyService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Amount = 40m,
            CurrencyCode = "USD",
            TransactionReference = txRef
        });

        redeem.Success.ShouldBeTrue();
        redeem.AmountRedeemed.ShouldBe(40m);
        redeem.RemainingBalance.ShouldBe(60m);

        publishedCount.ShouldBe(1);
        openScopesDuringPublish.ShouldBe(0);
        scopeCompletedDuringPublish.ShouldBeTrue();
        scopeDisposedDuringPublish.ShouldBeTrue();
        lockCountDuringPublish.ShouldBe(0);
        dbBalanceDuringPublish.ShouldBe(60m);

        // Idempotent replay must NOT re-publish GiftCardRedeemedNotification
        var replay = await spyService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Amount = 40m,
            CurrencyCode = "USD",
            TransactionReference = txRef
        });

        replay.Success.ShouldBeTrue();
        replay.RemainingBalance.ShouldBe(60m);
        publishedCount.ShouldBe(1);
        GiftCardService.ActiveCardLockCount.ShouldBe(0);
    }

    [Fact]
    public async Task GiftCardOperations_ShrinkCardLockMapToZero_WhileSerializingConcurrentRedemptions()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var create = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 100m,
            CurrencyCode = "USD",
            ActivateImmediately = false,
            IsReloadable = true,
            GeneratePin = true
        });
        create.Success.ShouldBeTrue();
        var card = create.ResultObject!;
        var issuedPin = card.ExtendedData["_TransientPin"].ToString()!;

        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.ActivateGiftCardAsync(card.Id, "Admin")).Success.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.CheckBalanceAsync(card.Code, issuedPin)).IsValid.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.ReloadAsync(new ReloadGiftCardParameters
        {
            GiftCardId = card.Id,
            Amount = 20m
        })).Success.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.AdjustBalanceAsync(new AdjustGiftCardBalanceParameters
        {
            GiftCardId = card.Id,
            DeltaAmount = -20m,
            Reason = "Test adjustment"
        })).Success.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        // Fire 8 parallel $30 redemptions against $100 card -> must serialize and cap at exactly $100
        var concurrentTasks = Enumerable.Range(0, 8)
            .Select(i => Task.Run(() => giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = card.Code,
                Pin = issuedPin,
                Amount = 30m,
                CurrencyCode = "USD",
                TransactionReference = $"mem07-{i}-{Guid.NewGuid():N}"
            })))
            .ToArray();

        var results = await Task.WhenAll(concurrentTasks);
        results.Where(r => r.Success).Sum(r => r.AmountRedeemed).ShouldBe(100m);
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.RefundToGiftCardAsync(new RefundToGiftCardParameters
        {
            GiftCardId = card.Id,
            Amount = 10m,
            TransactionReference = $"mem07-refund-{Guid.NewGuid():N}"
        })).Success.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.SuspendGiftCardAsync(card.Id, "Audit check")).Success.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);

        (await giftCardService.CancelGiftCardAsync(card.Id, "Cleanup")).Success.ShouldBeTrue();
        GiftCardService.ActiveCardLockCount.ShouldBe(0);
    }

    [Fact]
    public async Task PinThrottling_BlocksSixthAttemptEvenWithValidPin_AcrossCheckBalanceAndRedeem()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 75m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            Pin = "4821"
        });
        created.Success.ShouldBeTrue();
        var card = created.ResultObject!;

        try
        {
            // 3 wrong PIN attempts on CheckBalanceAsync
            for (var i = 0; i < 3; i++)
            {
                var check = await giftCardService.CheckBalanceAsync(card.Code, $"000{i}");
                check.IsValid.ShouldBeFalse();
            }

            // 2 more wrong PIN attempts on RedeemAsync -> total 5 failed attempts on this card
            for (var i = 3; i < 5; i++)
            {
                var redeem = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
                {
                    Code = card.Code,
                    Pin = $"000{i}",
                    Amount = 10m,
                    CurrencyCode = "USD",
                    TransactionReference = $"wrong-pin-{i}-{Guid.NewGuid():N}"
                });
                redeem.Success.ShouldBeFalse();
            }

            // 6th attempt with the CORRECT PIN must be throttled on BOTH CheckBalanceAsync and RedeemAsync
            var lockedCheck = await giftCardService.CheckBalanceAsync(card.Code, "4821");
            lockedCheck.IsValid.ShouldBeFalse();
            lockedCheck.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
            lockedCheck.ErrorMessage!.ShouldContain("Too many failed PIN attempts");

            var lockedRedeem = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = card.Code,
                Pin = "4821",
                Amount = 10m,
                CurrencyCode = "USD",
                TransactionReference = $"locked-correct-{Guid.NewGuid():N}"
            });
            lockedRedeem.Success.ShouldBeFalse();
            lockedRedeem.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
            lockedRedeem.ErrorMessage!.ShouldContain("Too many failed PIN attempts");

            // Balance must remain untouched
            var persisted = await giftCardService.GetGiftCardAsync(card.Id);
            persisted!.CurrentBalance.ShouldBe(75m);
            GiftCardService.ActiveCardLockCount.ShouldBe(0);
        }
        finally
        {
            GiftCardService.ResetPinFailureTracking(card.Id);
        }
    }

    [Fact]
    public async Task PinThrottling_ValidPinBeforeLockout_ResetsFailureCounter()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var created = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            Pin = "7392"
        });
        created.Success.ShouldBeTrue();
        var card = created.ResultObject!;

        try
        {
            // 4 failed PIN attempts (one below lockout threshold)
            for (var i = 0; i < 4; i++)
            {
                var failed = await giftCardService.CheckBalanceAsync(card.Code, $"111{i}");
                failed.IsValid.ShouldBeFalse();
            }

            // Valid PIN on 5th attempt succeeds and resets the per-card counter
            var validCheck = await giftCardService.CheckBalanceAsync(card.Code, "7392");
            validCheck.IsValid.ShouldBeTrue();
            validCheck.CurrentBalance.ShouldBe(50m);

            // 4 more failed attempts still do not trip lockout because the counter was reset
            for (var i = 0; i < 4; i++)
            {
                var failedAgain = await giftCardService.CheckBalanceAsync(card.Code, $"222{i}");
                failedAgain.IsValid.ShouldBeFalse();
            }

            var redeem = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = card.Code,
                Pin = "7392",
                Amount = 20m,
                CurrencyCode = "USD",
                TransactionReference = $"reset-ok-{Guid.NewGuid():N}"
            });
            redeem.Success.ShouldBeTrue();
            redeem.RemainingBalance.ShouldBe(30m);
        }
        finally
        {
            GiftCardService.ResetPinFailureTracking(card.Id);
        }
    }

    [Fact]
    public void GiftCardPinFailureTracker_ExpiresLockoutAfterWindow_AndBoundsTrackedEntries()
    {
        var tracker = new GiftCardPinFailureTracker(
            maxFailedAttempts: 5,
            lockoutWindow: TimeSpan.FromMinutes(15),
            maxTrackedCards: 20);

        var cardId = Guid.NewGuid();
        var t0 = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < 5; i++)
        {
            tracker.RecordFailure(cardId, t0.AddSeconds(i)).ShouldBe(i + 1);
        }

        tracker.IsLockedOut(cardId, t0.AddMinutes(14)).ShouldBeTrue();
        tracker.IsLockedOut(cardId, t0.AddMinutes(16)).ShouldBeFalse();

        // Fill beyond maxTrackedCards to verify bounded capacity eviction
        var t1 = t0.AddMinutes(20);
        for (var i = 0; i < 50; i++)
        {
            tracker.RecordFailure(Guid.NewGuid(), t1.AddSeconds(i));
        }

        tracker.TrackedCardCount.ShouldBeLessThanOrEqualTo(20);
    }

    [Fact]
    public async Task CheckoutGiftCardsApiController_SharesSinglePerIpRateLimitBucketAcrossCheckBalanceAndApply()
    {
        var giftCardServiceMock = new Mock<IGiftCardService>();
        giftCardServiceMock
            .Setup(s => s.CheckBalanceAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CheckGiftCardBalanceResult.Invalid("Invalid gift card."));

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(s => s.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);

        using var rateLimiter = new AtomicRateLimiter();

        var controller = new CheckoutGiftCardsApiController(
            giftCardServiceMock.Object,
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<ICurrencyService>(),
            rateLimiter);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.42");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        // Consume 5 permits via check-balance
        for (var i = 0; i < 5; i++)
        {
            var res = await controller.CheckBalance(new CheckGiftCardBalanceDto { Code = "GC-TEST-1234", Pin = "0000" });
            res.ShouldBeOfType<OkObjectResult>();
        }

        // Consume remaining 5 permits via apply (same per-IP bucket -> 10 total)
        for (var i = 0; i < 5; i++)
        {
            var res = await controller.ApplyGiftCard(new ApplyGiftCardDto { Code = "GC-TEST-1234", Pin = "0000" });
            res.ShouldBeOfType<BadRequestObjectResult>();
        }

        // 11th request to check-balance MUST be 429 Too Many Requests
        var checkBlocked = await controller.CheckBalance(new CheckGiftCardBalanceDto { Code = "GC-TEST-1234", Pin = "0000" });
        var checkStatus = checkBlocked.ShouldBeOfType<ObjectResult>();
        checkStatus.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);

        // 12th request to apply MUST also be 429 Too Many Requests
        var applyBlocked = await controller.ApplyGiftCard(new ApplyGiftCardDto { Code = "GC-TEST-1234", Pin = "0000" });
        var applyStatus = applyBlocked.ShouldBeOfType<ObjectResult>();
        applyStatus.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);

        // A different client IP gets its own independent bucket
        var otherIpContext = new DefaultHttpContext();
        otherIpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.99");
        controller.ControllerContext = new ControllerContext { HttpContext = otherIpContext };

        var otherIpResult = await controller.CheckBalance(new CheckGiftCardBalanceDto { Code = "GC-TEST-1234", Pin = "0000" });
        otherIpResult.ShouldBeOfType<OkObjectResult>();
    }
}
