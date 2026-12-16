using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Reviews.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Models;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets.Models;
using Merchello.Widgets.TagHelpers;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Reviews;

[Collection("Integration Tests")]
public class ReviewControllersAndWidgetsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ReviewControllersAndWidgetsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task MerchelloReviewSchemaViewComponent_EmitsValidJsonLdWhenReviewsExistAndEmptyWhenNone()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Classic Rashguard", taxGroup);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();
        var component = new MerchelloReviewSchemaViewComponent(reviewService)
        {
            ViewComponentContext = new ViewComponentContext
            {
                ViewContext = new Microsoft.AspNetCore.Mvc.Rendering.ViewContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            }
        };

        // 0 reviews -> empty model (no invalid zero-count AggregateRating JSON-LD!)
        var emptyResult = await component.InvokeAsync(productRoot.Id, "Classic Rashguard", "https://store.example/rashguard", "RG-01");
        var emptyView = emptyResult.ShouldBeOfType<ViewViewComponentResult>();
        var emptyModel = emptyView.ViewData!.Model.ShouldBeOfType<MerchelloReviewSchemaViewModel>();
        emptyModel.JsonLd.ShouldBeNull();

        // Add approved review -> emits valid Schema.org Product + AggregateRating + Review JSON-LD
        var submit = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Elena K.",
            AuthorEmail = "elena@example.com",
            Rating = 5,
            Title = "Great compression fit",
            Body = "Holds up after dozens of washes."
        });
        submit.Success.ShouldBeTrue();
        await reviewService.ModerateReviewAsync(new ModerateReviewParameters
        {
            ReviewId = submit.ResultObject!.Id,
            Status = ReviewStatus.Approved
        });

        var populatedResult = await component.InvokeAsync(productRoot.Id, "Classic Rashguard", "https://store.example/rashguard", "RG-01");
        var populatedView = populatedResult.ShouldBeOfType<ViewViewComponentResult>();
        var model = populatedView.ViewData!.Model.ShouldBeOfType<MerchelloReviewSchemaViewModel>();
        model.JsonLd.ShouldNotBeNullOrWhiteSpace();

        using var doc = JsonDocument.Parse(model.JsonLd!);
        var root = doc.RootElement;
        root.GetProperty("@context").GetString().ShouldBe("https://schema.org");
        root.GetProperty("@type").GetString().ShouldBe("Product");
        root.GetProperty("name").GetString().ShouldBe("Classic Rashguard");
        root.GetProperty("sku").GetString().ShouldBe("RG-01");
        root.GetProperty("aggregateRating").GetProperty("ratingValue").GetString().ShouldBe("5.00");
        root.GetProperty("aggregateRating").GetProperty("reviewCount").GetInt32().ShouldBe(1);
        root.GetProperty("review").GetArrayLength().ShouldBe(1);
        root.GetProperty("review")[0].GetProperty("author").GetProperty("name").GetString().ShouldBe("Elena K.");
    }

    [Fact]
    public async Task ReviewsAndReviewProvidersBackofficeControllers_ReturnExpectedDtosAndStatusCodes()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Tape Pack", taxGroup);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();
        var providerManager = _fixture.GetService<IReviewProviderManager>();

        var submitted = await reviewService.SubmitReviewAsync(new SubmitReviewParameters
        {
            ProductRootId = productRoot.Id,
            AuthorName = "Chris",
            AuthorEmail = "chris@example.com",
            Rating = 4,
            Body = "Sticky and strong."
        });
        submitted.Success.ShouldBeTrue();
        var reviewId = submitted.ResultObject!.Id;

        var backOfficeAccessor = new Mock<IBackOfficeSecurityAccessor>();
        var reviewsController = new ReviewsApiController(reviewService, backOfficeAccessor.Object);
        var page = await reviewsController.QueryReviews(new ReviewQueryDto(), CancellationToken.None);
        page.TotalItems.ShouldBe(1);

        var modRes = await reviewsController.ModerateReview(reviewId, new ModerateReviewDto { Status = ReviewStatus.Approved }, CancellationToken.None);
        var modOk = modRes.ShouldBeOfType<OkObjectResult>();
        modOk.Value.ShouldBeOfType<ReviewAdminDto>().Status.ShouldBe(ReviewStatus.Approved);

        var providersController = new ReviewProvidersApiController(providerManager);
        var providers = (await providersController.GetProviders(CancellationToken.None)).ToList();
        providers.Count.ShouldBeGreaterThanOrEqualTo(4);
        providers.Single(p => p.Alias == Constants.ReviewProviders.Aliases.Merchello).IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task ReviewSubmissionController_Unsubscribe_FallsBackToStoreWhenStoreNameIsEmpty()
    {
        var reviewService = _fixture.GetService<IReviewService>();
        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings
            {
                Store = new StoreSettings { Name = "   " }
            }
        };
        settingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);

        var controller = new ReviewSubmissionController(reviewService, settingsMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var getResult = await controller.Unsubscribe("invalid-token", CancellationToken.None);
        var getView = getResult.ShouldBeOfType<ViewResult>();
        var getVm = getView.Model.ShouldBeOfType<ReviewUnsubscribeViewModel>();
        getVm.StoreName.ShouldBe("Store");

        var postResult = await controller.ConfirmUnsubscribe("invalid-token", null, CancellationToken.None);
        var postView = postResult.ShouldBeOfType<ViewResult>();
        var postVm = postView.Model.ShouldBeOfType<ReviewUnsubscribeViewModel>();
        postVm.StoreName.ShouldBe("Store");
    }

    [Fact]
    public async Task StorefrontReviewsApiController_GetProductReviews_HonorsStoreDefaultSortOverrideAndStringSerialization()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Weighted Gi", taxGroup);
        await dataBuilder.SaveChangesAsync();

        var reviewFactory = _fixture.GetService<Core.Reviews.Factories.ReviewFactory>();
        var newestLow = reviewFactory.CreateReview(
            productRootId: productRoot.Id,
            authorName: "Newest One-Star",
            rating: 1,
            body: "Newest review with low rating.",
            status: ReviewStatus.Approved);
        newestLow.DateReviewedUtc = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
        newestLow.HelpfulYesCount = 0;

        var highestOlder = reviewFactory.CreateReview(
            productRootId: productRoot.Id,
            authorName: "Highest Five-Star",
            rating: 5,
            body: "Five stars all day.",
            status: ReviewStatus.Approved);
        highestOlder.DateReviewedUtc = new DateTime(2026, 6, 5, 12, 0, 0, DateTimeKind.Utc);
        highestOlder.HelpfulYesCount = 2;

        var mostHelpful = reviewFactory.CreateReview(
            productRootId: productRoot.Id,
            authorName: "Helpful Reviewer",
            rating: 4,
            body: "Detailed sizing notes.",
            status: ReviewStatus.Approved);
        mostHelpful.DateReviewedUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        mostHelpful.HelpfulYesCount = 25;

        _fixture.DbContext.ProductReviews.AddRange(newestLow, highestOlder, mostHelpful);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reviewService = _fixture.GetService<IReviewService>();
        var photoService = _fixture.GetService<IReviewPhotoService>();
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Reviews = new MerchelloStoreReviewsSettings
            {
                Enabled = true,
                DefaultSort = ReviewSortOrder.HighestRated
            }
        };
        var settingsMock = new Mock<IMerchelloStoreSettingsService>();
        settingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => runtime);

        var controller = new StorefrontReviewsApiController(
            reviewService,
            photoService,
            settingsMock.Object,
            Mock.Of<IRateLimiter>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // 1. Store default = HighestRated, no sortBy query -> highest rated first & SortBy serialized as string enum name
        var defaultResult = await controller.GetProductReviews(productRoot.Id, new StorefrontReviewQueryDto(), CancellationToken.None);
        var defaultPage = defaultResult.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProductReviewPageDto>();
        defaultPage.SortBy.ShouldBe(ReviewSortOrder.HighestRated);
        defaultPage.Items.Select(r => r.AuthorName).ToList().ShouldBe(["Highest Five-Star", "Helpful Reviewer", "Newest One-Star"]);

        var serialized = JsonSerializer.Serialize(defaultPage, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using (var doc = JsonDocument.Parse(serialized))
        {
            doc.RootElement.GetProperty("sortBy").ValueKind.ShouldBe(JsonValueKind.String);
            doc.RootElement.GetProperty("sortBy").GetString().ShouldBe("HighestRated");
        }

        // 2. Explicit sortBy = MostHelpful wins over store default HighestRated
        var overrideResult = await controller.GetProductReviews(
            productRoot.Id,
            new StorefrontReviewQueryDto { SortBy = ReviewSortOrder.MostHelpful },
            CancellationToken.None);
        var overridePage = overrideResult.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProductReviewPageDto>();
        overridePage.SortBy.ShouldBe(ReviewSortOrder.MostHelpful);
        overridePage.Items.First().AuthorName.ShouldBe("Helpful Reviewer");

        // 3. Out-of-range integer enum falls back to store default
        var invalidResult = await controller.GetProductReviews(
            productRoot.Id,
            new StorefrontReviewQueryDto { SortBy = (ReviewSortOrder)999 },
            CancellationToken.None);
        var invalidPage = invalidResult.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProductReviewPageDto>();
        invalidPage.SortBy.ShouldBe(ReviewSortOrder.HighestRated);
        invalidPage.Items.First().AuthorName.ShouldBe("Highest Five-Star");

        // 4. Store default = MostRecent, no sortBy query -> newest first
        runtime.Reviews.DefaultSort = ReviewSortOrder.MostRecent;
        var recentResult = await controller.GetProductReviews(productRoot.Id, new StorefrontReviewQueryDto(), CancellationToken.None);
        var recentPage = recentResult.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<ProductReviewPageDto>();
        recentPage.SortBy.ShouldBe(ReviewSortOrder.MostRecent);
        recentPage.Items.First().AuthorName.ShouldBe("Newest One-Star");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("MostHelpful", "MostHelpful")]
    [InlineData("mosthelpful", "MostHelpful")]
    [InlineData("  HIGHESTRATED ", "HighestRated")]
    [InlineData("LowestRated", "LowestRated")]
    [InlineData("MostRecent", "MostRecent")]
    [InlineData("1", null)]
    [InlineData("unknown-sort", null)]
    public void MerchelloProductReviewsViewComponent_NormalizesSortAttributeToCanonicalEnumNameOrNull(
        string? inputSort,
        string? expectedSort)
    {
        var component = new MerchelloProductReviewsViewComponent
        {
            ViewComponentContext = new ViewComponentContext
            {
                ViewContext = new ViewContext { HttpContext = new DefaultHttpContext() }
            }
        };

        var result = component.Invoke(Guid.NewGuid(), sort: inputSort);
        var view = result.ShouldBeOfType<ViewViewComponentResult>();
        var model = view.ViewData!.Model.ShouldBeOfType<MerchelloProductReviewsViewModel>();
        model.Sort.ShouldBe(expectedSort);
    }

    [Fact]
    public async Task MerchelloProductReviewsTagHelper_ForwardsSortAttributeToViewComponent()
    {
        object? capturedArgs = null;
        var viewComponentHelperMock = new Mock<IViewComponentHelper>();
        viewComponentHelperMock.As<IViewContextAware>();
        viewComponentHelperMock
            .Setup(h => h.InvokeAsync("MerchelloProductReviews", It.IsAny<object>()))
            .Callback<string, object?>((_, args) => capturedArgs = args)
            .ReturnsAsync(new HtmlString("<merchello-product-reviews></merchello-product-reviews>"));

        var productRootId = Guid.NewGuid();
        var tagHelper = new MerchelloProductReviewsTagHelper(viewComponentHelperMock.Object)
        {
            ProductRootId = productRootId,
            Sort = "MostHelpful",
            ViewContext = new ViewContext { HttpContext = new DefaultHttpContext() }
        };

        var context = new TagHelperContext(
            "merchello-product-reviews",
            new TagHelperAttributeList(),
            new Dictionary<object, object>(),
            "test");
        var output = new TagHelperOutput(
            "merchello-product-reviews",
            new TagHelperAttributeList(),
            (_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent()));

        await tagHelper.ProcessAsync(context, output);

        capturedArgs.ShouldNotBeNull();
        var sortProp = capturedArgs.GetType().GetProperty("sort");
        sortProp.ShouldNotBeNull();
        sortProp.GetValue(capturedArgs).ShouldBe("MostHelpful");
    }
}
