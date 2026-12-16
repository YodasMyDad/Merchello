using System.Net;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB38AccountSegmentsDiscountsTermsTests
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB38AccountSegmentsDiscountsTermsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // =========================================================================
    // S10-12: Apostrophe customer tag & multi-store / multi-currency segments
    // =========================================================================

    [Fact]
    public async Task S10_12_SegmentCriteriaEvaluator_ApostropheTag_MatchesInEvaluateQueryAndCount()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("kids@example.com", "Alex", "Rivera");
        customer.SetTags(["Children's", "VIP"]);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var evaluator = _fixture.GetService<ISegmentCriteriaEvaluator>();
        var criteria = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = "Tag",
                    Operator = SegmentCriteriaOperator.Contains,
                    Value = "Children's"
                }
            ]
        };

        var isMatch = await evaluator.EvaluateAsync(customer.Id, criteria);
        var page = await evaluator.QueryMatchingCustomersAsync(criteria, page: 1, pageSize: 10);
        var count = await evaluator.CountMatchingCustomersAsync(criteria);

        isMatch.ShouldBeTrue();
        page.TotalItems.ShouldBe(1);
        page.Items.ShouldContain(customer.Id);
        count.ShouldBe(1);
    }

    [Fact]
    public async Task S10_12_SegmentEvaluatorAndStatistics_MultiStoreAndMultiCurrency_IsolatesAndConvertsSpend()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var dataBuilder = _fixture.CreateDataBuilder();

        var customer = dataBuilder.CreateCustomer("tokyo@example.com", "Kenji", "Sato");
        var jpyInvoice = dataBuilder.CreateInvoice(
            customerEmail: customer.Email,
            total: 2000m,
            customer: customer);
        jpyInvoice.StoreId = storeBId;
        jpyInvoice.CurrencyCode = "JPY";
        jpyInvoice.StoreCurrencyCode = "JPY";
        jpyInvoice.TotalInStoreCurrency = 2000m;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(x => x.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.0067m); // 2000 JPY = $13.40 USD

        var settingsServiceMock = new Mock<IMerchelloStoreSettingsService>();
        settingsServiceMock
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "USD" }
            });

        var evaluator = new SegmentCriteriaEvaluator(
            scopeProvider,
            NullLogger<SegmentCriteriaEvaluator>.Instance,
            storeContext,
            fxCacheMock.Object,
            settingsServiceMock.Object);

        var segmentService = new CustomerSegmentService(
            scopeProvider,
            new CustomerSegmentFactory(),
            evaluator,
            Mock.Of<IMerchelloNotificationPublisher>(),
            NullLogger<CustomerSegmentService>.Instance,
            storeContext,
            fxCacheMock.Object,
            settingsServiceMock.Object);

        var vipCriteria = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = "TotalSpend",
                    Operator = SegmentCriteriaOperator.GreaterThanOrEqual,
                    Value = 1000m
                }
            ]
        };

        var smallSpendCriteria = new SegmentCriteriaSet
        {
            MatchMode = SegmentMatchMode.All,
            Criteria =
            [
                new SegmentCriteria
                {
                    Field = "TotalSpend",
                    Operator = SegmentCriteriaOperator.GreaterThanOrEqual,
                    Value = 10m
                }
            ]
        };

        // 1. Concrete Store A (USD) scope: Store B's JPY invoice must be excluded completely
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            (await evaluator.EvaluateAsync(customer.Id, vipCriteria)).ShouldBeFalse();
            (await evaluator.QueryMatchingCustomersAsync(vipCriteria, 1, 10)).TotalItems.ShouldBe(0);
            (await evaluator.CountMatchingCustomersAsync(vipCriteria)).ShouldBe(0);
        }

        // 2. All-Stores scope: 2000 JPY converts to $13.40 USD -> fails >= $1,000 VIP check, passes >= $10 check
        using (storeContext.BeginAllStoresScope())
        {
            (await evaluator.EvaluateAsync(customer.Id, vipCriteria)).ShouldBeFalse();
            (await evaluator.QueryMatchingCustomersAsync(vipCriteria, 1, 10)).TotalItems.ShouldBe(0);
            (await evaluator.CountMatchingCustomersAsync(vipCriteria)).ShouldBe(0);

            (await evaluator.EvaluateAsync(customer.Id, smallSpendCriteria)).ShouldBeTrue();
            (await evaluator.QueryMatchingCustomersAsync(smallSpendCriteria, 1, 10)).Items.ShouldContain(customer.Id);
            (await evaluator.CountMatchingCustomersAsync(smallSpendCriteria)).ShouldBe(1);
        }

        // 3. Segment statistics: manual segment with this member respects concrete store isolation and All-Stores FX conversion
        var createRes = await segmentService.CreateAsync(new CreateSegmentParameters
        {
            Name = "Global Members",
            SegmentType = CustomerSegmentType.Manual
        });
        createRes.Success.ShouldBeTrue();
        var segmentId = createRes.ResultObject!.Id;
        await segmentService.AddMembersAsync(new AddSegmentMembersParameters
        {
            SegmentId = segmentId,
            CustomerIds = [customer.Id]
        });

        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            var storeAStats = await segmentService.GetStatisticsAsync(segmentId);
            storeAStats.TotalMembers.ShouldBe(1);
            storeAStats.ActiveMembers.ShouldBe(0);
            storeAStats.TotalRevenue.ShouldBe(0m);
        }

        using (storeContext.BeginAllStoresScope())
        {
            var allStoresStats = await segmentService.GetStatisticsAsync(segmentId);
            allStoresStats.TotalMembers.ShouldBe(1);
            allStoresStats.ActiveMembers.ShouldBe(1);
            allStoresStats.TotalRevenue.ShouldBe(13.40m); // 2000 JPY * 0.0067, NOT raw 2000
        }
    }

    // =========================================================================
    // S10-14: Account Portal CSRF protection & strict ReturnUrl validation
    // =========================================================================

    [Fact]
    public async Task S10_14_CustomerAccountApiController_MutatingEndpoints_EnforceCsrfHeaderAndOriginValidation()
    {
        var customerId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var controller = CreateAuthenticatedAccountController(customerId, out _, out _);

        // 1. Missing X-Requested-With / X-Merchello-Csrf header -> 403 Forbidden
        SetAccountHttpContext(controller, scheme: "https", host: "shop.example.com", origin: "https://shop.example.com", csrfHeader: null);
        var missingHeaderResult = await controller.Reorder(orderId, CancellationToken.None);
        missingHeaderResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 2. Cross-origin Origin without CORS approval -> 403 Forbidden (even with X-Requested-With)
        SetAccountHttpContext(controller, scheme: "https", host: "shop.example.com", origin: "https://evil.example", csrfHeader: "fetch");
        var crossOriginResult = await controller.Reorder(orderId, CancellationToken.None);
        crossOriginResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 3. Sandboxed iframe Origin: null -> 403 Forbidden
        SetAccountHttpContext(controller, scheme: "https", host: "shop.example.com", origin: "null", csrfHeader: "fetch");
        var nullOriginResult = await controller.Reorder(orderId, CancellationToken.None);
        nullOriginResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 4. Cross-origin Referer when Origin absent -> 403 Forbidden
        SetAccountHttpContext(controller, scheme: "https", host: "shop.example.com", origin: null, csrfHeader: "fetch", referer: "https://evil.example/form");
        var crossRefererResult = await controller.Reorder(orderId, CancellationToken.None);
        crossRefererResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 5. Same-origin Origin + X-Requested-With -> 200 OK
        SetAccountHttpContext(controller, scheme: "https", host: "shop.example.com", origin: "https://shop.example.com", csrfHeader: "fetch");
        var validSameOrigin = await controller.Reorder(orderId, CancellationToken.None);
        validSameOrigin.ShouldBeOfType<OkObjectResult>();

        // 6. Headless Origin allowed (with credentials) by a registered CORS policy + X-Requested-With -> 200 OK.
        //    CorsMiddleware only writes Access-Control-Allow-Origin when the response starts, so the policy itself
        //    must be what grants trust (never a pre-set response header).
        using var corsServices = new ServiceCollection()
            .AddLogging()
            .AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins("https://storefront.example.com").AllowCredentials()))
            .BuildServiceProvider();
        var corsController = CreateAuthenticatedAccountController(
            customerId,
            out _,
            out _,
            corsServices.GetRequiredService<ICorsPolicyProvider>());
        SetAccountHttpContext(
            corsController,
            scheme: "https",
            host: "api.example.com",
            origin: "https://storefront.example.com",
            csrfHeader: "fetch");
        var validHeadlessCors = await corsController.Reorder(orderId, CancellationToken.None);
        validHeadlessCors.ShouldBeOfType<OkObjectResult>();
    }

    [Theory]
    [InlineData("https://shop.example.com:8443/evil", "https://shop.example.com/account")]
    [InlineData("http://shop.example.com/account", "https://shop.example.com/account")]
    [InlineData("https://phish@shop.example.com/account", "https://shop.example.com/account")]
    [InlineData("https://evil.example.com/account", "https://shop.example.com/account")]
    [InlineData("https://shop.example.com/account/billing", "https://shop.example.com/account/billing")]
    [InlineData("/account/subscriptions", "https://shop.example.com/account/subscriptions")]
    public async Task S10_14_CustomerAccountApiController_PortalReturnUrl_RejectsPortSchemeAndUserInfoBypass(
        string candidateReturnUrl,
        string expectedReturnUrl)
    {
        var customerId = Guid.NewGuid();
        var subscriptionId = Guid.NewGuid();
        var controller = CreateAuthenticatedAccountController(customerId, out _, out var subscriptionServiceMock);

        subscriptionServiceMock
            .Setup(s => s.GetByIdAsync(subscriptionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Subscription { Id = subscriptionId, CustomerId = customerId });

        string? capturedReturnUrl = null;
        subscriptionServiceMock
            .Setup(s => s.CreateCustomerPortalUrlAsync(subscriptionId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, CancellationToken>((_, returnUrl, _) => capturedReturnUrl = returnUrl)
            .ReturnsAsync(new CrudResult<string> { ResultObject = "https://billing.stripe.com/session/test" });

        SetAccountHttpContext(controller, scheme: "https", host: "shop.example.com", origin: "https://shop.example.com", csrfHeader: "fetch");

        var result = await controller.CreateSubscriptionPortalSession(
            subscriptionId,
            new CreatePortalSessionDto { ReturnUrl = candidateReturnUrl },
            CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>();
        capturedReturnUrl.ShouldBe(expectedReturnUrl);
    }

    // =========================================================================
    // S04-14: DiscountService SQL aggregation & multi-store scoping
    // =========================================================================

    [Fact]
    public async Task S04_14_DiscountService_GetPerformanceAndUsageSummary_AggregatesInSqlAndScopesByStore()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var dataBuilder = _fixture.CreateDataBuilder();
        var discountService = _fixture.GetService<IDiscountService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var customer1 = dataBuilder.CreateCustomer("c1@example.com", "Alice", "One");
        var customer2 = dataBuilder.CreateCustomer("c2@example.com", "Bob", "Two");

        var now = DateTime.UtcNow;
        var invA1 = dataBuilder.CreateInvoice(customer1.Email, 100m, customer1);
        invA1.StoreId = storeAId;
        invA1.TotalInStoreCurrency = 100m;
        invA1.DateCreated = now.AddDays(-5);

        var invA2 = dataBuilder.CreateInvoice(customer2.Email, 200m, customer2);
        invA2.StoreId = storeAId;
        invA2.TotalInStoreCurrency = 200m;
        invA2.DateCreated = now.AddDays(-2);

        var invADeleted = dataBuilder.CreateInvoice(customer1.Email, 500m, customer1);
        invADeleted.StoreId = storeAId;
        invADeleted.IsDeleted = true;
        invADeleted.DateCreated = now.AddDays(-1);

        var invB = dataBuilder.CreateInvoice(customer1.Email, 999m, customer1);
        invB.StoreId = storeBId;
        invB.TotalInStoreCurrency = 999m;
        invB.DateCreated = now.AddDays(-1);

        await dataBuilder.SaveChangesAsync();

        Discount discountA;
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            var resA = await discountService.CreateAsync(new CreateDiscountParameters
            {
                Name = "Store A 10% Off",
                Code = "STOREA10",
                Category = DiscountCategory.AmountOffOrder,
                Method = DiscountMethod.Code,
                ValueType = DiscountValueType.Percentage,
                Value = 10m,
                TotalUsageLimit = 10
            });
            resA.Success.ShouldBeTrue();
            discountA = resA.ResultObject!;
        }

        Discount discountB;
        using (storeContext.BeginScope(storeBId, "store-b", isDefaultStore: false))
        {
            var resB = await discountService.CreateAsync(new CreateDiscountParameters
            {
                Name = "Store B 50% Off",
                Code = "STOREB50",
                Category = DiscountCategory.AmountOffOrder,
                Method = DiscountMethod.Code,
                ValueType = DiscountValueType.Percentage,
                Value = 50m
            });
            resB.Success.ShouldBeTrue();
            discountB = resB.ResultObject!;
        }

        _fixture.DbContext.DiscountUsages.AddRange(
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discountA.Id, InvoiceId = invA1.Id, CustomerId = customer1.Id, Amount = 10m, DateCreated = invA1.DateCreated },
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discountA.Id, InvoiceId = invA2.Id, CustomerId = customer2.Id, Amount = 20m, DateCreated = invA2.DateCreated },
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discountA.Id, InvoiceId = invADeleted.Id, CustomerId = customer1.Id, Amount = 50m, DateCreated = invADeleted.DateCreated },
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discountA.Id, InvoiceId = invB.Id, CustomerId = customer1.Id, Amount = 99m, DateCreated = invB.DateCreated },
            new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discountB.Id, InvoiceId = invB.Id, CustomerId = customer1.Id, Amount = 500m, DateCreated = invB.DateCreated });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            var perf = await discountService.GetPerformanceAsync(new GetDiscountPerformanceParameters
            {
                DiscountId = discountA.Id,
                StartDate = now.AddDays(-10),
                EndDate = now.AddDays(1)
            });

            perf.ShouldNotBeNull();
            perf!.TotalUsageCount.ShouldBe(2);
            perf.UniqueCustomersCount.ShouldBe(2);
            perf.RemainingUses.ShouldBe(8);
            perf.TotalDiscountAmount.ShouldBe(30m);
            perf.AverageDiscountPerUse.ShouldBe(15m);
            perf.TotalOrderRevenue.ShouldBe(300m);
            perf.AverageOrderValue.ShouldBe(150m);
            perf.FirstUsed.ShouldBe(invA1.DateCreated);
            perf.LastUsed.ShouldBe(invA2.DateCreated);
            perf.UsageByDate.Count.ShouldBe(2);

            var summary = await discountService.GetUsageSummaryAsync(new DiscountReportParameters
            {
                StartDate = now.AddDays(-10),
                EndDate = now.AddDays(1)
            });

            summary.Count.ShouldBe(1);
            summary[0].DiscountId.ShouldBe(discountA.Id);
            summary[0].TotalUsageCount.ShouldBe(2);
            summary[0].UniqueCustomersCount.ShouldBe(2);
            summary[0].TotalDiscountAmount.ShouldBe(30m);
            summary[0].AverageDiscountPerUse.ShouldBe(15m);
            summary[0].FirstUsed.ShouldBe(invA1.DateCreated);
            summary[0].LastUsed.ShouldBe(invA2.DateCreated);
        }
    }

    // =========================================================================
    // S04-15: CheckoutApiController.GetTermsContent awaits RenderAsync
    // =========================================================================

    [Fact]
    public async Task S04_15_CheckoutApiController_GetTermsContent_CallsRenderAsyncNotSyncRender()
    {
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Policies = new MerchelloStorePoliciesSettings
                {
                    TermsContent = "{\"markup\":\"<p>Store Terms</p>\"}"
                }
            });

        var rendererMock = new Mock<IRichTextRenderer>();
