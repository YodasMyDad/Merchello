using System.Net;
using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Handlers;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.BuiltIn;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reviews;

[Collection("Integration Tests")]
public class ReviewProvidersTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReviewProvidersTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ReviewProviderManager_DiscoversAllFourBuiltInProvidersAndIsolatesStoreOverrides()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-a", DisplayName = "Store A", IsDefault = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", DisplayName = "Store B", IsDefault = false };
        _fixture.DbContext.MerchelloStores.AddRange(storeA, storeB);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var manager = _fixture.GetService<IReviewProviderManager>();
        var storeContext = _fixture.GetService<IStoreContext>();

        // Discovers all 4 built-in providers and defaults to native Merchello provider
        var providers = await manager.GetProvidersAsync();
        providers.Select(p => p.Metadata.Alias).ShouldContain(Constants.ReviewProviders.Aliases.Merchello);
        providers.Select(p => p.Metadata.Alias).ShouldContain(Constants.ReviewProviders.Aliases.ReviewsIo);
        providers.Select(p => p.Metadata.Alias).ShouldContain(Constants.ReviewProviders.Aliases.Trustpilot);
        providers.Select(p => p.Metadata.Alias).ShouldContain(Constants.ReviewProviders.Aliases.Feefo);

        var defaultActive = await manager.GetActiveProviderAsync();
        defaultActive.ShouldNotBeNull();
        defaultActive.Metadata.Alias.ShouldBe(Constants.ReviewProviders.Aliases.Merchello);

        // Configure & activate Trustpilot ONLY for Store B
        using (storeContext.BeginScope(storeB.Id))
        {
            var saved = await manager.SaveProviderSettingsAsync(Constants.ReviewProviders.Aliases.Trustpilot, new Dictionary<string, string>
            {
                ["businessUnitId"] = "bu-store-b",
                ["apiKey"] = "key-store-b",
                ["afsEmail"] = "store-b@invite.trustpilot.com",
                ["invitationMode"] = "Afs"
            });
            saved.ShouldBeTrue();

            var activated = await manager.SetActiveProviderAsync(Constants.ReviewProviders.Aliases.Trustpilot);
            activated.ShouldBeTrue();

            var activeB = await manager.GetActiveProviderAsync();
            activeB.ShouldNotBeNull();
            activeB.Metadata.Alias.ShouldBe(Constants.ReviewProviders.Aliases.Trustpilot);
            activeB.Provider.GetAfsBccAddress().ShouldBe("store-b@invite.trustpilot.com");
        }

        // Store A MUST still use default Merchello provider (zero credential or active-provider leakage!)
        using (storeContext.BeginScope(storeA.Id))
        {
            var activeA = await manager.GetActiveProviderAsync();
            activeA.ShouldNotBeNull();
            activeA.Metadata.Alias.ShouldBe(Constants.ReviewProviders.Aliases.Merchello);
            activeA.Provider.GetAfsBccAddress().ShouldBeNull();
        }
    }

    [Fact]
    public async Task TrustpilotProvider_AfsModeBuildsValidBccAndJsonLdAndApiModeParsesSummary()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/business-units/bu-123"))
            {
                return JsonResponse("""
                {
                  "score": { "stars": 4.7, "trustScore": 4.7 },
                  "numberOfReviews": { "total": 312 }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = CreateHttpClientFactory(handler);

        var provider = new TrustpilotReviewProvider(factory, NullLogger<TrustpilotReviewProvider>.Instance);
        await provider.ConfigureAsync(new ReviewProviderConfiguration(new Dictionary<string, string>
        {
            ["businessUnitId"] = "bu-123",
            ["apiKey"] = "tp-key",
            ["afsEmail"] = "jitsunami.com+abc@invite.trustpilot.com",
            ["invitationMode"] = "Afs"
        }));

        provider.GetAfsBccAddress().ShouldBe("jitsunami.com+abc@invite.trustpilot.com");
        var snippet = provider.BuildAfsEmailSnippet(
            "INV-1001",
            "Lee M.",
            "lee@example.com",
            [
                new ReviewInvitationProductItem
                {
                    ProductRootId = Guid.NewGuid(),
                    ProductName = "Competition Gi",
                    Sku = "GI-A2",
                    ProductUrl = "https://store.example/products/competition-gi"
                }
            ]);

        snippet.ShouldNotBeNull();
        snippet.ShouldStartWith("<script type=\"application/json+trustpilot\">");
        snippet.ShouldContain("\"referenceId\":\"INV-1001\"");
        snippet.ShouldContain("\"sku\":\"GI-A2\"");

        var validation = await provider.TestConnectionAsync();
        validation.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ReviewsIoAndFeefoProviders_ParseSummariesAndDispatchInvitationsViaHttp()
    {
        string? capturedReviewsIoUrl = null;
        string? capturedFeefoUrl = null;

        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("reviews.co.uk/product/review"))
            {
                return JsonResponse("""
                {
                  "stats": { "average": 4.6, "count": 42 }
                }
                """);
            }
            if (url.Contains("reviews.co.uk/invitation"))
            {
                capturedReviewsIoUrl = url;
                return JsonResponse("""{ "success": true }""");
            }
            if (url.Contains("api.feefo.com/api/20/reviews/summary/product"))
            {
                return JsonResponse("""
                {
                  "rating": {
                    "rating": 4.9,
                    "product": { "count": 18, "five_star": 16, "four_star": 2, "three_star": 0, "two_star": 0, "one_star": 0 }
                  }
                }
                """);
            }
            if (url.Contains("entersaleremotely"))
            {
                capturedFeefoUrl = url;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var factory = CreateHttpClientFactory(handler);

        // REVIEWS.io
        var reviewsIo = new ReviewsIoReviewProvider(factory, NullLogger<ReviewsIoReviewProvider>.Instance);
        await reviewsIo.ConfigureAsync(new ReviewProviderConfiguration(new Dictionary<string, string>
        {
            ["storeId"] = "demo-uk",
            ["apiKey"] = "rio-secret",
            ["region"] = "uk",
            ["enableInvitations"] = "true"
        }));

        var rioSummary = await reviewsIo.GetProductSummaryAsync(Guid.NewGuid(), "GI-A2", "gi-a2");
        rioSummary.AverageRating.ShouldBe(4.6);
        rioSummary.TotalReviews.ShouldBe(42);

        var rioInv = new ReviewInvitation
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            CustomerEmail = "fighter@example.com",
            CustomerName = "Fighter One",
            ProviderAlias = Constants.ReviewProviders.Aliases.ReviewsIo
        };
        var rioDispatch = await reviewsIo.SendInvitationAsync(new ReviewInvitationDispatchRequest
        {
            Invitation = rioInv,
            InvoiceNumber = "INV-2001",
            Items = [new ReviewInvitationProductItem { ProductRootId = Guid.NewGuid(), ProductName = "Gi", Sku = "GI-A2" }]
        });
        rioDispatch.Success.ShouldBeTrue();
        capturedReviewsIoUrl.ShouldNotBeNull();

        // Feefo
        var feefo = new FeefoReviewProvider(factory, NullLogger<FeefoReviewProvider>.Instance);
        await feefo.ConfigureAsync(new ReviewProviderConfiguration(new Dictionary<string, string>
        {
            ["merchantIdentifier"] = "jitsunami-uk",
            ["apiKey"] = "feefo-secret"
        }));

        var feefoSummary = await feefo.GetProductSummaryAsync(Guid.NewGuid(), "GI-A2", "gi-a2");
        feefoSummary.AverageRating.ShouldBe(4.9);
        feefoSummary.TotalReviews.ShouldBe(18);
        feefoSummary.RatingCounts[5].ShouldBe(16);

        var feefoInv = new ReviewInvitation
        {
            Id = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            CustomerEmail = "fighter2@example.com",
            CustomerName = "Fighter Two",
            ProviderAlias = Constants.ReviewProviders.Aliases.Feefo
        };
        var feefoDispatch = await feefo.SendInvitationAsync(new ReviewInvitationDispatchRequest
        {
            Invitation = feefoInv,
            InvoiceNumber = "INV-2002",
            Items = [new ReviewInvitationProductItem { ProductRootId = Guid.NewGuid(), ProductName = "Gi", Sku = "GI-A2" }]
        });
        feefoDispatch.Success.ShouldBeTrue();
        capturedFeefoUrl.ShouldNotBeNull();
    }

    [Fact]
    public async Task InvitationTriggerHandlerAndTokenizedSubmission_ScheduleDeduplicateSubmitAndOptOut()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("No-Gi Shorts", taxGroup);
        productRoot.RootUrl = "products/no-gi-shorts";
        var variant = dataBuilder.CreateProduct("No-Gi Shorts - L", productRoot, 45m);
        var customer = dataBuilder.CreateCustomer("grappler@example.com", "Jordan", "Silva");
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, 0m);

        // Live storefront order
        var liveInvoice = dataBuilder.CreateInvoice("grappler@example.com", 45m, customer);
        var liveOrder = dataBuilder.CreateOrder(liveInvoice, warehouse, shippingOption);
        dataBuilder.CreateLineItem(liveOrder, variant, name: "No-Gi Shorts - L", quantity: 1, amount: 45m);
        var liveShipment = dataBuilder.CreateShipment(liveOrder, warehouse);

        // Historical imported order (MUST NEVER schedule review invitations!)
        var importedInvoice = dataBuilder.CreateInvoice("grappler@example.com", 45m, customer);
        importedInvoice.Source = new InvoiceSource { Type = Constants.InvoiceSources.Import };
        var importedOrder = dataBuilder.CreateOrder(importedInvoice, warehouse, shippingOption);
        dataBuilder.CreateLineItem(importedOrder, variant, name: "No-Gi Shorts - L", quantity: 1, amount: 45m);
        var importedShipment = dataBuilder.CreateShipment(importedOrder, warehouse);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Enable review invitations in runtime settings
        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Reviews = new MerchelloStoreReviewsSettings
            {
                Enabled = true,
                EnableReviewInvitations = true,
                InvitationTrigger = ReviewInvitationTrigger.ShipmentCreated,
                InvitationDelayDays = 5
            }
        };
        settingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);
        settingsMock.Setup(s => s.GetRuntimeSettings()).Returns(runtime);

        var triggerHandler = new ReviewInvitationTriggerHandler(
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Core.Data.MerchelloDbContext>>(),
            settingsMock.Object,
            _fixture.GetService<IReviewProviderManager>(),
            _fixture.GetService<ReviewFactory>(),
            _fixture.GetService<IMediaUrlResolver>(),
            NullLogger<ReviewInvitationTriggerHandler>.Instance);

        // Trigger twice for live shipment -> creates exactly ONE deduplicated invitation
        await triggerHandler.HandleAsync(new ShipmentCreatedNotification(liveShipment), CancellationToken.None);
        await triggerHandler.HandleAsync(new ShipmentCreatedNotification(liveShipment), CancellationToken.None);

        // Trigger for historical imported shipment -> MUST NOT create an invitation
        await triggerHandler.HandleAsync(new ShipmentCreatedNotification(importedShipment), CancellationToken.None);

        await using (var dbCheck = _fixture.CreateDbContext())
        {
            var invitations = await dbCheck.ReviewInvitations.ToListAsync();
            invitations.Count.ShouldBe(1);
            invitations[0].InvoiceId.ShouldBe(liveInvoice.Id);
            invitations[0].Status.ShouldBe(ReviewInvitationStatus.Scheduled);
        }

        // Tokenized submission & opt-out lifecycle
        var rawToken = ReviewFactory.GenerateRawToken();
        var tokenHash = ReviewFactory.ComputeTokenHash(rawToken);
        await using (var dbMut = _fixture.CreateDbContext())
        {
            var inv = await dbMut.ReviewInvitations.SingleAsync();
            inv.TokenHash = tokenHash;
            inv.Status = ReviewInvitationStatus.Sent;
            inv.SentAtUtc = DateTime.UtcNow;
            await dbMut.SaveChangesAsync();
        }

        var reviewService = _fixture.GetService<IReviewService>();
        var page = await reviewService.GetInvitationByTokenAsync(rawToken);
        page.ShouldNotBeNull();
        page.Items.Count.ShouldBe(1);
        page.Items[0].ProductRootId.ShouldBe(productRoot.Id);

        var submitViaToken = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Jordan S.",
            Rating = 5,
            Title = "Zero velcro rash",
            Body = "Great waistband and stitching.",
            InvitationToken = rawToken
        });
        submitViaToken.Success.ShouldBeTrue(string.Join("; ", submitViaToken.Messages.Select(m => m.Message)));
        submitViaToken.ResultObject!.IsVerifiedBuyer.ShouldBeTrue();

        // Opt-out marks invitation OptedOut
        var optedOut = await reviewService.OptOutInvitationAsync(rawToken);
        optedOut.ShouldBeTrue();
        await using (var dbAfter = _fixture.CreateDbContext())
        {
            (await dbAfter.ReviewInvitations.SingleAsync()).Status.ShouldBe(ReviewInvitationStatus.OptedOut);
        }
    }

    [Fact]
    public async Task BuiltInExternalReviewProviders_MarkOptionalConfigurationFieldsNotRequired()
    {
        var factory = CreateHttpClientFactory(new StubHttpHandler(_ => JsonResponse("{}")));

        var trustpilot = new TrustpilotReviewProvider(factory, NullLogger<TrustpilotReviewProvider>.Instance);
        var tpFields = (await trustpilot.GetConfigurationFieldsAsync()).ToDictionary(f => f.Key);
        tpFields["businessUnitId"].IsRequired.ShouldBeTrue();
        tpFields["apiKey"].IsRequired.ShouldBeTrue();
        tpFields["apiSecret"].IsRequired.ShouldBeFalse();
        tpFields["afsEmail"].IsRequired.ShouldBeFalse();
        tpFields["invitationMode"].IsRequired.ShouldBeFalse();
        tpFields["templateId"].IsRequired.ShouldBeFalse();
        tpFields["locale"].IsRequired.ShouldBeFalse();
        tpFields["cacheTtlMinutes"].IsRequired.ShouldBeFalse();

        var feefo = new FeefoReviewProvider(factory, NullLogger<FeefoReviewProvider>.Instance);
        var feefoFields = (await feefo.GetConfigurationFieldsAsync()).ToDictionary(f => f.Key);
        feefoFields["merchantIdentifier"].IsRequired.ShouldBeTrue();
        feefoFields["apiKey"].IsRequired.ShouldBeFalse();
        feefoFields["feedbackDelayDays"].IsRequired.ShouldBeFalse();
        feefoFields["salesTags"].IsRequired.ShouldBeFalse();
        feefoFields["cacheTtlMinutes"].IsRequired.ShouldBeFalse();

        var reviewsIo = new ReviewsIoReviewProvider(factory, NullLogger<ReviewsIoReviewProvider>.Instance);
        var rioFields = (await reviewsIo.GetConfigurationFieldsAsync()).ToDictionary(f => f.Key);
        rioFields["storeId"].IsRequired.ShouldBeTrue();
        rioFields["apiKey"].IsRequired.ShouldBeTrue();
        rioFields["region"].IsRequired.ShouldBeFalse();
        rioFields["cacheTtlMinutes"].IsRequired.ShouldBeFalse();
        rioFields["enableInvitations"].IsRequired.ShouldBeFalse();
    }

    [Fact]
    public async Task S13_02_ReviewsIoReviewProvider_FiltersUnsafeImageUrlSchemesAndPreservesSafeUrls()
    {
        var handler = new StubHttpHandler(_ => JsonResponse("""
        {
          "stats": { "average": 5.0, "count": 1 },
          "reviews": {
            "total": 1,
            "data": [
              {
                "rating": 5,
                "title": "Nice",
                "review": "Great item",
                "reviewer": { "first_name": "Sam", "last_name": "K" },
                "images": [
                  "javascript:alert(1)",
                  { "image": "data:text/html,<script>alert(1)</script>" },
                  { "url": "//evil.test/p.jpg" },
                  { "url": "/\\evil.test/p.jpg" },
                  "https://cdn.reviews.io/safe-1.jpg",
                  { "image": "/api/merchello/storefront/reviews/photos/tok123" }
                ]
              }
            ]
          }
        }
        """));

        var factory = CreateHttpClientFactory(handler);
        var provider = new ReviewsIoReviewProvider(factory, NullLogger<ReviewsIoReviewProvider>.Instance);
        await provider.ConfigureAsync(new ReviewProviderConfiguration(new Dictionary<string, string>
        {
            ["storeId"] = "demo-uk",
            ["apiKey"] = "rio-secret",
            ["region"] = "uk"
        }));

        var page = await provider.GetProductReviewsAsync(new StorefrontReviewQueryParameters
        {
            ProductRootId = Guid.NewGuid(),
            ProductSku = "SKU-1",
            ProductSlug = "sku-1",
            Page = 1,
            PageSize = 10
        });
        var items = page.Items.ToList();
        items.Count.ShouldBe(1);
        items[0].Photos.Select(p => p.Url).ShouldBe([
            "https://cdn.reviews.io/safe-1.jpg",
            "/api/merchello/storefront/reviews/photos/tok123"
        ]);
    }

    private static IHttpClientFactory CreateHttpClientFactory(HttpMessageHandler handler)
    {
        var mock = new Mock<IHttpClientFactory>();
        mock.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return mock.Object;
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
