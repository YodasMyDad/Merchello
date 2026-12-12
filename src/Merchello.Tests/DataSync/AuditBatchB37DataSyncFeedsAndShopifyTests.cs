using System.Net;
using System.Reflection;
using System.Text;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.DataSync;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Filters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class AuditBatchB37DataSyncFeedsAndShopifyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB37DataSyncFeedsAndShopifyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private DataSyncService CreateDataSyncService(
        IStoreContext? storeContext = null,
        IDataSyncArtifactService? artifactServiceOverride = null)
    {
        var csvEngine = new DataSyncCsvEngine();
        var efScope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var artifactService = artifactServiceOverride ?? _fixture.GetService<IDataSyncArtifactService>();
        var adapters = _fixture.GetService<IEnumerable<IImportSourceAdapter>>();
        var processors = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>();

        return new DataSyncService(
            efScope,
            artifactService,
            csvEngine,
            _fixture.GetService<IDataSyncValidator>(),
            adapters,
            processors,
            new DataSyncSessionFactory(),
            new DataSyncRunFactory(),
            new DataSyncMappingPresetFactory(),
            _fixture.GetService<IDataSyncQueueSignal>(),
            _fixture.GetService<IDataSyncProgressNotifier>(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            Options.Create(new DataSyncSettings()),
            Mock.Of<ILogger<DataSyncService>>(),
            storeContext: storeContext,
            multiStoreService: _fixture.GetService<IMerchelloMultiStoreService>());
    }

    [Fact]
    public async Task S02_12_DataSyncApiController_UpdateSession_RejectsUnauthorizedTargetEntityType()
    {
        var sessionId = Guid.NewGuid();
        var dataSyncMock = new Mock<IDataSyncService>();
        dataSyncMock.Setup(x => x.GetSessionAsync(sessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DataSyncSessionDto { Id = sessionId, EntityType = DataSyncEntityType.Products });

        var permMock = new Mock<IMerchelloCurrentUserPermissionService>();
        permMock.Setup(x => x.HasPermission(MerchelloPermissions.Catalog.Write)).Returns(true);
        permMock.Setup(x => x.HasPermission(MerchelloPermissions.Customers.Write)).Returns(false);

        var controller = new DataSyncApiController(
            dataSyncMock.Object,
            Mock.Of<IBackOfficeSecurityAccessor>(),
            permMock.Object);

        var res = await controller.UpdateSession(
            sessionId,
            new UpdateDataSyncSessionDto { EntityType = DataSyncEntityType.Customers });

        res.ShouldBeOfType<ForbidResult>();
        dataSyncMock.Verify(x => x.UpdateSessionAsync(It.IsAny<Guid>(), It.IsAny<UpdateDataSyncSessionDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S09_08_MappingPresets_AreStrictlyScopedPerStore_AndInventoryRevertPreservesStockFlags()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeContext = new StoreContext();
        var service = CreateDataSyncService(storeContext);

        // 1. Store A saves preset "Shopify Mapping"
        DataSyncMappingPresetDto presetA;
        using (storeContext.BeginScope(storeAId, "default", isDefaultStore: true))
        {
            var saveA = await service.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
            {
                Name = "Shopify Mapping",
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "shopify-csv",
                ColumnMappings = [new DataSyncColumnMappingDto { SourceHeader = "Title", TargetField = "Name" }]
            });
            saveA.Success.ShouldBeTrue();
            presetA = saveA.ResultObject!;
            presetA.Name.ShouldBe("Shopify Mapping");
        }

        // 2. Store B cannot see Store A's preset, cannot delete it, and can save its own same-named preset cleanly
        using (storeContext.BeginScope(storeBId, "store-b", isDefaultStore: false))
        {
            (await service.GetMappingPresetsAsync(DataSyncEntityType.Products)).ShouldBeEmpty();

            var crossDelete = await service.DeleteMappingPresetAsync(presetA.Id);
            crossDelete.Success.ShouldBeFalse();

            var saveB = await service.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
            {
                Name = "Shopify Mapping",
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "generic-csv",
                ColumnMappings = [new DataSyncColumnMappingDto { SourceHeader = "SKU", TargetField = "Sku" }]
            });
            saveB.Success.ShouldBeTrue();
            saveB.ResultObject!.Id.ShouldNotBe(presetA.Id);
            saveB.ResultObject.Name.ShouldBe("Shopify Mapping");

            var storeBList = await service.GetMappingPresetsAsync(DataSyncEntityType.Products);
            storeBList.ShouldHaveSingleItem().SourceAdapterAlias.ShouldBe("generic-csv");
        }

        // 3. Store A still has its untouched preset
        using (storeContext.BeginScope(storeAId, "default", isDefaultStore: true))
        {
            var storeAList = await service.GetMappingPresetsAsync(DataSyncEntityType.Products);
            storeAList.ShouldHaveSingleItem().SourceAdapterAlias.ShouldBe("shopify-csv");
        }

        // 4. Inventory revert preserves TrackStock=false, ReorderPoint, and ReorderQuantity, AND member customer is not hard-deleted
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods");
        var root = builder.CreateProductRoot("Widget", taxGroup, productType);
        var variant = builder.CreateProduct("Widget S", root, 10m);
        variant.Sku = "WID-S";
        builder.AddWarehouseToProductRoot(root, warehouse);
        var pw = new ProductWarehouse
        {
            ProductId = variant.Id,
            WarehouseId = warehouse.Id,
            Stock = 12,
            TrackStock = false,
            ReorderPoint = 7,
            ReorderQuantity = 25
        };
        variant.ProductWarehouses.Add(pw);

        var memberCustomer = builder.CreateCustomer("member@example.com");
        memberCustomer.MemberKey = Guid.NewGuid();
        var giftCardCustomer = builder.CreateCustomer("gc-owner@example.com");
        var giftCard = new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = "GC-PROTECT-1",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 50m,
            PurchasedByCustomerId = giftCardCustomer.Id,
            DateCreated = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow
        };
        _fixture.DbContext.GiftCards.Add(giftCard);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var run = new DataSyncRun
        {
            Id = Guid.NewGuid(),
            Direction = DataSyncDirection.Import,
            EntityType = DataSyncEntityType.Inventory,
            SourceAdapterAlias = "generic-csv",
            InputFileName = "inv.csv",
            Status = DataSyncRunStatus.Completed,
            CurrentStage = DataSyncStage.Verification,
            DateCreatedUtc = DateTime.UtcNow
        };

        var recordFactory = new DataSyncRunRecordFactory();
        var efScope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var seedScope = efScope.CreateScope())
        {
            await seedScope.ExecuteWithContextAsync(async db =>
            {
                db.DataSyncRuns.Add(run);
                db.DataSyncRunRecords.Add(recordFactory.Create(
                    run.Id,
                    "InventoryStock",
                    variant.Id,
                    DataSyncRecordAction.Updated,
                    $"stock:{root.Id:N}:{warehouse.Id:N}:12:0:7:25"));
                db.DataSyncRunRecords.Add(recordFactory.Create(run.Id, "Customer", memberCustomer.Id, DataSyncRecordAction.Created, memberCustomer.Email));
                db.DataSyncRunRecords.Add(recordFactory.Create(run.Id, "Customer", giftCardCustomer.Id, DataSyncRecordAction.Created, giftCardCustomer.Email));
                await db.SaveChangesAsync();
                return true;
            });
            seedScope.Complete();
        }

        var revertRes = await service.RevertRunAsync(run.Id);
        revertRes.Success.ShouldBeTrue();

        // Second revert attempt MUST be rejected
        var secondRevert = await service.RevertRunAsync(run.Id);
        secondRevert.Success.ShouldBeFalse();

        // Verify inventory fields restored verbatim and linked customers survived revert
        _fixture.DbContext.ChangeTracker.Clear();
        var restoredPw = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(x => x.ProductId == variant.Id && x.WarehouseId == warehouse.Id);
        restoredPw.Stock.ShouldBe(12);
        restoredPw.TrackStock.ShouldBeFalse();
        restoredPw.ReorderPoint.ShouldBe(7);
        restoredPw.ReorderQuantity.ShouldBe(25);

        (await _fixture.DbContext.Customers.AsNoTracking().AnyAsync(c => c.Id == memberCustomer.Id)).ShouldBeTrue();
        (await _fixture.DbContext.Customers.AsNoTracking().AnyAsync(c => c.Id == giftCardCustomer.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task S09_09_PublicFeeds_BlockUntrustedHostHeader_AvoidDuplicateRebuild_RateLimit_AndCacheGzip()
    {
        // 1. GooglePromotionFeedGenerator refuses untrusted Host: evil.example when WebsiteUrl is unset
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("evil.example");
        var httpAccessor = new HttpContextAccessor { HttpContext = httpContext };

        var promoGen = new GooglePromotionFeedGenerator(
            httpAccessor,
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { WebsiteUrl = null } }),
            Mock.Of<ILogger<GooglePromotionFeedGenerator>>());

        var promoFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "US Feed",
            Slug = "us-feed",
            CurrencyCode = "USD",
            CountryCode = "US"
        };
        var promoResult = await promoGen.GenerateAsync(promoFeed, new ProductFeedGenerationResult { Xml = "<rss/>" });
        promoResult.Xml.ShouldNotContain("evil.example");

        // 2. Failing public XML feed calls GetFeedFileAsync exactly ONCE (never 4x), enforces rate limiting, and caches .gz
        var feedServiceMock = new Mock<IProductFeedService>();
        feedServiceMock.Setup(x => x.GetFeedFileAsync("broken", Merchello.Core.Constants.ProductFeedFormats.Xml, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProductFeedFileResult?)null);

        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock.Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 120));

        var controller = new ProductFeedsPublicController(feedServiceMock.Object, rateLimiterMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var notFound = await controller.GetProductsFeed("broken", CancellationToken.None);
        notFound.ShouldBeOfType<NotFoundResult>();
        feedServiceMock.Verify(x => x.GetFeedFileAsync("broken", Merchello.Core.Constants.ProductFeedFormats.Xml, It.IsAny<CancellationToken>()), Times.Once);
        feedServiceMock.Verify(x => x.GetProductsXmlAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // 3. Cached .gz artifact is created and served via PhysicalFileResult
        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-b37-gz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var xmlPath = Path.Combine(tempDir, "feed.xml");
            await File.WriteAllTextAsync(xmlPath, "<rss><channel><item/></channel></rss>");
            feedServiceMock.Setup(x => x.GetFeedFileAsync("good", Merchello.Core.Constants.ProductFeedFormats.Xml, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProductFeedFileResult
                {
                    FilePath = xmlPath,
                    ContentType = "application/xml",
                    FileExtension = "xml",
                    FileName = "good.xml"
                });

            var gzRes = await controller.GetProductsFeedGzip("good", "xml", CancellationToken.None);
            var phys = gzRes.ShouldBeOfType<PhysicalFileResult>();
            phys.FileName.ShouldEndWith(".gz");
            File.Exists(phys.FileName).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }

        // 4. Rate limit rejection returns a plain-text 429 (ContentResult bypasses [Produces] negotiation) + Retry-After
        rateLimiterMock.Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.RateLimited(121, 120, TimeSpan.FromSeconds(30)));
        var limited = await controller.GetProductsFeed("broken", CancellationToken.None);
        var limitedContent = limited.ShouldBeOfType<ContentResult>();
        limitedContent.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        limitedContent.ContentType.ShouldNotBeNull().ShouldStartWith("text/plain");
        controller.Response.Headers.RetryAfter.ToString().ShouldBe("30");
    }

    [Fact]
    public async Task S09_10_ShopifyAdminApiSourceAdapter_PinsMyShopifyDomain_BoundsResponse_AndStopsStuckCursors()
    {
        // 1. Domain pinning
        Should.Throw<InvalidOperationException>(() => ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("attacker.example"));
        Should.Throw<InvalidOperationException>(() => ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("evil.com.myshopify.com"));
        ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("demo-shop").Host.ShouldBe("demo-shop.myshopify.com");
        ShopifyAdminApiSourceAdapter.BuildValidatedEndpoint("https://demo-shop.myshopify.com/admin").Host.ShouldBe("demo-shop.myshopify.com");

        // 2. Oversized response rejected without unbounded buffering
        var oversizedHandler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[16])
            };
            resp.Content.Headers.ContentLength = ShopifyAdminApiSourceAdapter.MaxGraphQlResponseBytes + 1;
            return resp;
        });

        var clientFactoryMock = new Mock<IHttpClientFactory>();
        clientFactoryMock.Setup(x => x.CreateClient(ShopifyAdminApiSourceAdapter.HttpClientName))
            .Returns(() => new HttpClient(oversizedHandler));

        var adapter = new ShopifyAdminApiSourceAdapter(clientFactoryMock.Object, Mock.Of<ILogger<ShopifyAdminApiSourceAdapter>>());
        await Should.ThrowAsync<InvalidOperationException>(() => adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "demo-shop.myshopify.com",
            AccessToken = "shpat_test",
            EntityType = DataSyncEntityType.Products
        }));

        // 3. Repeating cursor / empty page with hasNextPage=true terminates cleanly with InvalidOperationException
        var stuckHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":{"products":{"pageInfo":{"hasNextPage":true,"endCursor":"stuck-cursor"},"nodes":[]}}}""",
                Encoding.UTF8,
                "application/json")
        });
        clientFactoryMock.Setup(x => x.CreateClient(ShopifyAdminApiSourceAdapter.HttpClientName))
            .Returns(() => new HttpClient(stuckHandler));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => adapter.PullFromApiAsync(new ShopifyGraphQlPullRequestDto
        {
            StoreDomain = "demo-shop.myshopify.com",
            AccessToken = "shpat_test",
            EntityType = DataSyncEntityType.Products
        }));
        ex.Message.ShouldContain("empty page");
    }

    [Fact]
    public async Task S09_12_UploadSession_ChecksDetectedEntityRbacBeforePersisting_AndProductSyncHasSizeLimits()
    {
        // 1. ProductSyncApiController upload endpoints declare request size limits derived from ProductSync:MaxCsvBytes
        var validateMethod = typeof(ProductSyncApiController).GetMethod(nameof(ProductSyncApiController.ValidateImport))!;
        var startMethod = typeof(ProductSyncApiController).GetMethod(nameof(ProductSyncApiController.StartImport))!;
        var uploadLimits = validateMethod.GetCustomAttribute<ProductSyncUploadLimitsAttribute>().ShouldNotBeNull();
        startMethod.GetCustomAttribute<ProductSyncUploadLimitsAttribute>().ShouldNotBeNull();

        const int configuredMaxCsvBytes = 24 * 1024 * 1024;
        var limitsServices = new ServiceCollection();
        limitsServices.AddSingleton(Options.Create(new ProductSyncSettings { MaxCsvBytes = configuredMaxCsvBytes }));
        var limitsHttpContext = new DefaultHttpContext { RequestServices = limitsServices.BuildServiceProvider() };
        var bodySizeFeature = new Mock<IHttpMaxRequestBodySizeFeature>();
        bodySizeFeature.SetupGet(f => f.IsReadOnly).Returns(false);
        bodySizeFeature.SetupProperty(f => f.MaxRequestBodySize, 20_000_000L);
        limitsHttpContext.Features.Set(bodySizeFeature.Object);
        uploadLimits.OnResourceExecuting(new ResourceExecutingContext(
            new ActionContext(limitsHttpContext, new RouteData(), new ActionDescriptor()),
            [uploadLimits],
            new List<IValueProviderFactory>()));
        bodySizeFeature.Object.MaxRequestBodySize
            .ShouldBe(configuredMaxCsvBytes + ProductSyncUploadLimitsAttribute.MultipartOverheadBytes);
        limitsHttpContext.Features.Get<IFormFeature>().ShouldNotBeNull();

        // 2. Catalog.Write-only user uploading a Customers CSV with entityType=null gets 403, ZERO DB sessions, ZERO leftover files
        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-b37-upload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var artifactMock = new Mock<IDataSyncArtifactService>();
            string? savedPath = null;
            artifactMock.Setup(x => x.SaveSessionArtifactAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(async (string fileName, Stream content, int _, CancellationToken ct) =>
                {
                    savedPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}-{fileName}");
                    await using var fs = File.Create(savedPath);
                    await content.CopyToAsync(fs, ct);
                    return (fileName, savedPath, new FileInfo(savedPath).Length);
                });
            artifactMock.Setup(x => x.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, CancellationToken _) => File.Exists(path) ? File.OpenRead(path) : null);
            artifactMock.Setup(x => x.DeleteIfExistsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback((string? path, CancellationToken _) =>
                {
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path);
                })
                .Returns(Task.CompletedTask);

            var dataSyncService = CreateDataSyncService(artifactServiceOverride: artifactMock.Object);

            var permMock = new Mock<IMerchelloCurrentUserPermissionService>();
            permMock.Setup(x => x.HasAnyPermission(It.IsAny<string[]>())).Returns(true);
            permMock.Setup(x => x.HasPermission(MerchelloPermissions.Catalog.Write)).Returns(true);
            permMock.Setup(x => x.HasPermission(MerchelloPermissions.Customers.Write)).Returns(false);
            permMock.Setup(x => x.HasPermission(MerchelloPermissions.Orders.Write)).Returns(false);

            var controller = new DataSyncApiController(
                dataSyncService,
                Mock.Of<IBackOfficeSecurityAccessor>(),
                permMock.Object);

            const string customersCsv = "First Name,Last Name,Email,Accepts Email Marketing,Default Address Country Code\nJane,Doe,jane@example.com,yes,US\n";
            var bytes = Encoding.UTF8.GetBytes(customersCsv);
            await using var ms = new MemoryStream(bytes);
            IFormFile formFile = new FormFile(ms, 0, bytes.Length, "file", "customers.csv");

            var response = await controller.UploadSession(formFile, entityType: null);
            response.ShouldBeOfType<ForbidResult>();

            (await _fixture.DbContext.DataSyncSessions.AsNoTracking().CountAsync()).ShouldBe(0);
            savedPath.ShouldNotBeNull();
            File.Exists(savedPath!).ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
