using System.Diagnostics;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Calculators;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Middleware;
using Merchello.Routing;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Storefront;

/// <summary>
/// Regression tests for Audit Batch B16:
/// S09-02 (Sitemap CDN cache poisoning & untrusted origin headers),
/// S09-03 (Verified-buyer payment verification & unique customer review index),
/// S09-04 (Review photo ownership, reference-counted deletion & moderation gate),
/// S04-04 (FirstOrderOnly PO & concurrent multi-basket bypass),
/// S04-08 (BuyXGetYCalculator O(log N) & overflow safety),
/// S03-04 (Unpublished/scheduled/archived product availability disclosure),
/// S03-05 (SetCurrentCountry Market.CurrencyCode, deferred cookies & gift-card pruning),
/// S03-06 (Currency cookie validation, no 1:1 fallback & GetEstimatedShipping destination context),
/// S03-08 (StorefrontCatalogService missing-FX guard on option add-ons & fixed selling plans).
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchB16SitemapReviewsDiscountsAndStorefrontTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB16SitemapReviewsDiscountsAndStorefrontTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =========================================================================
    // S09-02: Public Sitemap Cache Poisoning & Untrusted Origin Cache-Control
    // =========================================================================

    [Fact]
    public async Task S09_02_Sitemap_IgnoresUntrustedStoreHeader_BlocksRootPrefixBypass_AndDisablesPublicCachingOnUntrustedOrigin()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var sitemapService = _fixture.GetService<IProductSitemapService>();
        var settingsService = _fixture.GetService<IMerchelloStoreSettingsService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods");

        var storeAProduct = builder.CreateProductRoot("Store A Hat", taxGroup, productType);
        storeAProduct.RootUrl = "store-a-hat";
        storeAProduct.Status = ProductStatus.Active;
        builder.CreateProduct("Store A Hat", storeAProduct, 20m);

        var storeBProduct = builder.CreateProductRoot("Store B Secret SKU", taxGroup, productType);
        storeBProduct.RootUrl = "store-b-secret";
        storeBProduct.Status = ProductStatus.Active;
        builder.CreateProduct("Store B Secret SKU", storeBProduct, 99m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;
        (await multiStoreService.SetStoreDomainsAsync(storeA.Id,
        [
            new StoreDomainInput { Hostname = "store-a.example", PathPrefix = null, IsPrimary = true }
        ])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreProductsAsync(storeA.Id, true, [storeAProduct.Id])).Success.ShouldBeTrue();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b",
            DisplayName = "Store B",
            StoreCurrencyCode = "EUR"
        })).ResultObject!;
        (await multiStoreService.SetStoreDomainsAsync(storeB.Id,
        [
            new StoreDomainInput { Hostname = "*", PathPrefix = "/b", IsPrimary = true }
        ])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [storeBProduct.Id])).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Middleware MUST ignore X-Merchello-Store and ?storeId= on /sitemap-products.xml
        Guid resolvedInMiddleware = Guid.Empty;
        var middleware = new MerchelloStoreContextMiddleware(
            next: _ =>
            {
                resolvedInMiddleware = storeContext.CurrentStoreId;
                return Task.CompletedTask;
            },
            logger: NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var mwHttp = new DefaultHttpContext();
        mwHttp.Request.Scheme = "https";
        mwHttp.Request.Host = new HostString("store-a.example");
        mwHttp.Request.Path = "/sitemap-products.xml";
        mwHttp.Request.Headers[Constants.MultiStore.StoreHeaderName] = "store-b";
        mwHttp.Request.QueryString = new QueryString($"?{Constants.MultiStore.StoreQueryParam}={storeB.Id:D}");

        await middleware.InvokeAsync(
            mwHttp,
            storeContext,
            multiStoreService,
            Mock.Of<IMerchelloPermissionEvaluator>());

        resolvedInMiddleware.ShouldBe(storeA.Id);

        // 2. Direct controller invocation with X-Merchello-Store: store-b on Store A's host MUST return Store A's sitemap (not Store B!)
        var controller = new ProductSitemapController(
            sitemapService,
            rateLimiter: null,
            storeSettingsService: settingsService,
            storeContext: storeContext,
            multiStoreService: multiStoreService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("store-a.example");
        controller.HttpContext.Request.Path = "/sitemap-products.xml";
        controller.HttpContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = "store-b";

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var poisonedAttempt = await controller.GetProductSitemap(CancellationToken.None);
            var content = poisonedAttempt.ShouldBeOfType<ContentResult>();
            content.Content!.ShouldContain("store-a-hat");
            content.Content!.ShouldNotContain("store-b-secret");
            controller.Response.Headers.CacheControl.ToString().ShouldBe("public, max-age=300");
        }

        // 3. Root /sitemap-products.xml MUST return 404 when active store only binds to a path prefix ("/b")
        var prefixController = new ProductSitemapController(
            sitemapService,
            rateLimiter: null,
            storeSettingsService: settingsService,
            storeContext: storeContext,
            multiStoreService: multiStoreService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        prefixController.HttpContext.Request.Scheme = "https";
        prefixController.HttpContext.Request.Host = new HostString("any.example");
        prefixController.HttpContext.Request.Path = "/sitemap-products.xml";
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var rootOnPrefixedStore = await prefixController.GetProductSitemap(CancellationToken.None);
            rootOnPrefixedStore.ShouldBeOfType<NotFoundResult>();
        }

        // 4. Untrusted origin (wildcard Hostname="*" and no WebsiteUrl) MUST emit Cache-Control: private, no-store (never public!)
        var untrustedController = new ProductSitemapController(
            sitemapService,
            rateLimiter: null,
            storeSettingsService: settingsService,
            storeContext: storeContext,
            multiStoreService: multiStoreService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        untrustedController.HttpContext.Request.Scheme = "https";
        untrustedController.HttpContext.Request.Host = new HostString("attacker-host.invalid");
        untrustedController.HttpContext.Request.Path = "/b/sitemap-products.xml";
        untrustedController.HttpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/b";

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var untrustedResp = await untrustedController.GetStorePrefixedProductSitemap("b", CancellationToken.None);
            untrustedResp.ShouldBeOfType<ContentResult>();
            var cacheControl = untrustedController.Response.Headers.CacheControl.ToString();
            cacheControl.ShouldContain("no-store");
            cacheControl.ShouldNotContain("public");
        }
    }

    // =========================================================================
    // S09-03: Verified-Buyer Payment Check & One Review Per (Store, Product, Customer)
    // =========================================================================

    [Fact]
    public async Task S09_03_VerifiedBuyerRequiresPaidOrConfirmedPo_AndBlocksDuplicateAuthenticatedReviews()
    {
        var reviewService = _fixture.GetService<IReviewService>();
        var settingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var mergeService = _fixture.GetService<ICustomerMergeService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productRoot = builder.CreateProductRoot("Competition Gi", taxGroup);
        var variant = builder.CreateProduct("Competition Gi - A2", productRoot, 150m);
        var warehouse = builder.CreateWarehouse("Main WH");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, 0m);

        // Customer 1: has ONLY an unpaid (abandoned checkout) invoice
        var unpaidCustomer = builder.CreateCustomer("unpaid.buyer@example.com", "Unpaid", "Buyer");
        var unpaidInvoice = builder.CreateInvoice("unpaid.buyer@example.com", 150m, unpaidCustomer);
        unpaidInvoice.BasketId = Guid.NewGuid();
        var unpaidOrder = builder.CreateOrder(unpaidInvoice, warehouse, shippingOption);
        builder.CreateLineItem(unpaidOrder, variant, "Competition Gi - A2", 1, 150m);

        // Customer 2: has a fully refunded invoice
        var refundedCustomer = builder.CreateCustomer("refunded.buyer@example.com", "Refunded", "Buyer");
        var refundedInvoice = builder.CreateInvoice("refunded.buyer@example.com", 150m, refundedCustomer);
        var refundedOrder = builder.CreateOrder(refundedInvoice, warehouse, shippingOption);
        builder.CreateLineItem(refundedOrder, variant, "Competition Gi - A2", 1, 150m);
        var paidTxn = builder.CreatePayment(refundedInvoice, 150m, refundedInvoice.CurrencyCode);
        var refundTxn = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = refundedInvoice.Id,
            Amount = -150m,
            CurrencyCode = refundedInvoice.CurrencyCode,
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true,
            ParentPaymentId = paidTxn.Id,
            DateCreated = DateTime.UtcNow
        };
        _fixture.DbContext.Payments.Add(refundTxn);

        // Customer 3: has a confirmed Purchase Order (no payment yet)
        var poCustomer = builder.CreateCustomer("po.buyer@example.com", "PO", "Buyer");
        var poInvoice = builder.CreateInvoice("po.buyer@example.com", 150m, poCustomer);
        poInvoice.PurchaseOrder = "PO-2026-99";
        var poOrder = builder.CreateOrder(poInvoice, warehouse, shippingOption);
        builder.CreateLineItem(poOrder, variant, "Competition Gi - A2", 1, 150m);

        // Customer 4: has a paid invoice
        var paidCustomer = builder.CreateCustomer("paid.buyer@example.com", "Paid", "Buyer");
        var paidInvoice = builder.CreateInvoice("paid.buyer@example.com", 150m, paidCustomer);
        var paidOrder = builder.CreateOrder(paidInvoice, warehouse, shippingOption);
        builder.CreateLineItem(paidOrder, variant, "Competition Gi - A2", 1, 150m);
        builder.CreatePayment(paidInvoice, 150m, paidInvoice.CurrencyCode);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var runtime = await settingsService.GetRuntimeSettingsAsync();
        var prevRequireVerified = runtime.Reviews.RequireVerifiedToReview;
        var prevAutoApproveVerified = runtime.Reviews.AutoApproveVerified;
        var prevAutoApproveUnverified = runtime.Reviews.AutoApproveUnverified;
        runtime.Reviews.AutoApproveVerified = true;
        runtime.Reviews.AutoApproveUnverified = false;

        try
        {
            // 1. With RequireVerifiedToReview = true, unpaid & fully refunded buyers MUST be rejected
            runtime.Reviews.RequireVerifiedToReview = true;
            var unpaidBlocked = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthenticatedCustomerId = unpaidCustomer.Id,
                AuthenticatedCustomerEmail = unpaidCustomer.Email,
                AuthorName = "Unpaid Buyer",
                Rating = 1,
                Body = "Attempted verified review from abandoned checkout."
            });
            unpaidBlocked.Success.ShouldBeFalse();

            var refundedBlocked = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthenticatedCustomerId = refundedCustomer.Id,
                AuthenticatedCustomerEmail = refundedCustomer.Email,
                AuthorName = "Refunded Buyer",
                Rating = 1,
                Body = "Attempted verified review from fully refunded order."
            });
            refundedBlocked.Success.ShouldBeFalse();

            // 2. With RequireVerifiedToReview = false, unpaid buyer creates Pending unverified review
            runtime.Reviews.RequireVerifiedToReview = false;
            var unpaidReview = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthenticatedCustomerId = unpaidCustomer.Id,
                AuthenticatedCustomerEmail = unpaidCustomer.Email,
                AuthorName = "Unpaid Buyer",
                Rating = 3,
                Body = "Unverified comment."
            });
            unpaidReview.Success.ShouldBeTrue();
            unpaidReview.ResultObject!.IsVerifiedBuyer.ShouldBeFalse();

            await using (var dbCheck = _fixture.CreateDbContext())
            {
                var row = await dbCheck.ProductReviews.AsNoTracking().SingleAsync(r => r.Id == unpaidReview.ResultObject.Id);
                row.Status.ShouldBe(ReviewStatus.Pending);
            }

            // 3. Confirmed Purchase Order qualifies as verified buyer & auto-approves
            runtime.Reviews.RequireVerifiedToReview = true;
            var poReview = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthenticatedCustomerId = poCustomer.Id,
                AuthenticatedCustomerEmail = poCustomer.Email,
                AuthorName = "PO Buyer",
                Rating = 5,
                Body = "Great B2B order!"
            });
            poReview.Success.ShouldBeTrue(string.Join("; ", poReview.Messages.Select(m => m.Message)));
            poReview.ResultObject!.IsVerifiedBuyer.ShouldBeTrue();

            // 4. Paid buyer succeeds ONCE with IsVerifiedBuyer = true, and second submission is blocked
            var paidReview1 = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthenticatedCustomerId = paidCustomer.Id,
                AuthenticatedCustomerEmail = paidCustomer.Email,
                AuthorName = "Paid Buyer",
                Rating = 5,
                Body = "First legitimate review."
            });
            paidReview1.Success.ShouldBeTrue(string.Join("; ", paidReview1.Messages.Select(m => m.Message)));
            paidReview1.ResultObject!.IsVerifiedBuyer.ShouldBeTrue();

            var paidReview2 = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthenticatedCustomerId = paidCustomer.Id,
                AuthenticatedCustomerEmail = paidCustomer.Email,
                AuthorName = "Paid Buyer",
                Rating = 5,
                Body = "Duplicate review attempt."
            });
            paidReview2.Success.ShouldBeFalse();

            // 5. DB-level filtered unique index rejects raw duplicate (StoreId, ProductRootId, CustomerId)
            await using (var rawDb = _fixture.CreateDbContext())
            {
                var reviewFactory = _fixture.GetService<ReviewFactory>();
                rawDb.ProductReviews.Add(reviewFactory.CreateReview(
                    productRootId: productRoot.Id,
                    authorName: "Raw Dup",
                    rating: 5,
                    body: "Direct DB duplicate",
                    customerId: paidCustomer.Id));
                await Should.ThrowAsync<DbUpdateException>(() => rawDb.SaveChangesAsync());
            }

            // 6. Merging poCustomer -> paidCustomer (both reviewed the same product!) succeeds cleanly
            var mergeRes = await mergeService.MergeAsync(new MergeCustomersParameters
            {
                SourceCustomerId = poCustomer.Id,
                TargetCustomerId = paidCustomer.Id,
                ActorUserName = "admin"
            });
            mergeRes.Success.ShouldBeTrue(string.Join("; ", mergeRes.Messages.Select(m => m.Message)));
        }
        finally
        {
            runtime.Reviews.RequireVerifiedToReview = prevRequireVerified;
            runtime.Reviews.AutoApproveVerified = prevAutoApproveVerified;
            runtime.Reviews.AutoApproveUnverified = prevAutoApproveUnverified;
        }
    }

    // =========================================================================
    // S09-04: Photo Token Ownership, Reference-Counted Delete & Moderation Gate
    // =========================================================================

    [Fact]
    public async Task S09_04_ReviewPhotos_BlockTokenHijacking_RefCountDeletion_AndGateUnapprovedReads()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello-b16-photos-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var hostEnvMock = new Mock<IHostEnvironment>();
            hostEnvMock.SetupGet(e => e.ContentRootPath).Returns(tempRoot);
            var localPhotoService = new ReviewPhotoService(hostEnvMock.Object, NullLogger<ReviewPhotoService>.Instance);

            var reviewService = new ReviewService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IReviewProviderManager>(),
                _fixture.GetService<ReviewFactory>(),
                localPhotoService,
                _fixture.GetService<IMerchelloStoreSettingsService>(),
                _fixture.GetService<ICacheService>(),
                _fixture.GetService<IMerchelloNotificationPublisher>(),
                _fixture.GetService<IMediaUrlResolver>(),
                NullLogger<ReviewService>.Instance,
                _fixture.GetService<IStoreContext>(),
                _fixture.GetService<IPaymentService>());

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("Standard", 20m);
            var productRoot = builder.CreateProductRoot("Photo Test Rashguard", taxGroup);
            await builder.SaveChangesAsync();

            var settingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
            var runtime = await settingsService.GetRuntimeSettingsAsync();
            runtime.Reviews.Enabled = true;
            runtime.Reviews.AllowGuestReviews = true;
            runtime.Reviews.AllowPhotoUploads = true;
            runtime.Reviews.RequireVerifiedToReview = false;
            runtime.Reviews.AutoApproveUnverified = false;

            byte[] validPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
            var rateLimiterMock = new Mock<IRateLimiter>();
            rateLimiterMock
                .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                .Returns(RateLimitResult.Allowed(1, 50));

            // 1. Upload photo via controller -> preview cookie emitted
            var uploadHttp = new DefaultHttpContext();
            uploadHttp.Request.Headers["X-Requested-With"] = "fetch";
            var uploadController = new StorefrontReviewsApiController(
                reviewService, localPhotoService, settingsService, rateLimiterMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = uploadHttp }
            };

            using var stream = new MemoryStream(validPng);
            var formFile = new FormFile(stream, 0, validPng.Length, "file", "gi.png")
            {
                Headers = new HeaderDictionary(),
                ContentType = "image/png"
            };
            var uploadAction = await uploadController.UploadPhoto(formFile);
            var uploadedDto = uploadAction.ShouldBeOfType<OkObjectResult>().Value
                .ShouldBeOfType<Core.Reviews.Dtos.ReviewPhotoUploadResultDto>();
            var token = uploadedDto.Token;
            var previewSetCookie = uploadHttp.Response.Headers.SetCookie.ToString();
            previewSetCookie.ShouldContain("Merchello.ReviewPhotoPreview");

            // 2. Unreferenced photo: anonymous WITHOUT cookie -> 404; uploader WITH preview cookie -> 200 private no-store
            var anonHttp = new DefaultHttpContext();
            var anonController = new StorefrontReviewsApiController(
                reviewService, localPhotoService, settingsService, rateLimiterMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = anonHttp }
            };
            (await anonController.GetPhoto(token)).ShouldBeOfType<NotFoundResult>();

            var uploaderPreviewHttp = new DefaultHttpContext();
            uploaderPreviewHttp.Request.Headers.Cookie = $"Merchello.ReviewPhotoPreview={token}";
            var previewController = new StorefrontReviewsApiController(
                reviewService, localPhotoService, settingsService, rateLimiterMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = uploaderPreviewHttp }
            };
            (await previewController.GetPhoto(token)).ShouldBeOfType<FileContentResult>();
            uploaderPreviewHttp.Response.Headers.CacheControl.ToString().ShouldBe("private, no-store");

            // 3. Attach photo to Review A (starts Pending)
            var reviewA = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthorName = "Legit Author",
                Rating = 5,
                Body = "Legitimate review with photo.",
                PhotoTokens = [token]
            });
            reviewA.Success.ShouldBeTrue();
            var reviewAId = reviewA.ResultObject!.Id;

            // Pending review photo: anonymous (even with old preview cookie!) -> 404; Backoffice moderator -> 200 private no-store
            (await previewController.GetPhoto(token)).ShouldBeOfType<NotFoundResult>();

            var backOfficeUserMock = new Mock<IUser>();
            var backOfficeSecurityMock = new Mock<IBackOfficeSecurity>();
            backOfficeSecurityMock.SetupGet(s => s.CurrentUser).Returns(backOfficeUserMock.Object);
            var backOfficeAccessorMock = new Mock<IBackOfficeSecurityAccessor>();
            backOfficeAccessorMock.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurityMock.Object);

            var moderatorHttp = new DefaultHttpContext();
            var moderatorController = new StorefrontReviewsApiController(
                reviewService, localPhotoService, settingsService, rateLimiterMock.Object,
                backOfficeSecurityAccessor: backOfficeAccessorMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = moderatorHttp }
            };
            (await moderatorController.GetPhoto(token)).ShouldBeOfType<FileContentResult>();
            moderatorHttp.Response.Headers.CacheControl.ToString().ShouldBe("private, no-store");

            // Approve Review A -> public anonymous read now returns 200 with immutable public cache
            (await reviewService.ModerateReviewAsync(new ModerateReviewParameters
            {
                ReviewId = reviewAId,
                Status = ReviewStatus.Approved
            })).Success.ShouldBeTrue();

            var publicHttp = new DefaultHttpContext();
            var publicController = new StorefrontReviewsApiController(
                reviewService, localPhotoService, settingsService, rateLimiterMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = publicHttp }
            };
            (await publicController.GetPhoto(token)).ShouldBeOfType<FileContentResult>();
            publicHttp.Response.Headers.CacheControl.ToString().ShouldContain("public");

            // 4. Token hijacking attempt: Review B trying to attach Review A's already-claimed token MUST fail
            var hijackRes = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
            {
                ProductRootId = productRoot.Id,
                AuthorName = "Attacker",
                Rating = 1,
                Body = "Hijacking victim photo token.",
                PhotoTokens = [token]
            });
            hijackRes.Success.ShouldBeFalse();

            // 5. Reference-counted deletion: if a legacy DB row also references the same token, deleting one row preserves the file
            var reviewFactory = _fixture.GetService<ReviewFactory>();
            var legacyDup = reviewFactory.CreateReview(
                productRootId: productRoot.Id,
                authorName: "Legacy Shared Photo Row",
                rating: 4,
                body: "Legacy shared photo",
                status: ReviewStatus.Pending,
                photosJson: localPhotoService.SerializePhotos([new ReviewPhotoDescriptor
                {
                    Id = token,
                    StorageToken = token,
                    Url = localPhotoService.GetPublicUrl(token)
                }]));
            await using (var db = _fixture.CreateDbContext())
            {
                db.ProductReviews.Add(legacyDup);
                await db.SaveChangesAsync();
            }

            (await reviewService.DeleteReviewAsync(legacyDup.Id)).Success.ShouldBeTrue();
            localPhotoService.PhotoExists(token).ShouldBeTrue(); // Still referenced by reviewA!

            (await reviewService.DeleteReviewAsync(reviewAId)).Success.ShouldBeTrue();
            localPhotoService.PhotoExists(token).ShouldBeFalse(); // Last reference gone -> deleted!
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    // =========================================================================
    // S04-04: FirstOrderOnly Confirmed Purchase Order & Multi-Basket Concurrency
    // =========================================================================

    [Fact]
    public async Task S04_04_FirstOrderOnly_CountsConfirmedPurchaseOrders_AndBlocksConcurrentUnpaidBasketStaging()
    {
        var discountService = _fixture.GetService<IDiscountService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var builder = _fixture.CreateDataBuilder();
        var poCustomer = builder.CreateCustomer("b2b.po@example.com", "B2B", "Buyer");
        var poInvoice = builder.CreateInvoice("b2b.po@example.com", 500m, poCustomer);
        poInvoice.BasketId = Guid.NewGuid(); // Created from checkout basket with SkipPaymentRecording = true
        poInvoice.PurchaseOrder = "PO-2026-001";

        var concurrentCustomer = builder.CreateCustomer("concurrent.first@example.com", "Multi", "Basket");
        var basket1Invoice = builder.CreateInvoice("concurrent.first@example.com", 100m, concurrentCustomer);
        basket1Invoice.BasketId = Guid.NewGuid();
        var basket2Invoice = builder.CreateInvoice("concurrent.first@example.com", 100m, concurrentCustomer);
        basket2Invoice.BasketId = Guid.NewGuid();

        var firstOrderDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Welcome 10",
            Code = "WELCOME10",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            FirstOrderOnly = true,
            PerCustomerUsageLimit = null, // Explicitly null!
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        _fixture.DbContext.Discounts.Add(firstOrderDiscount);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Confirmed Purchase Order (BasketId != null, PurchaseOrder set, 0 payments) MUST count as prior order
        var hasPriorFromService = await discountService.HasPriorOrdersAsync(
            poCustomer.Id,
            "b2b.po@example.com");
        hasPriorFromService.ShouldBeTrue();

        using (var scope = scopeProvider.CreateScope())
        {
            var (poStaged, basket1Staged, basket2Staged) = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var poAttempt = await DiscountService.TryStageUsageInDbContextAsync(
                    db,
                    firstOrderDiscount.Id,
                    Guid.NewGuid(),
                    poCustomer.Id,
                    billingEmail: "b2b.po@example.com",
                    amount: 50m,
                    totalUsageLimit: null,
                    perCustomerLimit: null,
                    excludedInvoiceIds: null,
                    logger: NullLogger.Instance,
                    ct: CancellationToken.None,
                    firstOrderOnly: true,
                    basketId: Guid.NewGuid());

                // 2. Two simultaneous unpaid invoices across two baskets for a brand-new buyer:
                // Basket 1 stages cleanly; Basket 2 MUST be blocked even when PerCustomerUsageLimit is null!
                var firstAttempt = await DiscountService.TryStageUsageInDbContextAsync(
                    db,
                    firstOrderDiscount.Id,
                    basket1Invoice.Id,
                    concurrentCustomer.Id,
                    billingEmail: "concurrent.first@example.com",
                    amount: 10m,
                    totalUsageLimit: null,
                    perCustomerLimit: null,
                    excludedInvoiceIds: null,
                    logger: NullLogger.Instance,
                    ct: CancellationToken.None,
                    firstOrderOnly: true,
                    basketId: basket1Invoice.BasketId);
                await db.SaveChangesAsync();

                var secondAttempt = await DiscountService.TryStageUsageInDbContextAsync(
                    db,
                    firstOrderDiscount.Id,
                    basket2Invoice.Id,
                    concurrentCustomer.Id,
                    billingEmail: "concurrent.first@example.com",
                    amount: 10m,
                    totalUsageLimit: null,
                    perCustomerLimit: null,
                    excludedInvoiceIds: null,
                    logger: NullLogger.Instance,
                    ct: CancellationToken.None,
                    firstOrderOnly: true,
                    basketId: basket2Invoice.BasketId);

                return (poAttempt, firstAttempt, secondAttempt);
            });
            scope.Complete();

            poStaged.ShouldBeFalse();
            basket1Staged.ShouldBeTrue();
            basket2Staged.ShouldBeFalse();
        }
    }

    // =========================================================================
    // S04-08: BuyXGetYCalculator O(log N) Performance & Overflow Safety
    // =========================================================================

    [Fact]
    public void S04_08_BuyXGetYCalculator_HighValueMinimumAmount_DoesNotOverflowAndCompletesFast()
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var calculator = new BuyXGetYCalculator(currencyService);

        var productId = Guid.NewGuid();
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Spend $1 Get 1 Free",
            Category = DiscountCategory.BuyXGetY
        };
        discount.SetBuyXGetYConfig(new DiscountBuyXGetYConfig
        {
            BuyTriggerType = BuyXTriggerType.MinimumPurchaseAmount,
            BuyTriggerValue = 1m,
            BuyTargetType = DiscountTargetType.AllProducts,
            GetQuantity = 1,
            GetValueType = DiscountValueType.Free,
            GetValue = 100m,
            GetTargetType = DiscountTargetType.AllProducts,
            SelectionMethod = BuyXGetYSelectionMethod.Cheapest
        });

        // Total = 10,000 * 1,000,000 = 10,000,000,000m (> int.MaxValue!)
        // Buying 1 unit ($1,000,000) covers $1,000,000 of spend triggers -> unlocks remaining 9,999 units free!
        var context = new DiscountContext
        {
            CurrencyCode = "USD",
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = productId,
                    ProductRootId = Guid.NewGuid(),
                    Sku = "HIGH-VAL",
                    Quantity = 10_000,
                    UnitPrice = 1_000_000m,
                    LineTotal = 10_000_000_000m
                }
            ]
        };

        var sw = Stopwatch.StartNew();
        var calcResult = calculator.Calculate(discount, context);
        sw.Stop();

        calcResult.Success.ShouldBeTrue();
        calcResult.DiscountedLineItems.Single().DiscountedQuantity.ShouldBe(9_999);
        calcResult.TotalDiscountAmount.ShouldBe(9_999_000_000m);
        sw.ElapsedMilliseconds.ShouldBeLessThan(500);

        // Also verify partial-deal overlapping MinimumQuantity (Buy 2 Get 3 Free with 4 units -> 1 trigger, 2 free)
        var partialDiscount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Buy 2 Get 3 Free",
            Category = DiscountCategory.BuyXGetY
        };
        partialDiscount.SetBuyXGetYConfig(new DiscountBuyXGetYConfig
        {
            BuyTriggerType = BuyXTriggerType.MinimumQuantity,
            BuyTriggerValue = 2m,
            BuyTargetType = DiscountTargetType.AllProducts,
            GetQuantity = 3,
            GetValueType = DiscountValueType.Free,
            GetValue = 100m,
            GetTargetType = DiscountTargetType.AllProducts,
            SelectionMethod = BuyXGetYSelectionMethod.Cheapest
        });
        var partialContext = new DiscountContext
        {
            CurrencyCode = "USD",
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = productId,
                    ProductRootId = Guid.NewGuid(),
                    Sku = "PARTIAL",
                    Quantity = 4,
                    UnitPrice = 25m,
                    LineTotal = 100m
                }
            ]
        };
        var partialResult = calculator.Calculate(partialDiscount, partialContext);
        partialResult.Success.ShouldBeTrue();
        partialResult.DiscountedLineItems.Single().DiscountedQuantity.ShouldBe(2);
        partialResult.TotalDiscountAmount.ShouldBe(50m);
    }

    // =========================================================================
    // S03-04: GetProductAvailability Blocks Draft, Scheduled & Archived Products
    // =========================================================================

    [Fact]
    public async Task S03_04_GetProductAvailability_Returns404ForDraftScheduledAndArchivedProducts()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("US WH", "US");
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);

        var draftRoot = builder.CreateProductRoot("Draft Drop", taxGroup);
        draftRoot.Status = ProductStatus.Draft;
        var draftVariant = builder.CreateProduct("Draft Drop V1", draftRoot, 50m);
        draftVariant.AvailableForPurchase = true;
        draftVariant.CanPurchase = true;
        builder.AddWarehouseToProductRoot(draftRoot, warehouse);
        builder.CreateProductWarehouse(draftVariant, warehouse, stock: 42, trackStock: true);

        var scheduledRoot = builder.CreateProductRoot("Future Drop", taxGroup);
        scheduledRoot.Status = ProductStatus.Active;
        scheduledRoot.PublishAtUtc = DateTime.UtcNow.AddDays(7);
        var scheduledVariant = builder.CreateProduct("Future Drop V1", scheduledRoot, 50m);
        scheduledVariant.AvailableForPurchase = true;
        scheduledVariant.CanPurchase = true;
        builder.AddWarehouseToProductRoot(scheduledRoot, warehouse);
        builder.CreateProductWarehouse(scheduledVariant, warehouse, stock: 42, trackStock: true);

        var archivedRoot = builder.CreateProductRoot("Archived Drop", taxGroup);
        archivedRoot.Status = ProductStatus.Archived;
        var archivedVariant = builder.CreateProduct("Archived Drop V1", archivedRoot, 50m);
        archivedVariant.AvailableForPurchase = true;
        archivedVariant.CanPurchase = true;
        builder.AddWarehouseToProductRoot(archivedRoot, warehouse);
        builder.CreateProductWarehouse(archivedVariant, warehouse, stock: 42, trackStock: true);

        var liveRoot = builder.CreateProductRoot("Live Drop", taxGroup);
        liveRoot.Status = ProductStatus.Active;
        var liveVariant = builder.CreateProduct("Live Drop V1", liveRoot, 50m);
        liveVariant.AvailableForPurchase = true;
        liveVariant.CanPurchase = true;
        builder.AddWarehouseToProductRoot(liveRoot, warehouse);
        builder.CreateProductWarehouse(liveVariant, warehouse, stock: 42, trackStock: true);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var contextMock = new Mock<IStorefrontContextService>();
        contextMock
            .Setup(c => c.GetProductAvailabilityForLocationAsync(
                It.IsAny<Core.Storefront.Services.Parameters.ProductAvailabilityParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductLocationAvailability(
                CanShipToLocation: true,
                HasStock: true,
                AvailableStock: 42,
                StatusMessage: "In Stock",
                ShowStockLevels: true));

        var controller = new StorefrontApiController(
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICheckoutDiscountService>(),
            contextMock.Object,
            _fixture.GetService<IProductService>(),
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<ICurrencyService>(),
            new StorefrontDtoMapper(_fixture.GetService<ICurrencyService>(), _fixture.GetService<ICurrencyConversionService>()),
            Options.Create(new MerchelloSettings()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await controller.GetProductAvailability(draftVariant.Id, "US", null)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetProductAvailability(scheduledVariant.Id, "US", null)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetProductAvailability(archivedVariant.Id, "US", null)).ShouldBeOfType<NotFoundObjectResult>();
        (await controller.GetProductAvailability(liveVariant.Id, "US", null)).ShouldBeOfType<OkObjectResult>();
    }

    // =========================================================================
    // S03-05: SetCurrentCountry Honors Market.CurrencyCode, Defers Cookies & Prunes Gift Cards
    // =========================================================================

    [Fact]
    public async Task S03_05_SetCurrentCountry_HonorsMarketCurrency_PrunesForeignGiftCards_AndDefersCookiesOnFailure()
    {
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        var productService = _fixture.GetService<IProductService>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("EU WH", "SE");
        builder.AddServiceRegion(warehouse, "SE");
        builder.AddServiceRegion(warehouse, "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 25m);
        var productRoot = builder.CreateProductRoot("Nordic Parka", taxGroup);
        var product = builder.CreateProduct("Nordic Parka L", productRoot, 60m);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 25, trackStock: true);
        await builder.SaveChangesAsync();

        // Configure "Europe (EUR)" market covering Sweden ("SE") with EUR currency + €49.00 fixed PriceList
        var euMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Europe (EUR)",
            Alias = "eu-eur",
            CurrencyCode = "EUR",
            CountryCodes = ["SE", "DE"],
            PricesIncludeTax = false,
            IsActive = true
        })).ResultObject!;

        var euPriceList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "EU Fixed EUR",
            CurrencyCode = "EUR",
            IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = euMarket.Id }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(
            euPriceList.Id,
            [new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 49.00m }]);

        // Create USD basket with a USD gift card applied in the checkout session
        var basket = checkoutService.CreateBasket("USD", "$");
        var li = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, li, "US");
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "US" });
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id,
        [
            new AppliedGiftCardSessionItem
            {
                GiftCardId = Guid.NewGuid(),
                Code = "GC-USD-ONLY",
                CurrencyCode = "USD",
                AvailableBalance = 20m,
                AppliedAmount = 20m
            }
        ]);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basket.Id}";
        var accessor = _fixture.GetService<IHttpContextAccessor>();
        accessor.HttpContext = httpContext;

        var locationsMock = new Mock<ILocationsService>();
        locationsMock
            .Setup(l => l.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("SE", "Sweden"), new CountryAvailability("US", "United States")]);

        var countryCurrencyMock = new Mock<ICountryCurrencyMappingService>();
        countryCurrencyMock.Setup(m => m.GetCurrencyForCountry("SE")).Returns("SEK"); // Static ISO map returns SEK!
        countryCurrencyMock.Setup(m => m.GetCurrencyForCountry("US")).Returns("USD");

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock.Setup(c => c.GetRateAsync("USD", "EUR", It.IsAny<CancellationToken>())).ReturnsAsync(0.90m);
        fxCacheMock.Setup(c => c.GetRateAsync("EUR", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(1.11m);
        fxCacheMock.Setup(c => c.GetRateAsync("USD", "SEK", It.IsAny<CancellationToken>())).ReturnsAsync(10.5m);

        var realContextService = new StorefrontContextService(
            accessor,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "US" }),
            locationsMock.Object,
            _fixture.GetService<ILocalityCatalog>(),
            currencyService,
            countryCurrencyMock.Object,
            fxCacheMock.Object,
            checkoutService,
            productService,
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<IShippingOptionEligibilityService>(),
            marketService: marketService);

        var controller = new StorefrontApiController(
            checkoutService,
            checkoutDiscountService,
            realContextService,
            productService,
            locationsMock.Object,
            currencyService,
            new StorefrontDtoMapper(currencyService, _fixture.GetService<ICurrencyConversionService>()),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            marketService: marketService,
            checkoutSessionService: checkoutSessionService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        // 1. Selecting Sweden MUST pick Market.CurrencyCode = "EUR" (NOT "SEK"), apply fixed €49.00 price, and prune USD gift card
        var okResult = await controller.SetCurrentCountry(new SetCountryDto { CountryCode = "SE" }, CancellationToken.None);
        var setCountryDto = okResult.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SetCountryResultDto>();
        setCountryDto.CurrencyCode.ShouldBe("EUR");

        _fixture.DbContext.ChangeTracker.Clear();
        var reloaded = await _fixture.DbContext.Baskets.FindAsync(basket.Id);
        reloaded!.Currency.ShouldBe("EUR");
        reloaded.MarketId.ShouldBe(euMarket.Id);
        reloaded.LineItems.Single().PresentmentUnitPriceOverride.ShouldBe(49.00m);

        var sessionAfter = await checkoutSessionService.GetSessionAsync(basket.Id);
        sessionAfter.AppliedGiftCards.ShouldBeEmpty();

        // 2. When ConvertBasketCurrencyAsync fails, SetCurrentCountry MUST return 400 AND emit ZERO Set-Cookie headers
        var failingCheckoutMock = new Mock<ICheckoutService>();
        var failedConv = new CrudResult<Basket>();
        failedConv.AddErrorMessage("Currency conversion rejected by handler.");
        failingCheckoutMock
            .Setup(c => c.ConvertBasketCurrencyAsync(It.IsAny<ConvertBasketCurrencyParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failedConv);

        var failHttp = new DefaultHttpContext();
        accessor.HttpContext = failHttp;
        var failController = new StorefrontApiController(
            failingCheckoutMock.Object,
            checkoutDiscountService,
            realContextService,
            productService,
            locationsMock.Object,
            currencyService,
            new StorefrontDtoMapper(currencyService, _fixture.GetService<ICurrencyConversionService>()),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }))
        {
            ControllerContext = new ControllerContext { HttpContext = failHttp }
        };

        var badRes = await failController.SetCurrentCountry(new SetCountryDto { CountryCode = "SE" }, CancellationToken.None);
        badRes.ShouldBeOfType<BadRequestObjectResult>();
        failHttp.Response.Headers.SetCookie.Count.ShouldBe(0);
    }

    // =========================================================================
    // S03-06: Invalid Currency Cookie Fallback & Destination-Scoped GetEstimatedShipping
    // =========================================================================

    [Fact]
    public async Task S03_06_InvalidCurrencyCookieFallsBackToStoreCurrency_AndGetEstimatedShippingUsesRequestedCountryContext()
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var marketService = _fixture.GetService<IMarketService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(c => c.GetRateAsync("USD", "JPY", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null); // Missing USD->JPY FX rate

        var taxProviderMock = new Mock<ITaxProviderManager>();
        taxProviderMock
            .Setup(t => t.GetShippingTaxConfigurationAsync("US", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());
        taxProviderMock
            .Setup(t => t.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.FixedRate(20m));

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{Constants.Cookies.Currency}=ZZZ; {Constants.Cookies.ShippingCountry}=US";
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var contextService = new StorefrontContextService(
            accessor,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "US", DisplayPricesIncTax = false, PricesIncludeTax = false }),
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<ILocalityCatalog>(),
            currencyService,
            Mock.Of<ICountryCurrencyMappingService>(),
            fxCacheMock.Object,
            checkoutService,
            _fixture.GetService<IProductService>(),
            taxProviderMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            marketService: marketService);

        // 1. Invalid "ZZZ" cookie falls back to "USD"
        var zzzCurrency = await contextService.GetCurrencyAsync();
        zzzCurrency.CurrencyCode.ShouldBe("USD");
        (await contextService.GetCurrencyContextAsync()).CurrencyCode.ShouldBe("USD");

        // 2. Unconvertible "JPY" cookie (null FX) falls back to "USD" (never JPY at 1:1!)
        httpContext.Request.Headers.Cookie = $"{Constants.Cookies.Currency}=JPY; {Constants.Cookies.ShippingCountry}=US";
        var jpyCurrency = await contextService.GetCurrencyAsync();
        jpyCurrency.CurrencyCode.ShouldBe("USD");
        (await contextService.GetExchangeRateAsync()).ShouldBe(1.0m);
        (await contextService.ConvertToCustomerCurrencyAsync(100m)).ShouldBe(100m);

        // 3. GetEstimatedShipping(?countryCode=GB) while cookie country is US uses GB gross market + GB shipping tax config
        (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "United Kingdom Gross",
            Alias = "uk-gross",
            CurrencyCode = "USD",
            CountryCodes = ["GB"],
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsActive = true
        })).Success.ShouldBeTrue();

        var gbDisplayCtx = await contextService.GetDisplayContextForLocationAsync("GB", null);
        gbDisplayCtx.TaxCountryCode.ShouldBe("GB");
        gbDisplayCtx.DisplayPricesIncTax.ShouldBeTrue();
        gbDisplayCtx.CatalogPricesIncludeTax.ShouldBeTrue();
        gbDisplayCtx.ShippingPricesIncludeTax.ShouldBeTrue();
        gbDisplayCtx.IsShippingTaxable.ShouldBeTrue();
        gbDisplayCtx.ShippingTaxRate.ShouldBe(20m);

        var usDisplayCtx = await contextService.GetDisplayContextAsync();
        usDisplayCtx.TaxCountryCode.ShouldBe("US");
        usDisplayCtx.DisplayPricesIncTax.ShouldBeFalse();
        usDisplayCtx.IsShippingTaxable.ShouldBeFalse();
    }

    // =========================================================================
    // S03-08: StorefrontCatalogService Missing-FX Guard on Option Add-Ons & Selling Plans
    // =========================================================================

    [Fact]
    public async Task S03_08_StorefrontCatalogService_MissingFxRate_DoesNotEmitOneToOneForeignAddOnsOrFixedSellingPlans()
    {
        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productRoot = builder.CreateProductRoot("Katana Display Stand", taxGroup);
        productRoot.RootUrl = "katana-stand";
        productRoot.Status = ProductStatus.Active;
        var variant = builder.CreateProduct("Katana Stand Standard", productRoot, 100m);
        productRoot.ProductOptions =
        [
            new ProductOption
            {
                Id = Guid.NewGuid(),
                Name = "Engraving",
                Alias = "engraving",
                IsVariant = false,
                ProductOptionValues =
                [
                    new ProductOptionValue
                    {
                        Id = Guid.NewGuid(),
                        Name = "Gold Leaf Engraving",
                        PriceAdjustment = 10.00m // $10 USD store-currency add-on
                    }
                ]
            }
        ];
        await builder.SaveChangesAsync();

        var jpMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Japan",
            Alias = "jp",
            CurrencyCode = "JPY",
            CountryCodes = ["JP"],
            PricesIncludeTax = false,
            IsActive = true
        })).ResultObject!;

        var jpPriceList = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "JP Fixed JPY",
            CurrencyCode = "JPY",
            IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = jpMarket.Id }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(
            jpPriceList.Id,
            [new UpsertPriceListEntryDto { ProductId = variant.Id, CurrencyCode = "JPY", Price = 15_000m }]);

        _fixture.DbContext.ChangeTracker.Clear();

        var nullFxMock = new Mock<IExchangeRateCache>();
        nullFxMock
            .Setup(c => c.GetRateAsync("USD", "JPY", It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var pctPlanId = Guid.NewGuid();
        var fixedPlanId = Guid.NewGuid();
        var sellingPlanMock = new Mock<ISellingPlanService>();
        sellingPlanMock
            .Setup(s => s.GetForProductRootAsync(productRoot.Id, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductSellingPlansDto
            {
                ProductRootId = productRoot.Id,
                AllowOneTimePurchase = true,
                RequiresSellingPlan = false,
                AssignedGroups =
                [
                    new SellingPlanGroupDto
                    {
                        Id = Guid.NewGuid(),
                        Name = "Subscribe & Save",
                        AllowOneTimePurchase = true,
                        SellingPlans =
                        [
                            new SellingPlanDto
                            {
                                Id = pctPlanId,
                                Name = "Save 10%",
                                BillingInterval = BillingInterval.Monthly,
                                BillingIntervalCount = 1,
                                PricingAdjustmentType = SellingPlanDiscountType.Percentage,
                                PricingAdjustmentValue = 10m
                            },
                            new SellingPlanDto
                            {
                                Id = fixedPlanId,
                                Name = "Save $5",
                                BillingInterval = BillingInterval.Monthly,
                                BillingIntervalCount = 1,
                                PricingAdjustmentType = SellingPlanDiscountType.FixedAmount,
                                PricingAdjustmentValue = 5m
                            }
                        ]
                    }
                ]
            });

        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD", PricesIncludeTax = false, DisplayPricesIncTax = false }
            });

        var catalogService = new StorefrontCatalogService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IProductSearchService>(),
            currencyService,
            new SlugHelper(),
            storeSettingsService: settingsMock.Object,
            priceResolutionService: _fixture.GetService<IPriceResolutionService>(),
            taxService: _fixture.GetService<ITaxService>(),
            exchangeRateCache: nullFxMock.Object,
            marketService: marketService,
            sellingPlanService: sellingPlanMock.Object,
            logger: NullLogger<StorefrontCatalogService>.Instance);

        var detail = await catalogService.GetProductAsync(
            "katana-stand",
            culture: null,
            countryCode: "JP",
            currencyCode: "JPY");

        detail.ShouldNotBeNull();
        detail.CurrencyCode.ShouldBe("JPY");
        var detailVariant = detail.Variants.Single();
        detailVariant.Price.ShouldBe(15_000m);

        // Option add-on MUST NOT emit PriceAdjustment = 10 formatted as ¥10!
        var optionVal = detail.Options.Single().Values.Single();
        optionVal.PriceAdjustment.ShouldBe(0m);
        optionVal.IsPriceAdjustmentFxUnavailable.ShouldBeTrue();
        optionVal.PriceAdjustmentCurrencyCode.ShouldBe("USD");
        optionVal.StoreCurrencyPriceAdjustment.ShouldBe(10.00m);

        // Percentage selling plan (10% off ¥15,000 = ¥13,500) works accurately; fixed $5 plan is omitted instead of subtracting ¥5!
        detailVariant.SellingPlanPrices.Count.ShouldBe(1);
        detailVariant.SellingPlanPrices[0].SellingPlanId.ShouldBe(pctPlanId);
        detailVariant.SellingPlanPrices[0].RecurringUnitPrice.ShouldBe(13_500m);
    }
}
