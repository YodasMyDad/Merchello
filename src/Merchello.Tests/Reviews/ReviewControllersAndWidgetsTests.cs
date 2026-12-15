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
using Merchello.Models;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets.Models;
using Merchello.Widgets.ViewComponents;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewComponents;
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
}
