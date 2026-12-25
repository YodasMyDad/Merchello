using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

[Collection("Integration Tests")]
public class Phase16OrderAttributionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Phase16OrderAttributionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private static (OrderAttributionService Service, DefaultHttpContext HttpContext, Mock<IHttpContextAccessor> Accessor)
        CreateAttributionService(
            IDataProtectionProvider? dataProtectionProvider = null,
            IStoreContext? storeContext = null,
            DefaultHttpContext? httpContext = null)
    {
        var context = httpContext ?? new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("shop.example.com");

        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(x => x.HttpContext).Returns(context);

        var service = new OrderAttributionService(
            accessor.Object,
            dataProtectionProvider ?? new EphemeralDataProtectionProvider(),
            Options.Create(new MerchelloSettings()),
            NullLogger<OrderAttributionService>.Instance,
            storeContext);

        return (service, context, accessor);
    }

    private static string? ExtractCookieValue(HttpResponse response, string cookieName)
    {
        foreach (var header in response.Headers.SetCookie)
        {
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            var firstPart = header.Split(';', 2)[0];
            var eqIndex = firstPart.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            var name = firstPart[..eqIndex].Trim();
            if (string.Equals(name, cookieName, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(firstPart[(eqIndex + 1)..]);
            }
        }

        return null;
    }

    private static DefaultHttpContext CreateFollowUpContext(string cookieName, string cookieValue, string path, string? query = null, string? referer = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("shop.example.com");
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(query))
        {
            context.Request.QueryString = new QueryString(query);
        }

        if (!string.IsNullOrEmpty(referer))
        {
            context.Request.Headers.Referer = referer;
        }

        context.Request.Headers.Cookie = $"{cookieName}={Uri.EscapeDataString(cookieValue)}";
        return context;
    }

    [Fact]
    public void CaptureFromHttpContext_CapturesUtmsClickIdExternalReferrerAndLandingPage()
    {
        var dp = new EphemeralDataProtectionProvider();
        var (service, ctx, _) = CreateAttributionService(dp);
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Path = "/products/merino-hoodie";
        ctx.Request.QueryString = new QueryString(
            "?utm_source=meta&utm_medium=paid_social&utm_campaign=winter_drop&utm_term=merino&utm_content=video_1&fbclid=fb.1.12345");
        ctx.Request.Headers.Referer = "https://l.instagram.com/redirect?secret=dropme#frag";

        var captured = service.CaptureFromHttpContext();
        captured.ShouldBeTrue();

        var current = service.GetCurrentAttribution();
        current.ShouldNotBeNull();
        current.UtmSource.ShouldBe("meta");
        current.UtmMedium.ShouldBe("paid_social");
        current.UtmCampaign.ShouldBe("winter_drop");
        current.UtmTerm.ShouldBe("merino");
        current.UtmContent.ShouldBe("video_1");
        current.ClickId.ShouldBe("fb.1.12345");
        // Query and fragment are stripped from Referer to prevent token leakage
        current.ReferringSite.ShouldBe("https://l.instagram.com/redirect");
        current.LandingPage.ShouldBe("/products/merino-hoodie");

        // Verify signed cookie round-trips in a subsequent request and preserves attribution on internal navigation
        var cookieVal = ExtractCookieValue(ctx.Response, Constants.Cookies.OrderAttribution);
        cookieVal.ShouldNotBeNullOrWhiteSpace();

        var followUpCtx = CreateFollowUpContext(
            Constants.Cookies.OrderAttribution,
            cookieVal,
            path: "/checkout",
            referer: "https://shop.example.com/products/merino-hoodie");
        var (followUpSvc, _, _) = CreateAttributionService(dp, httpContext: followUpCtx);

        // Internal navigation without UTMs must not overwrite existing attribution
        followUpSvc.CaptureFromHttpContext().ShouldBeFalse();
        var preserved = followUpSvc.GetCurrentAttribution();
        preserved.ShouldNotBeNull();
        preserved.UtmSource.ShouldBe("meta");
        preserved.UtmCampaign.ShouldBe("winter_drop");
        preserved.ClickId.ShouldBe("fb.1.12345");
        preserved.LandingPage.ShouldBe("/products/merino-hoodie");
    }

    [Theory]
    [InlineData("/ucp/checkout/CfDJ8secret")]
    [InlineData("/uk/ucp/checkout/CfDJ8secret")]
    public void CaptureFromHttpContext_LinkToAnAgentsCheckout_IsNotKept(string path)
    {
        var (service, ctx, _) = CreateAttributionService(new EphemeralDataProtectionProvider());
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString("?utm_source=assistant");

        service.CaptureFromHttpContext().ShouldBeTrue();

        service.GetCurrentAttribution()!.LandingPage.ShouldBeNull();
    }

    [Fact]
    public void CaptureFromHttpContext_LastNonDirectTouchReplacesPreviousCampaignWithoutLeakingOldClickId()
    {
        var dp = new EphemeralDataProtectionProvider();
        var (firstSvc, firstCtx, _) = CreateAttributionService(dp);
        firstCtx.Request.Method = HttpMethods.Get;
        firstCtx.Request.Path = "/products/tee";
        firstCtx.Request.QueryString = new QueryString("?utm_source=google&utm_medium=cpc&utm_campaign=search_q1&gclid=GCLID_OLD");
        firstCtx.Request.Headers.Referer = "https://www.google.com/";

        firstSvc.CaptureFromHttpContext().ShouldBeTrue();
        var cookie1 = ExtractCookieValue(firstCtx.Response, Constants.Cookies.OrderAttribution);
        cookie1.ShouldNotBeNullOrWhiteSpace();

        // Second campaign touch (email newsletter, no click ID) replaces Google campaign cleanly
        var secondCtx = CreateFollowUpContext(
            Constants.Cookies.OrderAttribution,
            cookie1,
            path: "/collections/sale",
            query: "?utm_source=klaviyo&utm_medium=email&utm_campaign=vip_flash");
        var (secondSvc, _, _) = CreateAttributionService(dp, httpContext: secondCtx);

        secondSvc.CaptureFromHttpContext().ShouldBeTrue();
        var updated = secondSvc.GetCurrentAttribution();
        updated.ShouldNotBeNull();
        updated.UtmSource.ShouldBe("klaviyo");
        updated.UtmMedium.ShouldBe("email");
        updated.UtmCampaign.ShouldBe("vip_flash");
        updated.ClickId.ShouldBeNull();
        updated.LandingPage.ShouldBe("/collections/sale");
    }

    [Fact]
    public void CaptureFromHttpContext_StorePartitioningIsolatesStoresAndHandlesTamperedCookies()
    {
        var dp = new EphemeralDataProtectionProvider();
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        var storeAContext = new StoreContext();
        storeAContext.SetStore(storeAId, "store-a", isDefaultStore: false, isMultiStoreActive: true);

        var storeBContext = new StoreContext();
        storeBContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true);

        var (svcA, ctxA, _) = CreateAttributionService(dp, storeAContext);
        ctxA.Request.Path = "/shop";
        ctxA.Request.QueryString = new QueryString("?utm_source=tiktok&ttclid=TT_123");
        svcA.CaptureFromHttpContext().ShouldBeTrue();

        var storeACookieName = $"{Constants.Cookies.OrderAttribution}_store-a";
        var cookieA = ExtractCookieValue(ctxA.Response, storeACookieName);
        cookieA.ShouldNotBeNullOrWhiteSpace();

        // Store B cannot read Store A's cookie even if renamed to Store B's cookie name
        var storeBCookieName = $"{Constants.Cookies.OrderAttribution}_store-b";
        var ctxB = CreateFollowUpContext(storeBCookieName, cookieA, "/shop");
        var (svcB, _, _) = CreateAttributionService(dp, storeBContext, ctxB);
        svcB.GetCurrentAttribution().ShouldBeNull();

        // Tampered garbage cookie returns null safely without throwing
        var tamperedCtx = CreateFollowUpContext(Constants.Cookies.OrderAttribution, "not-a-valid-protected-cookie", "/shop");
        var (tamperedSvc, _, _) = CreateAttributionService(dp, httpContext: tamperedCtx);
        tamperedSvc.GetCurrentAttribution().ShouldBeNull();
    }

    [Theory]
    [InlineData("POST", "/products/shoe", "?utm_source=google", null, false)]
    [InlineData("GET", "/umbraco/backoffice", "?utm_source=google", null, false)]
    [InlineData("GET", "/api/merchello/products", "?utm_source=google", null, false)]
    [InlineData("GET", "/App_Plugins/Merchello/js/app.js", "?utm_source=google", null, false)]
    [InlineData("GET", "/images/hero.webp", "?utm_source=google", null, false)]
    [InlineData("GET", "/media", "?utm_source=google", null, false)]
    [InlineData("GET", "/checkout/information", "?utm_source=google", null, false)]
    [InlineData("GET", "/account", "?utm_source=google", null, false)]
    [InlineData("GET", "/banners/summer.webp", "?utm_source=google", null, false)]
    [InlineData("GET", "/favicon.ico", "?utm_source=google", null, false)]
    [InlineData("GET", "/sitemap-products.xml", "?utm_source=google", null, false)]
    [InlineData("GET", "/uk/sitemap-products-2.xml", "?utm_source=google", null, false)]
    [InlineData("GET", "/media-stand", "?utm_source=google", null, true)]
    [InlineData("GET", "/merchello-mug", "?utm_source=google", null, true)]
    [InlineData("GET", "/umbraco-hoodie", "?utm_source=google", null, true)]
    [InlineData("GET", "/checkout-counter", "?utm_source=google", null, true)]
    [InlineData("GET", "/sitemap-products-poster", "?utm_source=google", null, true)]
    [InlineData("GET", "/products/shoe", "?utm_source=google", "image", false)]
    [InlineData("GET", "/products/shoe", "?utm_source=google", "document", true)]
    [InlineData("GET", "/products/shoe", "?utm_source=pinterest&epik=PIN_99", null, true)]
    public async Task OrderAttributionMiddleware_FiltersRequestsCorrectly(
        string method,
        string path,
        string query,
        string? secFetchDest,
        bool expectedCaptureCall)
    {
        var attributionMock = new Mock<IOrderAttributionService>();
        var services = new ServiceCollection();
        services.AddSingleton(attributionMock.Object);
        var provider = services.BuildServiceProvider();

        var nextCalled = false;
        var middleware = new OrderAttributionMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<OrderAttributionMiddleware>.Instance);

        var ctx = new DefaultHttpContext { RequestServices = provider };
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.QueryString = new QueryString(query);
        if (!string.IsNullOrEmpty(secFetchDest))
        {
            ctx.Request.Headers["Sec-Fetch-Dest"] = secFetchDest;
        }

        await middleware.InvokeAsync(ctx);

        nextCalled.ShouldBeTrue();
        attributionMock.Verify(
            x => x.CaptureFromHttpContext(),
            expectedCaptureCall ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task OrderAttributionMiddleware_PageWhoseAddressLooksLikeAFile_IsCaptured()
    {
        var attributionMock = new Mock<IOrderAttributionService>();
        var middleware = new OrderAttributionMiddleware(_ => Task.CompletedTask, NullLogger<OrderAttributionMiddleware>.Instance);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(attributionMock.Object).BuildServiceProvider()
        };
        context.Request.Method = "GET";
        context.Request.Path = "/products/logo.svg";
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "Product page"));

        await middleware.InvokeAsync(context);

        attributionMock.Verify(x => x.CaptureFromHttpContext(), Times.Once());
    }

    [Fact]
    public async Task Attribution_PropagatesFromCookieToBasketToInvoiceToOrderDetailDto()
    {
        var (attributionSvc, ctx, _) = CreateAttributionService();
        ctx.Request.Path = "/products/alpaca-scarf";
        ctx.Request.QueryString = new QueryString(
            "?utm_source=pinterest&utm_medium=paid_social&utm_campaign=scarf_launch&utm_term=alpaca&utm_content=pin_4&epik=dj0yJnA9MQ");
        ctx.Request.Headers.Referer = "https://www.pinterest.com/pin/123456/?trk=abc";
        attributionSvc.CaptureFromHttpContext().ShouldBeTrue();

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("attributed@example.test", "Maya", "Lin");
        var basket = builder.CreateBasket(customer.Id, "USD", "$");
        attributionSvc.ApplyToBasket(basket);

        basket.UtmSource.ShouldBe("pinterest");
        basket.UtmMedium.ShouldBe("paid_social");
        basket.UtmCampaign.ShouldBe("scarf_launch");
        basket.UtmTerm.ShouldBe("alpaca");
        basket.UtmContent.ShouldBe("pin_4");
        basket.ClickId.ShouldBe("dj0yJnA9MQ");
        basket.ReferringSite.ShouldBe("https://www.pinterest.com/pin/123456/");
        basket.LandingPage.ShouldBe("/products/alpaca-scarf");

        var invoiceFactory = _fixture.GetService<InvoiceFactory>();
        var invoice = invoiceFactory.CreateFromBasket(
            basket,
            invoiceNumber: "INV-P16-001",
            billingAddress: basket.BillingAddress,
            shippingAddress: basket.ShippingAddress,
            presentmentCurrency: "USD",
            storeCurrency: "USD",
            customerId: customer.Id);

        invoice.UtmSource.ShouldBe("pinterest");
        invoice.UtmMedium.ShouldBe("paid_social");
        invoice.UtmCampaign.ShouldBe("scarf_launch");
        invoice.UtmTerm.ShouldBe("alpaca");
        invoice.UtmContent.ShouldBe("pin_4");
        invoice.ClickId.ShouldBe("dj0yJnA9MQ");
        invoice.ReferringSite.ShouldBe("https://www.pinterest.com/pin/123456/");
        invoice.LandingPage.ShouldBe("/products/alpaca-scarf");

        _fixture.DbContext.Baskets.Add(basket);
        _fixture.DbContext.Invoices.Add(invoice);
        await builder.SaveChangesAsync();

        // Reload cleanly from SQLite to prove DB mapping & columns round-trip
        await using var verifyDb = _fixture.CreateDbContext();
        var persistedInvoice = await verifyDb.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)
            .Include(i => i.Payments)
            .SingleAsync(i => i.Id == invoice.Id);

        persistedInvoice.UtmSource.ShouldBe("pinterest");
        persistedInvoice.ClickId.ShouldBe("dj0yJnA9MQ");
        persistedInvoice.ReferringSite.ShouldBe("https://www.pinterest.com/pin/123456/");
        persistedInvoice.LandingPage.ShouldBe("/products/alpaca-scarf");

        var mapper = new OrdersDtoMapper(
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILocalityCatalog>(),
            _fixture.GetService<IFulfilmentService>(),
            _fixture.GetService<IWarehouseService>());

        var detailDto = await mapper.MapToDetailAsync(persistedInvoice, [], []);
        detailDto.UtmSource.ShouldBe("pinterest");
        detailDto.UtmMedium.ShouldBe("paid_social");
        detailDto.UtmCampaign.ShouldBe("scarf_launch");
        detailDto.UtmTerm.ShouldBe("alpaca");
        detailDto.UtmContent.ShouldBe("pin_4");
        detailDto.ClickId.ShouldBe("dj0yJnA9MQ");
        detailDto.ReferringSite.ShouldBe("https://www.pinterest.com/pin/123456/");
        detailDto.LandingPage.ShouldBe("/products/alpaca-scarf");
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacyNullAttributionBasketAndInvoice_WorkCleanly()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("legacy@example.test", "Legacy", "Buyer");
        var legacyBasket = builder.CreateBasket(customer.Id, "USD", "$");
        // Explicitly leave all 8 attribution fields null (simulating pre-Phase-16 database rows)
        legacyBasket.UtmSource.ShouldBeNull();
        legacyBasket.ClickId.ShouldBeNull();

        var invoiceFactory = _fixture.GetService<InvoiceFactory>();
        var legacyInvoice = invoiceFactory.CreateFromBasket(
            legacyBasket,
            invoiceNumber: "INV-LEGACY-001",
            billingAddress: legacyBasket.BillingAddress,
            shippingAddress: legacyBasket.ShippingAddress,
            presentmentCurrency: "USD",
            storeCurrency: "USD",
            customerId: customer.Id);
        legacyInvoice.DateCreated = new DateTime(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);
        legacyInvoice.SubTotal = 80m;
        legacyInvoice.AdjustedSubTotal = 80m;
        legacyInvoice.Total = 80m;

        _fixture.DbContext.Baskets.Add(legacyBasket);
        _fixture.DbContext.Invoices.Add(legacyInvoice);
        await builder.SaveChangesAsync();

        var mapper = new OrdersDtoMapper(
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILocalityCatalog>(),
            _fixture.GetService<IFulfilmentService>(),
            _fixture.GetService<IWarehouseService>());

        var detailDto = await mapper.MapToDetailAsync(legacyInvoice, [], []);
        detailDto.UtmSource.ShouldBeNull();
        detailDto.UtmMedium.ShouldBeNull();
        detailDto.UtmCampaign.ShouldBeNull();
        detailDto.ClickId.ShouldBeNull();
        detailDto.ReferringSite.ShouldBeNull();
        detailDto.LandingPage.ShouldBeNull();

        var reportingSvc = CreateFinancialReportingService();
        var bySource = await reportingSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            EndDate = new DateTime(2026, 9, 30, 0, 0, 0, DateTimeKind.Utc),
            Dimension = SalesDimension.UtmSource
        });

        bySource.Items.Count.ShouldBe(1);
        bySource.Items[0].Label.ShouldBe("Direct / Unattributed");
        bySource.Items[0].NetSales.ShouldBe(80m);
    }

    [Fact]
    public async Task CustomerPrivacyService_ExportsAttributionInDsar_AndScrubsPiiOnErasure()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Privacy WH");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, 5m);
        var customer = builder.CreateCustomer("privacy-utm@example.test", "Jordan", "Miles");

        var invoice = builder.CreateInvoice(customer.Email, 120m, customer);
        invoice.UtmSource = "meta";
        invoice.UtmMedium = "paid_social";
        invoice.UtmCampaign = "spring_sale";
        invoice.UtmTerm = "jordan miles"; // Contains customer PII name
        invoice.UtmContent = "privacy-utm@example.test"; // Contains customer PII email
        invoice.ClickId = "fbclid_secret_user_token";
        invoice.ReferringSite = "https://l.facebook.com/personal-link";
        invoice.LandingPage = "/invite/privacy-utm";

        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);

        var basket = builder.CreateBasket(customer.Id, "USD", "$");
        basket.UtmSource = "tiktok";
        basket.UtmCampaign = "retargeting";
        basket.ClickId = "ttclid_999";
        basket.ReferringSite = "https://www.tiktok.com/";
        basket.LandingPage = "/shop";
        _fixture.DbContext.Baskets.Add(basket);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var privacyService = _fixture.GetService<ICustomerPrivacyService>();

        // 1. DSAR Export contains attribution on both Invoices and Baskets
        var export = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = customer.Id
        });
        export.Success.ShouldBeTrue();
        var dsarInv = export.ResultObject!.InvoicesAndOrders.Single(i => i.Id == invoice.Id);
        dsarInv.UtmSource.ShouldBe("meta");
        dsarInv.UtmCampaign.ShouldBe("spring_sale");
        dsarInv.ClickId.ShouldBe("fbclid_secret_user_token");
        dsarInv.ReferringSite.ShouldBe("https://l.facebook.com/personal-link");
        dsarInv.LandingPage.ShouldBe("/invite/privacy-utm");

        var dsarBasket = export.ResultObject.BasketsAndAbandonedCheckouts.ActiveBaskets.Single(b => b.Id == basket.Id);
        dsarBasket.UtmSource.ShouldBe("tiktok");
        dsarBasket.ClickId.ShouldBe("ttclid_999");

        // 2. GDPR Erasure nulls ClickId/ReferringSite/LandingPage, redacts PII in UTM fields,
        //    and preserves clean aggregate campaign fields for financial attribution reports.
        var erase = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ActorUserEmail = "dpo@example.test",
            Reason = "GDPR Erasure Request",
            AllowEraseWithOpenOrders = true
        });
        erase.Success.ShouldBeTrue();

        await using var verifyDb = _fixture.CreateDbContext();
        var erasedInvoice = await verifyDb.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        erasedInvoice.ClickId.ShouldBeNull();
        erasedInvoice.ReferringSite.ShouldBeNull();
        erasedInvoice.LandingPage.ShouldBeNull();
        erasedInvoice.UtmTerm.ShouldBeNull();
        erasedInvoice.UtmContent.ShouldBeNull();
        erasedInvoice.UtmSource.ShouldBe("meta");
        erasedInvoice.UtmMedium.ShouldBe("paid_social");
        erasedInvoice.UtmCampaign.ShouldBe("spring_sale");

        var remainingBaskets = await verifyDb.Baskets.AsNoTracking().Where(b => b.CustomerId == customer.Id).ToListAsync();
        remainingBaskets.ShouldBeEmpty();
    }

    [Fact]
    public async Task FinancialReportingAndExport_AggregatesAllFourAttributionDimensions_IncludingRefundsAndNulls()
    {
        var day = new DateTime(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);
        var builder = _fixture.CreateDataBuilder();

        // 1. Meta paid_social -> black_friday campaign ($200)
        var inv1 = builder.CreateInvoice("buyer1@example.test", 200m);
        inv1.CurrencyCode = "USD";
        inv1.StoreCurrencyCode = "USD";
        inv1.SubTotal = 200m;
        inv1.AdjustedSubTotal = 200m;
        inv1.Tax = 0m;
        inv1.TaxInStoreCurrency = 0m;
        inv1.Total = 200m;
        inv1.DateCreated = day;
        inv1.UtmSource = "meta";
        inv1.UtmMedium = "paid_social";
        inv1.UtmCampaign = "black_friday";
        inv1.ReferringSite = "https://www.instagram.com/shop";

        // 2. Google cpc -> same black_friday campaign ($150) — tests multi-channel campaign aggregation
        var inv2 = builder.CreateInvoice("buyer2@example.test", 150m);
        inv2.CurrencyCode = "USD";
        inv2.StoreCurrencyCode = "USD";
        inv2.SubTotal = 150m;
        inv2.AdjustedSubTotal = 150m;
        inv2.Tax = 0m;
        inv2.TaxInStoreCurrency = 0m;
        inv2.Total = 150m;
        inv2.DateCreated = day.AddHours(2);
        inv2.UtmSource = "google";
        inv2.UtmMedium = "cpc";
        inv2.UtmCampaign = "black_friday";
        inv2.ReferringSite = "https://www.google.com/search";

        // 3. Direct / unattributed legacy order ($50)
        var inv3 = builder.CreateInvoice("buyer3@example.test", 50m);
        inv3.CurrencyCode = "USD";
        inv3.StoreCurrencyCode = "USD";
        inv3.SubTotal = 50m;
        inv3.AdjustedSubTotal = 50m;
        inv3.Tax = 0m;
        inv3.TaxInStoreCurrency = 0m;
        inv3.Total = 50m;
        inv3.DateCreated = day.AddHours(3);

        // Refund $30 on Meta order inside the same period
        _fixture.DbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = inv1.Id,
            Amount = -30m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = -30m,
            PaymentType = PaymentType.PartialRefund,
            PaymentSuccess = true,
            PaymentProviderAlias = "manual",
            DateCreated = day.AddHours(4)
        });

        await builder.SaveChangesAsync();

        var reportingSvc = CreateFinancialReportingService();
        var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 10, 31, 0, 0, 0, DateTimeKind.Utc);

        // Source / Medium
        var sourceMedium = await reportingSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = start,
            EndDate = end,
            Dimension = SalesDimension.UtmSourceMedium
        });
        sourceMedium.Items.Count.ShouldBe(3);
        var metaRow = sourceMedium.Items.Single(r => r.Label == "meta / paid_social");
        metaRow.GrossSales.ShouldBe(200m);
        metaRow.Returns.ShouldBe(30m);
        metaRow.NetSales.ShouldBe(170m);
        sourceMedium.Items.Single(r => r.Label == "google / cpc").NetSales.ShouldBe(150m);
        sourceMedium.Items.Single(r => r.Label == "Direct / None").NetSales.ShouldBe(50m);

        // Campaign aggregates both meta and google under black_friday
        var campaign = await reportingSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = start,
            EndDate = end,
            Dimension = SalesDimension.UtmCampaign
        });
        campaign.Items.Count.ShouldBe(2);
        var bfRow = campaign.Items.Single(r => r.Label == "black_friday");
        bfRow.OrderCount.ShouldBe(2);
        bfRow.NetSales.ShouldBe(320m);
        bfRow.SecondaryLabel.ShouldBeNull();
        campaign.Items.Single(r => r.Label == "Direct / No Campaign").NetSales.ShouldBe(50m);

        // Referrer normalizes host and strips www.
        var referrer = await reportingSvc.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = start,
            EndDate = end,
            Dimension = SalesDimension.Referrer
        });
        referrer.Items.Single(r => r.Label == "instagram.com").NetSales.ShouldBe(170m);
        referrer.Items.Single(r => r.Label == "google.com").NetSales.ShouldBe(150m);
        referrer.Items.Single(r => r.Label == "Direct / None").NetSales.ShouldBe(50m);

        // CSV Export includes readable column header and rows
        var exportSvc = new ReportExportService(new Mock<IReportingService>().Object, reportingSvc);
        using var csvStream = new MemoryStream();
        await exportSvc.WriteExportAsync(
            new ReportExportParameters
            {
                ReportType = ReportExportType.SalesByDimension,
                Format = ReportExportFormat.Csv,
                StartDate = start,
                EndDate = end,
                Dimension = SalesDimension.UtmSourceMedium
            },
            csvStream);
        var csvText = Encoding.UTF8.GetString(csvStream.ToArray());
        csvText.ShouldContain("Source / Medium");
        csvText.ShouldContain("meta / paid_social");
        csvText.ShouldContain("google / cpc");

        // XLSX Export generates valid workbook bytes
        using var xlsxStream = new MemoryStream();
        await exportSvc.WriteExportAsync(
            new ReportExportParameters
            {
                ReportType = ReportExportType.SalesByDimension,
                Format = ReportExportFormat.Xlsx,
                StartDate = start,
                EndDate = end,
                Dimension = SalesDimension.UtmCampaign
            },
            xlsxStream);
        var xlsxBytes = xlsxStream.ToArray();
        xlsxBytes.Length.ShouldBeGreaterThan(200);
        // ZIP/XLSX magic header "PK"
        xlsxBytes[0].ShouldBe((byte)'P');
        xlsxBytes[1].ShouldBe((byte)'K');
    }

    private FinancialReportingService CreateFinancialReportingService() =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            storeSettingsService: null,
            storeContext: null);
}
