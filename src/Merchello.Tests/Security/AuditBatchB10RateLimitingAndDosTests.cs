using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.ProductFeeds;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Security;

public class AuditBatchB10RateLimitingAndDosTests
{
    // =========================================================================
    // S01-01: AtomicRateLimiter capacity isolation & lockout preservation
    // =========================================================================

    [Fact]
    public void S01_01_AtomicRateLimiter_CapacityEviction_PreservesActiveShortWindowLockoutsAndIsolatesNamespaces()
    {
        using var limiter = new AtomicRateLimiter(maxBuckets: 200, maxBucketsPerNamespace: 50);

        // Create an active 1-minute lockout in the giftcard namespace (earliest expiry)
        const string victimKey = "giftcard:1.2.3.4";
        limiter.TryAcquire(victimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeTrue();
        limiter.TryAcquire(victimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeTrue();
        limiter.TryAcquire(victimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();

        // Also create an active 1-minute lockout inside the flooded namespace itself
        const string sameNsVictimKey = "checkout-sign-in:1.2.3.4:victim@example.com";
        limiter.TryAcquire(sameNsVictimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeTrue();
        limiter.TryAcquire(sameNsVictimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeTrue();
        limiter.TryAcquire(sameNsVictimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();

        // Flood 5-minute keys in checkout-sign-in far beyond both namespace and global caps
        for (var i = 0; i < 400; i++)
        {
            limiter.TryAcquire($"checkout-sign-in:9.9.9.9:flood{i}@example.com", 10, TimeSpan.FromMinutes(5));
        }

        // Neither the cross-namespace 1-minute lockout nor the same-namespace lockout was evicted
        limiter.TryAcquire(victimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();
        limiter.TryAcquire(sameNsVictimKey, 2, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();

        // Unrelated security namespace remains usable and unstarved
        limiter.TryAcquire("reset-password:5.6.7.8", 5, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public void S01_01_AtomicRateLimiter_SaturatedWithActiveLockouts_FailsClosedInsteadOfEvictingLockouts()
    {
        using var limiter = new AtomicRateLimiter(maxBuckets: 20, maxBucketsPerNamespace: 5);

        // Fill the entire namespace with active exceeded lockouts
        for (var i = 0; i < 5; i++)
        {
            var key = $"gc-pin:ip-{i}";
            limiter.TryAcquire(key, 1, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeTrue();
            limiter.TryAcquire(key, 1, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();
        }

        // A brand-new key in the saturated lockout namespace MUST fail closed
        limiter.TryAcquire("gc-pin:ip-new", 5, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();

        // All original lockouts remain active and blocked
        for (var i = 0; i < 5; i++)
        {
            limiter.TryAcquire($"gc-pin:ip-{i}", 1, TimeSpan.FromMinutes(1)).IsAllowed.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task S01_01_CheckoutApiController_SignIn_ShortCircuitsBeforePerAccountBucketWhenIpBlocked()
    {
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(r => r.TryAcquire("checkout-sign-in-ip:198.51.100.7", 30, TimeSpan.FromMinutes(5)))
            .Returns(RateLimitResult.RateLimited(31, 30, TimeSpan.FromMinutes(4)));

        var controller = CreateCheckoutApiController(rateLimiterMock.Object, IPAddress.Parse("198.51.100.7"));

        var actionResult = await controller.SignIn(
            new SignInRequestDto { Email = "flood1@example.com", Password = "Password123!" },
            CancellationToken.None);

        var objectResult = actionResult.ShouldBeOfType<ObjectResult>();
        objectResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);

        // Per-account key MUST NOT be allocated once IP limit rejects
        rateLimiterMock.Verify(
            r => r.TryAcquire(It.Is<string>(k => k.StartsWith("checkout-sign-in:", StringComparison.Ordinal)), It.IsAny<int>(), It.IsAny<TimeSpan>()),
            Times.Never);
    }

    // =========================================================================
    // S09-04: Google Auto Discount JWKS refresh cooldown & ?pv2= rate limiting
    // =========================================================================

    [Fact]
    public async Task S09_04_GoogleAutoDiscountService_UnknownKidFlood_ThrottlesRefreshAndPreservesValidCache()
    {
        GoogleAutoDiscountService.ResetRefreshCooldownForTesting();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ecParams = ecdsa.ExportParameters(includePrivateParameters: false);
        var jwksJson = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "EC",
                    crv = "P-256",
                    kid = "good-kid-1",
                    x = Base64UrlEncode(ecParams.Q.X!),
                    y = Base64UrlEncode(ecParams.Q.Y!)
                }
            }
        });

        var fetchCount = 0;
        var failSecondFetch = true;
        var handler = new CountingHttpMessageHandler(_ =>
        {
            var call = Interlocked.Increment(ref fetchCount);
            if (call >= 2 && failSecondFetch)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jwksJson, Encoding.UTF8, "application/json")
            };
        });

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(f => f.CreateClient("GoogleAutoDiscount"))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var cache = new InMemoryTestCacheService();
        var uniqueUrl = $"https://gstatic.test/{Guid.NewGuid():N}/keys.json";
        var service = new GoogleAutoDiscountService(
            httpClientFactory.Object,
            cache,
            Options.Create(new ProductFeedSettings { GoogleAutoDiscountPublicKeyUrl = uniqueUrl }),
            NullLogger<GoogleAutoDiscountService>.Instance);

        const string merchantId = "merchant-12345";
        var expUnix = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();

        // Send 10 distinct unknown-kid forged tokens with valid merchant ID & future exp
        for (var i = 0; i < 10; i++)
        {
            var forgedToken = CreateUnsignedEs256Token($"unknown-kid-{i}", merchantId, expUnix);
            var forgedResult = await service.ValidateAndParseAsync(forgedToken, merchantId, CancellationToken.None);
            forgedResult.ShouldBeNull();
        }

        // Initial load + at most 1 throttled refresh attempt within cooldown (NOT 11!)
        fetchCount.ShouldBe(2);

        // Even though the forced refresh returned HTTP 500, the original valid cached keyset was preserved
        // and a legitimately signed token still validates with ZERO additional HTTP fetches!
        var validToken = CreateSignedEs256Token(ecdsa, "good-kid-1", merchantId, expUnix, discountedPrice: 42.50m);
        var validResult = await service.ValidateAndParseAsync(validToken, merchantId, CancellationToken.None);
        validResult.ShouldNotBeNull();
        validResult!.DiscountedPrice.ShouldBe(42.50m);
        fetchCount.ShouldBe(2);
    }

    [Fact]
    public async Task S09_04_GoogleAutoDiscountMiddleware_Pv2Flood_RateLimitsByIpAndContinuesPipeline()
    {
        using var limiter = new AtomicRateLimiter();
        var productFeedService = new Mock<IProductFeedService>();
        productFeedService
            .Setup(x => x.GetAutoDiscountMerchantIdsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(["merchant-1"]);

        var autoDiscountService = new Mock<IGoogleAutoDiscountService>();
        autoDiscountService
            .Setup(x => x.ValidateAndParseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GoogleAutoDiscountResult?)null);

        var nextCalls = 0;
        var middleware = new GoogleAutoDiscountMiddleware(
            _ =>
            {
                nextCalls++;
                return Task.CompletedTask;
            },
            new EphemeralDataProtectionProvider(),
            NullLogger<GoogleAutoDiscountMiddleware>.Instance,
            rateLimiter: limiter);

        var ip = IPAddress.Parse("198.51.100.42");
        for (var i = 0; i < 35; i++)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Path = "/products/widget";
            ctx.Request.QueryString = new QueryString($"?pv2=fake.token.{i}");
            ctx.Connection.RemoteIpAddress = ip;

            await middleware.InvokeAsync(ctx, productFeedService.Object, autoDiscountService.Object);
        }

        nextCalls.ShouldBe(35);
        autoDiscountService.Verify(
            x => x.ValidateAndParseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(30));
    }

    // =========================================================================
    // S04-07: Discount code & anonymous basket creation IP rate limiting
    // =========================================================================

    [Fact]
    public async Task S04_07_CheckoutApiController_ApplyDiscount_AcrossFreshBasketsFromSameIp_Returns429()
    {
        using var limiter = new AtomicRateLimiter();
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Basket { Id = Guid.NewGuid(), Currency = "USD", CurrencySymbol = "$" });

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));

        var dtoMapperMock = new Mock<ICheckoutDtoMapper>();
        dtoMapperMock
            .Setup(m => m.MapBasketToDto(It.IsAny<Basket>(), It.IsAny<StorefrontDisplayContext>()))
            .Returns(new CheckoutBasketDto());

        var discountServiceMock = new Mock<ICheckoutDiscountService>();
        discountServiceMock
            .Setup(d => d.ApplyDiscountCodeAsync(It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Basket> { Messages = [new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Invalid code." }] });

        var controller = CreateCheckoutApiController(
            limiter,
            IPAddress.Parse("203.0.113.55"),
            checkoutServiceMock.Object,
            discountServiceMock.Object,
            storefrontContextMock.Object,
            dtoMapperMock.Object);

        for (var i = 0; i < 15; i++)
        {
            var res = await controller.ApplyDiscount(new ApplyDiscountRequestDto { Code = $"GUESS{i}" }, CancellationToken.None);
            res.ShouldBeOfType<BadRequestObjectResult>();
        }

        // 16th attempt from the same IP (even with a brand-new basket) MUST return 429
        var throttled = await controller.ApplyDiscount(new ApplyDiscountRequestDto { Code = "GUESS16" }, CancellationToken.None);
        var throttledResult = throttled.ShouldBeOfType<ObjectResult>();
        throttledResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task S04_07_StorefrontApiController_AddToBasket_WithoutBasketCookie_RateLimitsFreshBasketCreationByIp()
    {
        using var limiter = new AtomicRateLimiter();
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);
        checkoutServiceMock
            .Setup(c => c.AddProductWithAddonsAsync(It.IsAny<AddProductWithAddonsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AddProductWithAddonsResult.Failed("Not found"));

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));

        var mapperMock = new Mock<IStorefrontDtoMapper>();
        mapperMock
            .Setup(m => m.MapBasketOperationResult(
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<Basket?>(),
                It.IsAny<string>(),
                It.IsAny<StorefrontDisplayContext>()))
            .Returns((bool ok, string? msg, Basket? _, string _, StorefrontDisplayContext _) =>
                new BasketOperationResultDto { Success = ok, Message = msg });

        var controller = new StorefrontApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutDiscountService>(),
            storefrontContextMock.Object,
            Mock.Of<IProductService>(),
            Mock.Of<ILocationsService>(),
            Mock.Of<ICurrencyService>(),
            mapperMock.Object,
            Options.Create(new MerchelloSettings()),
            rateLimiter: limiter);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.77");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        for (var i = 0; i < 60; i++)
        {
            var res = await controller.AddToBasket(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 1 }, CancellationToken.None);
            res.ShouldBeOfType<BadRequestObjectResult>();
        }

        // 61st cookie-less basket creation from the same IP MUST return 429
        var throttled = await controller.AddToBasket(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 1 }, CancellationToken.None);
        var throttledResult = throttled.ShouldBeOfType<ObjectResult>();
        throttledResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    // =========================================================================
    // S11-09: MCP IP rate-limiting attribute & structured JSON-RPC 5 MB cap check
    // =========================================================================

    [Fact]
    public void S11_09_McpEndpointController_HasEnableRateLimitingMcpAttribute()
    {
        var attr = typeof(McpEndpointController).GetCustomAttribute<EnableRateLimitingAttribute>();
        attr.ShouldNotBeNull();
        attr!.PolicyName.ShouldBe("mcp");
    }

    [Fact]
    public async Task S11_09_McpEndpointController_PostRpc_RejectsOversizedNonImportPayloadEvenWithSubstring()
    {
        var authContext = new AuthenticatedMcpContext
        {
            CredentialKind = "api_key",
            CredentialId = Guid.NewGuid().ToString("N"),
            CredentialPrefix = "mch_live_test",
            UserKey = Guid.NewGuid(),
            UserName = "mcp-admin",
            GrantedScopes = new HashSet<string>(StringComparer.Ordinal) { McpScopes.CatalogRead },
            EffectiveScopes = new HashSet<string>(StringComparer.Ordinal) { McpScopes.CatalogRead },
            EffectivePermissions = new HashSet<string>(StringComparer.Ordinal),
            AllowWriteProposals = true
        };

        var authenticator = new Mock<IMcpRequestAuthenticator>();
        authenticator
            .Setup(a => a.AuthenticateAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(McpAuthenticationOutcome.Succeeded(authContext));

        var dispatcher = new Mock<IMcpJsonRpcDispatcher>();
        dispatcher
            .Setup(d => d.DispatchAsync(
                It.IsAny<string>(),
                It.IsAny<AuthenticatedMcpContext>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpDispatchResult
            {
                HttpStatusCode = StatusCodes.Status200OK,
                JsonBody = """{"jsonrpc":"2.0","id":1,"result":{}}""",
                NegotiatedProtocolVersion = "2025-11-25"
            });

        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings());

        var optionsMonitor = new Mock<IOptionsMonitor<McpOptions>>();
        optionsMonitor
            .SetupGet(o => o.CurrentValue)
            .Returns(new McpOptions { MaxPayloadBytes = 2048, MaxImportCsvBytes = 100_000 });

        var controller = new McpEndpointController(
            Mock.Of<IMcpOAuthService>(),
            authenticator.Object,
            dispatcher.Object,
            storeSettings.Object,
            optionsMonitor.Object);

        // 1. Oversized call to list_products embedding literal "\"stage_product_import\"" in arguments MUST be rejected with 413
        var padding = new string('A', 4096);
        var spoofedJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new
            {
                name = "list_products",
                arguments = new
                {
                    search = "\"stage_product_import\"",
                    padding
                }
            }
        });

        controller.ControllerContext = CreateJsonHttpContext(spoofedJson);
        var spoofedResult = await controller.PostRpc(CancellationToken.None);
        var spoofedObj = spoofedResult.ShouldBeOfType<ObjectResult>();
        spoofedObj.StatusCode.ShouldBe(StatusCodes.Status413PayloadTooLarge);
        dispatcher.Verify(
            d => d.DispatchAsync(It.IsAny<string>(), It.IsAny<AuthenticatedMcpContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // 2. Legitimate stage_product_import call above MaxPayloadBytes (under MaxImportCsvBytes) IS accepted
        var legitImportJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new
            {
                name = "stage_product_import",
                arguments = new
                {
                    csv = padding
                }
            }
        });

        controller.ControllerContext = CreateJsonHttpContext(legitImportJson);
        var legitResult = await controller.PostRpc(CancellationToken.None);
        var legitContent = legitResult.ShouldBeOfType<ContentResult>();
        legitContent.StatusCode.ShouldBe(StatusCodes.Status200OK);
        dispatcher.Verify(
            d => d.DispatchAsync(It.IsAny<string>(), It.IsAny<AuthenticatedMcpContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // =========================================================================
    // XB-13: PostPurchase & Account rate limits + async Razor email settings
    // =========================================================================

    [Fact]
    public async Task XB13_PostPurchaseUpsellController_Preview_ExceedingRateLimit_Returns429()
    {
        using var limiter = new AtomicRateLimiter();
        var controller = new PostPurchaseUpsellController(
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            new EphemeralDataProtectionProvider(),
            Mock.Of<IInvoiceService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IMemberManager>(),
            NullLogger<PostPurchaseUpsellController>.Instance,
            rateLimiter: limiter);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.88");
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var invoiceId = Guid.NewGuid();
        var dto = new PreviewPostPurchaseDto { ProductId = Guid.NewGuid(), Quantity = 1 };

        // First 20 attempts hit auth check (403) since no cookie is present
        for (var i = 0; i < 20; i++)
        {
            var result = await controller.Preview(invoiceId, dto, CancellationToken.None);
            var obj = result.Result.ShouldBeOfType<ObjectResult>();
            obj.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        }

        // 21st attempt for the same IP + invoice MUST return 429 Too Many Requests
        var throttled = await controller.Preview(invoiceId, dto, CancellationToken.None);
        var throttledObj = throttled.Result.ShouldBeOfType<ObjectResult>();
        throttledObj.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task XB13_CustomerAccountApiController_Reorder_ExceedingRateLimit_Returns429()
    {
        using var limiter = new AtomicRateLimiter();
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1) { Key = memberKey, Email = "buyer@example.com", UserName = "buyer@example.com" });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock
            .Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, MemberKey = memberKey, Email = "buyer@example.com", IsAnonymized = false });

        var accountServiceMock = new Mock<ICustomerAccountService>();
        accountServiceMock
            .Setup(a => a.ReorderAsync(customerId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerReorderResultDto { Success = true, AddedItemCount = 1, BasketId = Guid.NewGuid() });

        var controller = new CustomerAccountApiController(
            memberManagerMock.Object,
            customerServiceMock.Object,
            accountServiceMock.Object,
            Mock.Of<ICustomerAddressService>(),
            rateLimiter: limiter);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.99");
        httpContext.Request.Headers["X-Requested-With"] = "fetch";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var orderId = Guid.NewGuid();
        for (var i = 0; i < 15; i++)
        {
            var res = await controller.Reorder(orderId, CancellationToken.None);
            res.ShouldBeOfType<OkObjectResult>();
        }

        // 16th reorder within 1 minute MUST return 429 Too Many Requests
        var throttled = await controller.Reorder(orderId, CancellationToken.None);
        var throttledObj = throttled.ShouldBeOfType<ObjectResult>();
        throttledObj.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public void XB13_EmailRazorViews_UseAsyncGetRuntimeSettingsAsync()
    {
        var repoRoot = FindRepoRoot();
        var emailViewsDir = Path.Combine(repoRoot, "src", "Merchello", "App_Plugins", "Merchello", "Views", "Emails");

        var digitalView = File.ReadAllText(Path.Combine(emailViewsDir, "DigitalProductDelivered.cshtml"));
        digitalView.ShouldContain("await StoreSettingsService.GetRuntimeSettingsAsync()");
        digitalView.ShouldNotContain("StoreSettingsService.GetRuntimeSettings()");

        var layoutView = File.ReadAllText(Path.Combine(emailViewsDir, "_EmailLayout.cshtml"));
        layoutView.ShouldContain("await StoreSettingsService.GetRuntimeSettingsAsync()");
        layoutView.ShouldNotContain("StoreSettingsService.GetRuntimeSettings()");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static CheckoutApiController CreateCheckoutApiController(
        IRateLimiter rateLimiter,
        IPAddress remoteIp,
        ICheckoutService? checkoutService = null,
        ICheckoutDiscountService? discountService = null,
        IStorefrontContextService? storefrontContext = null,
        ICheckoutDtoMapper? dtoMapper = null)
    {
        var controller = new CheckoutApiController(
            checkoutService ?? Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutValidator>(),
            Mock.Of<ICheckoutMemberService>(),
            discountService ?? Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            rateLimiter,
            storefrontContext ?? Mock.Of<IStorefrontContextService>(),
            dtoMapper ?? Mock.Of<ICheckoutDtoMapper>(),
            Mock.Of<ICurrencyConversionService>(),
            Mock.Of<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = remoteIp;
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private static ControllerContext CreateJsonHttpContext(string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.Body = new MemoryStream(bytes);
        return new ControllerContext { HttpContext = httpContext };
    }

    private static string CreateUnsignedEs256Token(string kid, string merchantId, long expUnix)
    {
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", typ = "JWT", kid }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { m = merchantId, exp = expUnix, p = 10.0m, dp = 10, dc = "CODE", c = "USD", o = "offer-1" }));
        var fakeSig = Base64UrlEncode(new byte[64]);
        return $"{header}.{payload}.{fakeSig}";
    }

    private static string CreateSignedEs256Token(ECDsa ecdsa, string kid, string merchantId, long expUnix, decimal discountedPrice)
    {
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", typ = "JWT", kid }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new { m = merchantId, exp = expUnix, p = discountedPrice, dp = 15, dc = "GCODE", c = "USD", o = "offer-1" }));
        var signingInput = Encoding.UTF8.GetBytes($"{header}.{payload}");
        var sig = ecdsa.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{payload}.{Base64UrlEncode(sig)}";
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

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

        throw new DirectoryNotFoundException("Could not locate repository root containing src/Merchello.sln.");
    }

    private sealed class CountingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class InMemoryTestCacheService : ICacheService
    {
        private readonly Dictionary<string, object?> _store = new(StringComparer.Ordinal);

        public async Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? ttl = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                return (T)existing!;
            }

            var created = await factory(cancellationToken);
            _store[key] = created;
            return created;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }

        public Task RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            _store.Clear();
            return Task.CompletedTask;
        }
    }
}
