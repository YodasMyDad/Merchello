using System.Net;
using System.Reflection;
using System.Text;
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
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Routing;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB11CheckoutRacesAndCsrfTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB11CheckoutRacesAndCsrfTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // =========================================================================
    // S02-06 & XB-06: StorefrontCsrfValidator coverage on simple-POST endpoints
    // =========================================================================

    [Fact]
    public async Task S02_06_And_XB06_SimplePostStorefrontEndpoints_WithoutCsrfHeader_Return403WithoutInvokingServices()
    {
        var orchestrationMock = new Mock<ICheckoutPaymentsOrchestrationService>();
        var paymentsController = new CheckoutPaymentsApiController(orchestrationMock.Object)
        {
            ControllerContext = CreateCrossSiteControllerContext()
        };

        var freeOrderRes = await paymentsController.CompleteFreeOrder(null, CancellationToken.None);
        freeOrderRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        orchestrationMock.Verify(
            x => x.CompleteZeroTotalCheckoutAsync(It.IsAny<CompleteZeroTotalCheckoutDto?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var savedPayRes = await paymentsController.ProcessSavedPayment(
            new ProcessSavedPaymentMethodDto { SavedPaymentMethodId = Guid.NewGuid() },
            CancellationToken.None);
        savedPayRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        orchestrationMock.Verify(
            x => x.ProcessSavedPaymentAsync(It.IsAny<ProcessSavedPaymentMethodDto>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var vaultRes = await paymentsController.UpdatePaymentSessionVault(
            new UpdatePaymentSessionVaultDto { ProviderAlias = "stripe", SessionId = "pi_1", SavePaymentMethod = true },
            CancellationToken.None);
        vaultRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        orchestrationMock.Verify(
            x => x.UpdatePaymentSessionVaultAsync(It.IsAny<UpdatePaymentSessionVaultDto>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // CheckoutApiController.SignOut
        var memberServiceMock = new Mock<ICheckoutMemberService>();
        var checkoutApiController = new CheckoutApiController(
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutValidator>(),
            memberServiceMock.Object,
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IRateLimiter>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<ICheckoutDtoMapper>(),
            Mock.Of<ICurrencyConversionService>(),
            Mock.Of<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance)
        {
            ControllerContext = CreateCrossSiteControllerContext()
        };

        var signOutRes = await checkoutApiController.SignOut(CancellationToken.None);
        signOutRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        memberServiceMock.Verify(x => x.SignOutAsync(It.IsAny<CancellationToken>()), Times.Never);

        // StorefrontApiController.ClearBasket & UploadCustomLineItemFile
        var checkoutServiceMock = new Mock<ICheckoutService>();
        var customUploadServiceMock = new Mock<ICustomLineItemFileService>();
        var storefrontController = new StorefrontApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<IProductService>(),
            Mock.Of<ILocationsService>(),
            Mock.Of<ICurrencyService>(),
            Mock.Of<IStorefrontDtoMapper>(),
            Options.Create(new MerchelloSettings()),
            customLineItemFileService: customUploadServiceMock.Object)
        {
            ControllerContext = CreateCrossSiteControllerContext()
        };

        var clearRes = await storefrontController.ClearBasket(CancellationToken.None);
        clearRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        checkoutServiceMock.Verify(x => x.DeleteBasket(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("test"));
        var formFile = new FormFile(ms, 0, ms.Length, "file", "art.txt") { Headers = new HeaderDictionary(), ContentType = "text/plain" };
        var uploadRes = await storefrontController.UploadCustomLineItemFile(formFile, Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);
        uploadRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        customUploadServiceMock.VerifyNoOtherCalls();

        // StorefrontReviewsApiController.UploadPhoto
        var photoServiceMock = new Mock<IReviewPhotoService>();
        var reviewsController = new StorefrontReviewsApiController(
            Mock.Of<IReviewService>(),
            photoServiceMock.Object,
            Mock.Of<IMerchelloStoreSettingsService>(),
            Mock.Of<IRateLimiter>())
        {
            ControllerContext = CreateCrossSiteControllerContext()
        };

        var photoRes = await reviewsController.UploadPhoto(formFile, null, CancellationToken.None);
        photoRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        photoServiceMock.VerifyNoOtherCalls();

        // PostPurchaseUpsellController.Preview, AddToOrder, Skip
        var postPurchaseMock = new Mock<IPostPurchaseUpsellService>();
        var postPurchaseController = new PostPurchaseUpsellController(
            postPurchaseMock.Object,
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            new EphemeralDataProtectionProvider(),
            Mock.Of<IInvoiceService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IMemberManager>(),
            NullLogger<PostPurchaseUpsellController>.Instance)
        {
            ControllerContext = CreateCrossSiteControllerContext()
        };

        var invoiceId = Guid.NewGuid();
        var skipRes = await postPurchaseController.Skip(invoiceId, CancellationToken.None);
        skipRes.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        var previewRes = await postPurchaseController.Preview(
            invoiceId,
            new PreviewPostPurchaseDto { ProductId = Guid.NewGuid(), Quantity = 1 },
            CancellationToken.None);
        previewRes.Result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        var addRes = await postPurchaseController.AddToOrder(
            invoiceId,
            new AddPostPurchaseUpsellDto { ProductId = Guid.NewGuid(), Quantity = 1, UpsellRuleId = Guid.NewGuid() },
            CancellationToken.None);
        addRes.Result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        postPurchaseMock.VerifyNoOtherCalls();
    }

    // =========================================================================
    // XB-06: ReviewSubmissionController & DraftOrderCheckoutController hardening
    // =========================================================================

    [Fact]
    public async Task XB06_ReviewSubmissionController_Submit_EnforcesPrefixHeadersAndRateLimit()
    {
        var reviewServiceMock = new Mock<IReviewService>();
        reviewServiceMock
            .Setup(x => x.GetInvitationByTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ReviewInvitationPageDto?)null);

        using var limiter = new AtomicRateLimiter();
        var controller = new ReviewSubmissionController(
            reviewServiceMock.Object,
            Mock.Of<IMerchelloStoreSettingsService>(),
            rateLimiter: limiter);

        // 1. Invalid storePrefix must return 404 even though headers are still applied
        var badPrefixCtx = new DefaultHttpContext();
        badPrefixCtx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.70");
        var badRouteData = new RouteData();
        badRouteData.Values["storePrefix"] = "bogus";
        controller.ControllerContext = new ControllerContext { HttpContext = badPrefixCtx, RouteData = badRouteData };

        var badResult = await controller.Submit("tok-1", CancellationToken.None);
        badResult.ShouldBeOfType<NotFoundResult>();
        badPrefixCtx.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        badPrefixCtx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        badPrefixCtx.Response.Headers["X-Robots-Tag"].ToString().ShouldContain("noindex");

        // 2. Valid request emits headers and enforces 30 req/min/IP rate limit
        var okCtx = new DefaultHttpContext();
        okCtx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.71");
        controller.ControllerContext = new ControllerContext { HttpContext = okCtx, RouteData = new RouteData() };

        for (var i = 0; i < 30; i++)
        {
            var res = await controller.Submit("tok-2", CancellationToken.None);
            res.ShouldBeOfType<ViewResult>();
        }

        okCtx.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        okCtx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");

        var throttled = await controller.Submit("tok-2", CancellationToken.None);
        throttled.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task XB06_DraftOrderCheckoutController_SetsNoStoreNoReferrer_AndKeepsGetLandingReadOnly()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Draft B11 Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts([new Core.Shipping.Models.ShippingCost { CountryCode = "US", Cost = 5m }]);
        var customer = builder.CreateCustomer("draft-b11@example.com");
        var root = builder.CreateProductRoot("Draft B11 Item");
        var product = builder.CreateProduct("Draft B11 Item", root, price: 40m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 5, reservedStock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        var draftRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = new AddressDto
            {
                Name = "Draft Buyer",
                AddressOne = "1 Main St",
                TownCity = "Boston",
                PostalCode = "02110",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 5m,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Draft B11 Item",
                    Quantity = 1,
                    UnitPrice = 40m,
                    IsTaxable = false
                }
            ]
        });
        draftRes.Success.ShouldBeTrue();
        var linkRes = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draftRes.ResultObject!.Id,
            BaseOriginUrl = "https://shop.test"
        });
        linkRes.Success.ShouldBeTrue();
        var token = linkRes.ResultObject!.Token;

        var antiforgeryMock = new Mock<IAntiforgery>();
        antiforgeryMock
            .Setup(a => a.GetAndStoreTokens(It.IsAny<HttpContext>()))
            .Returns(new AntiforgeryTokenSet("req-tok-123", "cookie-tok-123", "__RequestVerificationToken", "RequestVerificationToken"));
        antiforgeryMock
            .Setup(a => a.ValidateRequestAsync(It.IsAny<HttpContext>()))
            .ThrowsAsync(new AntiforgeryValidationException("Missing antiforgery token."));

        var services = new ServiceCollection()
            .AddSingleton(antiforgeryMock.Object)
            .BuildServiceProvider();

        var controller = new DraftOrderCheckoutController(
            draftService,
            checkoutService,
            checkoutSessionService,
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
            invoiceService: invoiceService);

        var urlHelperMock = new Mock<IUrlHelper>();
        urlHelperMock.Setup(u => u.IsLocalUrl(It.IsAny<string>())).Returns((string url) => url.StartsWith("/") && !url.StartsWith("//"));
        controller.Url = urlHelperMock.Object;

        // 1. Preview sets no-store + no-referrer
        var previewCtx = new DefaultHttpContext { RequestServices = services };
        controller.ControllerContext = new ControllerContext { HttpContext = previewCtx };
        var previewRes = await controller.GetDraftPreview(token, CancellationToken.None);
        previewRes.ShouldBeOfType<OkObjectResult>();
        previewCtx.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        previewCtx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");

        // 2. GET HostedDraftLanding is strictly read-only (renders auto-POST HTML form, sets ZERO basket cookies, creates ZERO baskets)
        var getCtx = new DefaultHttpContext { RequestServices = services };
        controller.ControllerContext = new ControllerContext { HttpContext = getCtx };
        var landingRes = await controller.HostedDraftLanding(token, CancellationToken.None);
        var content = landingRes.ShouldBeOfType<ContentResult>();
        content.ContentType.ShouldBe("text/html; charset=utf-8");
        content.Content.ShouldNotBeNull();
        content.Content.ShouldContain("__RequestVerificationToken");
        content.Content.ShouldContain("req-tok-123");
        content.Content.ShouldContain("no-referrer");
        getCtx.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        getCtx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        getCtx.Response.Headers.SetCookie.ToString().ShouldNotContain(Constants.Cookies.BasketId);

        // 3. POST HostedDraftLandingPost rejects invalid antiforgery with 400
        var badPostCtx = new DefaultHttpContext { RequestServices = services };
        controller.ControllerContext = new ControllerContext { HttpContext = badPostCtx };
        var badPostRes = await controller.HostedDraftLandingPost(token, CancellationToken.None);
        badPostRes.ShouldBeOfType<BadRequestObjectResult>();

        // 4. POST HostedDraftLandingPost with valid antiforgery redirects and sets basket cookie
        antiforgeryMock
            .Setup(a => a.ValidateRequestAsync(It.IsAny<HttpContext>()))
            .Returns(Task.CompletedTask);
        var goodPostCtx = new DefaultHttpContext { RequestServices = services };
        controller.ControllerContext = new ControllerContext { HttpContext = goodPostCtx };
        var goodPostRes = await controller.HostedDraftLandingPost(token, CancellationToken.None);
        goodPostRes.ShouldBeOfType<LocalRedirectResult>();
        goodPostCtx.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        goodPostCtx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        goodPostCtx.Response.Headers.SetCookie.ToString().ShouldContain(Constants.Cookies.BasketId);
    }

    // =========================================================================
    // S04-10: Password-reset & Recovery-status Referrer-Policy/no-store/prefix
    // =========================================================================

    [Fact]
    public async Task S04_10_CheckoutPasswordResetController_SetsNoReferrerNoStoreAndRejectsInvalidPrefix()
    {
        var controller = new CheckoutPasswordResetController(Mock.Of<ICheckoutMemberService>());

        // Invalid prefix returns 404
        var badCtx = new DefaultHttpContext();
        var badRouteData = new RouteData();
        badRouteData.Values["storePrefix"] = "nonexistent";
        controller.ControllerContext = new ControllerContext { HttpContext = badCtx, RouteData = badRouteData };

        var notFound = await controller.Index("user@example.com", "secret-token", CancellationToken.None);
        notFound.ShouldBeOfType<NotFoundResult>();

        // Valid request emits Referrer-Policy: no-referrer, Cache-Control: no-store, X-Robots-Tag: noindex
        var okCtx = new DefaultHttpContext();
        okCtx.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/uk";
        var okRouteData = new RouteData();
        okRouteData.Values["storePrefix"] = "uk";
        controller.ControllerContext = new ControllerContext { HttpContext = okCtx, RouteData = okRouteData };

        var okResult = await controller.Index(null, null, CancellationToken.None);
        okResult.ShouldBeOfType<ViewResult>();
        okCtx.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        okCtx.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        okCtx.Response.Headers["X-Robots-Tag"].ToString().ShouldContain("noindex");
    }

    [Fact]
    public async Task S04_10_MerchelloCheckoutController_HandleRecoveryLink_SetsNoReferrerAndNoStoreHeadersEvenOn429()
    {
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.RateLimited(11, 10, TimeSpan.FromSeconds(30)));

        var controller = new MerchelloCheckoutController(
            NullLogger<MerchelloCheckoutController>.Instance,
            Mock.Of<ICompositeViewEngine>(),
            Mock.Of<IUmbracoContextAccessor>(),
            Options.Create(new CheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<IDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<ICurrencyService>(),
            Mock.Of<IMemberManager>(),
            Mock.Of<ICheckoutPaymentsOrchestrationService>(),
            Mock.Of<ICheckoutDtoMapper>(),
            rateLimiter: rateLimiterMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.77");
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var handleMethod = typeof(MerchelloCheckoutController).GetMethod(
            "HandleRecoveryLinkAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        handleMethod.ShouldNotBeNull();

        var task = (Task<IActionResult>)handleMethod.Invoke(
            controller,
            ["live-recovery-token", new MerchelloStoreRuntimeSettings(), CancellationToken.None])!;
        var result = await task;

        result.ShouldBeOfType<ViewResult>();
        httpContext.Response.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        httpContext.Response.Headers["Referrer-Policy"].ToString().ShouldBe("no-referrer");
        httpContext.Response.Headers["Cache-Control"].ToString().ShouldContain("no-store");
        httpContext.Response.Headers["X-Robots-Tag"].ToString().ShouldContain("noindex");
    }

    // =========================================================================
    // S06-02 & S06-03: Backend Express intent serialization & PayPal $0 trial consent/URLs
    // =========================================================================

    [Fact]
    public async Task S06_02_CreateExpressPaymentIntentAsync_FailsClosedWhenBasketAlreadyPaidOrAuthorized()
    {
        var basketId = Guid.NewGuid();
        var basket = new Basket
        {
            Id = basketId,
            Currency = "USD",
            LineItems = [new LineItem { Id = Guid.NewGuid(), Name = "Widget", Quantity = 1, Amount = 50m, LineItemType = LineItemType.Product }]
        };

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(x => x.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(x => x.GetPaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = Guid.NewGuid(), CurrencyCode = "USD", Total = 50m });

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock
            .Setup(x => x.ValidateInvoicePayable(It.IsAny<Invoice>()))
            .Returns("Already paid");

        var providerManagerMock = new Mock<IPaymentProviderManager>();

        var service = CreateExpressService(
            providerManagerMock.Object,
            Mock.Of<IPaymentService>(),
            invoiceServiceMock.Object,
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutSessionService>(),
            guardMock.Object,
            new DefaultHttpContext());

        var paidResult = await service.CreateExpressPaymentIntentAsync(
            new ExpressPaymentIntentRequestDto { ProviderAlias = "stripe", MethodAlias = "applepay" },
            CancellationToken.None);
        paidResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        paidResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>().Success.ShouldBeFalse();
        providerManagerMock.Verify(x => x.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        // Also fails closed when an unpaid invoice already has an active authorized payment
        invoiceServiceMock
            .Setup(x => x.GetPaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Invoice?)null);
        invoiceServiceMock
            .Setup(x => x.GetUnpaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice
            {
                Id = Guid.NewGuid(),
                CurrencyCode = "USD",
                Total = 50m,
                Payments =
                [
                    new Payment
                    {
                        Id = Guid.NewGuid(),
                        Amount = 50m,
                        PaymentType = PaymentType.Payment,
                        PaymentSuccess = true,
                        CaptureStatus = PaymentCaptureStatus.Authorized
                    }
                ]
            });

        var authInFlightResult = await service.CreateExpressPaymentIntentAsync(
            new ExpressPaymentIntentRequestDto { ProviderAlias = "stripe", MethodAlias = "applepay" },
            CancellationToken.None);
        authInFlightResult.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        authInFlightResult.Payload.ShouldBeOfType<ExpressPaymentIntentResponseDto>().Success.ShouldBeFalse();
        providerManagerMock.Verify(x => x.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S06_03_CreateWidgetOrderAsync_PayPalZeroTrial_EnforcesConsentAndUsesStorePrefixedReturnAndCancelUrls()
    {
        var basketId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var basket = new Basket
        {
            Id = basketId,
            Currency = "USD",
            Total = 0m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Pro Plan (14-day free trial)",
                    Quantity = 1,
                    Amount = 0m,
                    LineItemType = LineItemType.Product,
                    ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.IsSubscription] = true }
                }
            ]
        };

        var session = new CheckoutSession
        {
            BasketId = basketId,
            SelectedPaymentProviderAlias = "paypal",
            SelectedPaymentMethodAlias = "paypal",
            BillingAddress = new Address { Name = "Alice", Email = "alice@example.com", CountryCode = "US" },
            ShippingAddress = new Address { Name = "Alice", Email = "alice@example.com", CountryCode = "US" }
        };

        var invoice = new Invoice
        {
            Id = invoiceId,
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD",
            Total = 0m,
            BillingAddress = session.BillingAddress,
            ShippingAddress = session.ShippingAddress
        };

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            SupportsVaultedPayments = true
        });
        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true, IsVaultingEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("paypal", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutServiceMock
            .Setup(c => c.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock
            .Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(i => i.GetPaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Invoice?)null);
        invoiceServiceMock
            .Setup(i => i.GetUnpaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock
            .Setup(g => g.ResolveAuthorizedStorefrontMethod(registeredProvider, "paypal", false, false))
            .Returns((new PaymentMethodDefinition { Alias = "paypal", DisplayName = "PayPal", IntegrationType = PaymentIntegrationType.Widget }, (string?)null));
        guardMock.Setup(g => g.BasketHasSubscriptionProducts(basket)).Returns(true);
        guardMock.Setup(g => g.ProviderSupportsSubscriptions(registeredProvider)).Returns(true);
        guardMock.Setup(g => g.ValidateSubscriptionProviderForProductsAsync(registeredProvider, basket, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        guardMock.Setup(g => g.IsGuestOnlyCheckoutAsync(basket, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        guardMock.Setup(g => g.ValidateCheckoutSessionAsync(session, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, (string?)null));
        guardMock.Setup(g => g.BasketRequiresShipping(basket)).Returns(false);
        guardMock.Setup(g => g.ValidateInvoicePaymentMethodParity(invoice, "paypal", "paypal")).Returns((string?)null);
        guardMock
            .Setup(g => g.ValidateSubscriptionAndConsentRequirementsAsync(
                basket,
                It.IsAny<Invoice?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket _, Invoice? _, bool? terms, bool? recurring, bool requireConsent, CancellationToken _) =>
                requireConsent && (terms != true || recurring != true)
                    ? "You must accept the order terms and recurring billing agreement."
                    : null);

        CreatePaymentSessionParameters? capturedSessionParams = null;
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<CreatePaymentSessionParameters>(), It.IsAny<CancellationToken>()))
            .Callback<CreatePaymentSessionParameters, CancellationToken>((p, _) => capturedSessionParams = p)
            .ReturnsAsync(PaymentSessionResult.Redirect("https://www.paypal.com/agreements/approve?ba_token=BA-1", "setup_tok_1"));

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(new MemberIdentityUser(1));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/uk";

        var service = CreateExpressService(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            guardMock.Object,
            httpContext,
            memberManagerMock.Object);

        // 1. Missing consent MUST be rejected without returning RedirectUrl or calling CreatePaymentSessionAsync
        var rejected = await service.CreateWidgetOrderAsync(
            "paypal",
            new CreateWidgetOrderDto
            {
                MethodAlias = "paypal",
                SavePaymentMethod = true,
                AcceptedTerms = false,
                AcceptedRecurringBilling = false
            },
            CancellationToken.None);
        var rejectedDto = rejected.Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();
        rejectedDto.Success.ShouldBeFalse();
        rejectedDto.RedirectUrl.ShouldBeNull();
        paymentServiceMock.Verify(p => p.CreatePaymentSessionAsync(It.IsAny<CreatePaymentSessionParameters>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. With consent granted and no explicit ReturnUrl/CancelUrl, defaults MUST be store-prefixed /uk/checkout/return & /uk/checkout/cancel
        var accepted = await service.CreateWidgetOrderAsync(
            "paypal",
            new CreateWidgetOrderDto
            {
                MethodAlias = "paypal",
                SavePaymentMethod = true,
                AcceptedTerms = true,
                AcceptedRecurringBilling = true
            },
            CancellationToken.None);
        var acceptedDto = accepted.Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();
        acceptedDto.Success.ShouldBeTrue();
        acceptedDto.RedirectUrl.ShouldBe("https://www.paypal.com/agreements/approve?ba_token=BA-1");

        capturedSessionParams.ShouldNotBeNull();
        capturedSessionParams.ReturnUrl.ShouldBe("https://shop.example.com/uk/checkout/return");
        capturedSessionParams.CancelUrl.ShouldBe("https://shop.example.com/uk/checkout/cancel");
    }

    [Fact]
    public async Task S06_03_InitiatePaymentAsync_WhenWidgetSwitchesDynamicallyToRedirect_BlocksWithoutConsent()
    {
        var basketId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var basket = new Basket
        {
            Id = basketId,
            Currency = "USD",
            Total = 0m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Pro Plan (14-day free trial)",
                    Quantity = 1,
                    Amount = 0m,
                    LineItemType = LineItemType.Product,
                    ExtendedData = new Dictionary<string, object> { [Constants.ExtendedDataKeys.IsSubscription] = true }
                }
            ]
        };

        var session = new CheckoutSession
        {
            BasketId = basketId,
            CurrentStep = CheckoutStep.Payment,
            SelectedPaymentProviderAlias = "paypal",
            SelectedPaymentMethodAlias = "paypal",
            BillingAddress = new Address { Name = "Alice", Email = "alice@example.com", CountryCode = "US" },
            ShippingAddress = new Address { Name = "Alice", Email = "alice@example.com", CountryCode = "US" }
        };

        var invoice = new Invoice
        {
            Id = invoiceId,
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD",
            Total = 0m,
            BillingAddress = session.BillingAddress,
            ShippingAddress = session.ShippingAddress
        };

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "paypal",
            DisplayName = "PayPal",
            SupportsVaultedPayments = true
        });
        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = "paypal", IsEnabled = true, IsVaultingEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("paypal", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);
        checkoutServiceMock
            .Setup(c => c.BasketHasDigitalProductsAsync(It.IsAny<BasketHasDigitalProductsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sessionServiceMock = new Mock<ICheckoutSessionService>();
        sessionServiceMock
            .Setup(s => s.GetSessionAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(session);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(i => i.GetPaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Invoice?)null);
        invoiceServiceMock
            .Setup(i => i.GetUnpaidInvoiceForBasketAsync(basketId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock
            .Setup(g => g.ResolveAuthorizedStorefrontMethod(registeredProvider, "paypal", false, false))
            .Returns((new PaymentMethodDefinition { Alias = "paypal", DisplayName = "PayPal", IntegrationType = PaymentIntegrationType.Widget }, (string?)null));
        guardMock.Setup(g => g.BasketHasSubscriptionProducts(basket)).Returns(true);
        guardMock.Setup(g => g.ProviderSupportsSubscriptions(registeredProvider)).Returns(true);
        guardMock.Setup(g => g.ValidateSubscriptionProviderForProductsAsync(registeredProvider, basket, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        guardMock.Setup(g => g.IsGuestOnlyCheckoutAsync(basket, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        guardMock.Setup(g => g.ValidateCheckoutSessionAsync(session, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, (string?)null));
        guardMock.Setup(g => g.ValidateInvoicePaymentMethodParity(invoice, "paypal", "paypal")).Returns((string?)null);
        guardMock.Setup(g => g.IsEligibleForZeroBalanceSubscriptionVaultCheckout(basket, invoice, true, 0m)).Returns(true);
        guardMock
            .Setup(g => g.ValidateSubscriptionAndConsentRequirementsAsync(
                basket,
                It.IsAny<Invoice?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket _, Invoice? _, bool? terms, bool? recurring, bool requireConsent, CancellationToken _) =>
                requireConsent && (terms != true || recurring != true)
                    ? "Consent required before redirecting to PayPal."
                    : null);

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<CreatePaymentSessionParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentSessionResult.Redirect("https://www.paypal.com/agreements/approve?ba_token=BA-SECRET", "setup_tok_2"));

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(new MemberIdentityUser(1));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        var httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

        var orchestration = new CheckoutPaymentsOrchestrationService(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            Mock.Of<ISavedPaymentMethodService>(),
            invoiceServiceMock.Object,
            checkoutServiceMock.Object,
            sessionServiceMock.Object,
            Mock.Of<ICustomerService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            memberManagerMock.Object,
            httpContextAccessor,
            guardMock.Object,
            Mock.Of<ICheckoutExpressPaymentService>(),
            Mock.Of<ICheckoutSavedPaymentService>(),
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance);

        var result = await orchestration.InitiatePaymentAsync(
            new InitiatePaymentDto
            {
                ProviderAlias = "paypal",
                MethodAlias = "paypal",
                ReturnUrl = "https://shop.example.com/checkout/return",
                CancelUrl = "https://shop.example.com/checkout/cancel",
                SavePaymentMethod = true,
                AcceptedTerms = false,
                AcceptedRecurringBilling = false
            },
            CancellationToken.None);

        result.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var dto = result.Payload.ShouldBeOfType<PaymentSessionResultDto>();
        dto.Success.ShouldBeFalse();
        dto.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        dto.RedirectUrl.ShouldBeNull();
        dto.ErrorMessage.ShouldBe("Consent required before redirecting to PayPal.");
    }

    private static ControllerContext CreateCrossSiteControllerContext()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Request.Headers.Origin = "https://evil.example";
        return new ControllerContext { HttpContext = httpContext };
    }

    private CheckoutExpressPaymentService CreateExpressService(
        IPaymentProviderManager providerManager,
        IPaymentService paymentService,
        IInvoiceService invoiceService,
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        ICheckoutPaymentGuardService guardService,
        HttpContext httpContext,
        IMemberManager? memberManager = null)
    {
        return new CheckoutExpressPaymentService(
            providerManager,
            paymentService,
            Mock.Of<ISavedPaymentMethodService>(),
            invoiceService,
            checkoutService,
            checkoutSessionService,
            Mock.Of<IBasketCalculationService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IStorefrontContextService>(),
            _fixture.GetService<ICurrencyService>(),
            Mock.Of<IExchangeRateCache>(),
            memberManager ?? Mock.Of<IMemberManager>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<BasketFactory>(),
            _fixture.GetService<LineItemFactory>(),
            guardService,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            new HttpContextAccessor { HttpContext = httpContext },
            NullLogger<CheckoutExpressPaymentService>.Instance);
    }
}