#pragma warning disable CS0618
        rendererMock
            .Setup(r => r.Render(It.IsAny<string?>()))
            .Throws(new InvalidOperationException("Sync Render must not be invoked from async GetTermsContent."));
#pragma warning restore CS0618
        rendererMock
            .Setup(r => r.RenderAsync("{\"markup\":\"<p>Store Terms</p>\"}"))
            .ReturnsAsync(new HtmlEncodedString("<p>Store Terms</p>"));

        var controller = new CheckoutApiController(
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICheckoutValidator>(),
            Mock.Of<ICheckoutMemberService>(),
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IRateLimiter>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<ICheckoutDtoMapper>(),
            Mock.Of<ICurrencyConversionService>(),
            Mock.Of<ICurrencyService>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutApiController>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var actionResult = await controller.GetTermsContent(
            "terms",
            Mock.Of<IRazorViewEngine>(),
            Mock.Of<IModelMetadataProvider>(),
            Mock.Of<ITempDataDictionaryFactory>(),
            rendererMock.Object,
            CancellationToken.None);

        var ok = actionResult.ShouldBeOfType<OkObjectResult>();
        ok.Value.ShouldNotBeNull();
        ok.Value!.ToString()!.ShouldContain("<p>Store Terms</p>");
        rendererMock.Verify(r => r.RenderAsync("{\"markup\":\"<p>Store Terms</p>\"}"), Times.Once);
#pragma warning disable CS0618
        rendererMock.Verify(r => r.Render(It.IsAny<string?>()), Times.Never);
#pragma warning restore CS0618
    }

    [Fact]
    public void S04_03_SyncRichTextRenderWrappers_AreMarkedObsolete()
    {
        typeof(IRichTextRenderer)
            .GetMethod(nameof(IRichTextRenderer.Render))!
            .GetCustomAttributes(typeof(ObsoleteAttribute), inherit: false)
            .ShouldNotBeEmpty();

        typeof(Merchello.Extensions.RichTextExtensions)
            .GetMethod(nameof(Merchello.Extensions.RichTextExtensions.ToTipTapHtml))!
            .GetCustomAttributes(typeof(ObsoleteAttribute), inherit: false)
            .ShouldNotBeEmpty();
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static CustomerAccountApiController CreateAuthenticatedAccountController(
        Guid customerId,
        out Mock<ICustomerAccountService> accountServiceMock,
        out Mock<ISubscriptionService> subscriptionServiceMock,
        ICorsPolicyProvider? corsPolicyProvider = null)
    {
        var memberKey = Guid.NewGuid();
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock
            .Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser(1)
            {
                Key = memberKey,
                Email = "buyer@example.com",
                UserName = "buyer@example.com"
            });

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock
            .Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, MemberKey = memberKey, Email = "buyer@example.com" });

        accountServiceMock = new Mock<ICustomerAccountService>();
        accountServiceMock
            .Setup(a => a.ReorderAsync(customerId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerReorderResultDto { Success = true, AddedItemCount = 1 });

        subscriptionServiceMock = new Mock<ISubscriptionService>();

        return new CustomerAccountApiController(
            memberManagerMock.Object,
            customerServiceMock.Object,
            accountServiceMock.Object,
            Mock.Of<ICustomerAddressService>(),
            subscriptionService: subscriptionServiceMock.Object,
            corsPolicyProvider: corsPolicyProvider);
    }

    private static void SetAccountHttpContext(
        CustomerAccountApiController controller,
        string scheme,
        string host,
        string? origin,
        string? csrfHeader,
        string? referer = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
        httpContext.Request.Scheme = scheme;
        httpContext.Request.Host = new HostString(host);
        httpContext.Request.Method = HttpMethods.Post;

        if (origin != null)
        {
            httpContext.Request.Headers.Origin = origin;
        }

        if (csrfHeader != null)
        {
            httpContext.Request.Headers["X-Requested-With"] = csrfHeader;
        }

        if (referer != null)
        {
            httpContext.Request.Headers.Referer = referer;
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }
}
