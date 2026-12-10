using System.Security.Claims;
using System.Text;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.ProductSync.Dtos;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class AuditBatchB13DataSyncAndProductSyncTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB13DataSyncAndProductSyncTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S02_03_XB_07_DataSync_OrderImportStampsStoreId_AndIsolatesRunsAndExports()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        defaultStore.ShouldNotBeNull();
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b",
            DisplayName = "Store B"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        await builder.SaveChangesAsync();

        const string ordersCsv =
            "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Currency,Subtotal,Shipping,Taxes,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n" +
            "B-ORD-1001,storeb-buyer@example.com,2026-01-10T10:00:00Z,paid,2026-01-10T10:01:00Z,unfulfilled,USD,50.00,0.00,0.00,50.00,1,Store B Tee,50.00,SKU-B1,Jane B,1 High St,London,GB,SW1A 1AA\n";

        // All-Stores scope must reject writes cleanly
        using (storeContext.BeginAllStoresScope())
        {
            await using var allStoresStream = new MemoryStream(Encoding.UTF8.GetBytes(ordersCsv));
            var blockedSession = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
            {
                Content = allStoresStream,
                FileName = "orders.csv",
                EntityType = DataSyncEntityType.Orders
            });
            blockedSession.Success.ShouldBeFalse();

            var blockedExport = await dataSyncService.StartExportAsync(
                new StartDataSyncExportDto { EntityType = DataSyncEntityType.Orders },
                "admin",
                "Admin");
            blockedExport.Success.ShouldBeFalse();
        }

        // Import Orders under Store B
        DataSyncRunDto storeBImportRun;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ordersCsv));
            var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
            {
                Content = stream,
                FileName = "store-b-orders.csv",
                EntityType = DataSyncEntityType.Orders,
                RequestedByUserId = "u-b",
                RequestedByUserName = "User B"
            });
            sessionRes.Success.ShouldBeTrue(string.Join("; ", sessionRes.Messages.Select(m => m.Message)));
            sessionRes.ResultObject!.StoreId.ShouldBe(storeB.Id);

            var commitRes = await dataSyncService.CommitSessionAsync(sessionRes.ResultObject.Id, "u-b", "User B");
            commitRes.Success.ShouldBeTrue(string.Join("; ", commitRes.Messages.Select(m => m.Message)));
            commitRes.ResultObject!.StoreId.ShouldBe(storeB.Id);
            storeBImportRun = commitRes.ResultObject;
        }

        // Process worker outside Store B scope (default ambient scope) -> must enter run.StoreId (Store B)!
        var processed = await dataSyncService.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var importedInvoice = await _fixture.DbContext.Invoices.AsNoTracking()
            .SingleAsync(i => i.InvoiceNumber == "B-ORD-1001");
        importedInvoice.StoreId.ShouldBe(storeB.Id);

        // Under Default Store (Store A): cannot see Store B's run, and Orders export must NOT include B-ORD-1001
        using (storeContext.BeginScope(defaultStore!.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var crossStoreRun = await dataSyncService.GetRunAsync(storeBImportRun.Id);
            crossStoreRun.ShouldBeNull();

            var runsPage = await dataSyncService.GetRunsAsync(new DataSyncRunQueryParameters());
            runsPage.Items.ShouldNotContain(r => r.Id == storeBImportRun.Id);

            var exportStart = await dataSyncService.StartExportAsync(
                new StartDataSyncExportDto { EntityType = DataSyncEntityType.Orders },
                "u-a",
                "User A");
            exportStart.Success.ShouldBeTrue();
            var exportRunId = exportStart.ResultObject!.Id;

            (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

            var artifact = await dataSyncService.OpenRunArtifactAsync(exportRunId, "export");
            artifact.ShouldNotBeNull();
            using var reader = new StreamReader(artifact.Value.Stream, Encoding.UTF8);
            var csvContent = await reader.ReadToEndAsync();
            csvContent.ShouldNotContain("B-ORD-1001");
            csvContent.ShouldNotContain("storeb-buyer@example.com");
        }
    }

    [Fact]
    public async Task S02_03_MerchelloDataSyncHub_SubscribeRun_EnforcesHasStoreAccess()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var storeA = new MerchelloStore { Id = storeAId, StoreKey = "store-a", DisplayName = "Store A", IsDefault = true };
        var storeB = new MerchelloStore { Id = storeBId, StoreKey = "store-b", DisplayName = "Store B", IsDefault = false };

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        var user = userMock.Object;

        var dataSyncMock = new Mock<IDataSyncService>();
        dataSyncMock.Setup(s => s.GetRunAsync(runId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DataSyncRunDto
            {
                Id = runId,
                StoreId = storeBId,
                EntityType = DataSyncEntityType.Orders
            });

        var authHelperMock = new Mock<IAuthorizationHelper>();
        IUser? outUser = user;
        authHelperMock.Setup(a => a.TryGetUmbracoUser(It.IsAny<ClaimsPrincipal>(), out outUser)).Returns(true);

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetAllStoresAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync([storeA, storeB]);

        var permMock = new Mock<IMerchelloPermissionEvaluator>();
        permMock.Setup(p => p.IsAdministrator(user)).Returns(false);
        permMock.Setup(p => p.HasPermission(user, MerchelloPermissions.Orders.Read)).Returns(true);
        permMock.Setup(p => p.HasStoreAccess(user, storeA)).Returns(true);
        permMock.Setup(p => p.HasStoreAccess(user, storeB)).Returns(false);

        var groupsMock = new Mock<IGroupManager>();
        var ctxMock = new Mock<HubCallerContext>();
        ctxMock.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity("BackOffice")));
        ctxMock.SetupGet(c => c.ConnectionId).Returns("conn-1");
        ctxMock.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var hub = new MerchelloDataSyncHub(
            dataSyncMock.Object,
            authHelperMock.Object,
            permMock.Object,
            multiStoreMock.Object,
            _fixture.GetService<IStoreContext>())
        {
            Context = ctxMock.Object,
            Groups = groupsMock.Object
        };

        // Store-A-only user must be rejected from Store B run
        await Should.ThrowAsync<HubException>(() => hub.SubscribeRun(runId.ToString()));
        groupsMock.Verify(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Granting Store B access allows subscribing
        permMock.Setup(p => p.HasStoreAccess(user, storeB)).Returns(true);
        await hub.SubscribeRun(runId.ToString());
        groupsMock.Verify(
            g => g.AddToGroupAsync("conn-1", MerchelloDataSyncHub.BuildRunGroupName(runId), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task S09_04_ProductSync_EnforcesStoreRunIsolationAndCatalogRestrictions()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        defaultStore.ShouldNotBeNull();

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "ps-store-b",
            DisplayName = "PS Store B"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("PS WH", "GB");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var prodType = builder.CreateProductType("Apparel", "apparel");
        var rootA = builder.CreateProductRoot("Store A Exclusive", taxGroup, prodType);
        rootA.RootUrl = "store-a-exclusive";
        var prodA = builder.CreateProduct("Variant A", rootA, 100m);
        prodA.Sku = "SKU-A-ONLY";
        var rootB = builder.CreateProductRoot("Store B Exclusive", taxGroup, prodType);
        rootB.RootUrl = "store-b-exclusive";
        var prodB = builder.CreateProduct("Variant B", rootB, 25m);
        prodB.Sku = "SKU-B-ONLY";
        builder.AddWarehouseToProductRoot(rootA, warehouse);
        builder.AddWarehouseToProductRoot(rootB, warehouse);
        await builder.SaveChangesAsync();

        // Restrict Store B catalog strictly to rootB
        (await multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootB.Id])).Success.ShouldBeTrue();

        var tempDir = Path.Combine(Path.GetTempPath(), $"merchello-b13-ps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var productSyncService = CreateProductSyncService(tempDir, storeContext, multiStoreService);

            // 1. Export under Store B -> omits SKU-A-ONLY, includes SKU-B-ONLY; Store A cannot read/download Store B's run
            Guid storeBExportRunId;
            using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
            {
                var startExport = await productSyncService.StartExportAsync(new StartProductExportDto(), "u-b", "User B");
                startExport.Success.ShouldBeTrue();
                startExport.ResultObject!.StoreId.ShouldBe(storeB.Id);
                storeBExportRunId = startExport.ResultObject.Id;
            }

            (await productSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

            using (storeContext.BeginScope(defaultStore!.Id, defaultStore.StoreKey, isDefaultStore: true))
            {
                (await productSyncService.GetRunAsync(storeBExportRunId)).ShouldBeNull();
                (await productSyncService.OpenExportArtifactAsync(storeBExportRunId)).ShouldBeNull();
            }

            using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
            {
                var artifact = await productSyncService.OpenExportArtifactAsync(storeBExportRunId);
                artifact.ShouldNotBeNull();
                using var reader = new StreamReader(artifact.Value.Stream, Encoding.UTF8);
                var csv = await reader.ReadToEndAsync();
                csv.ShouldContain("SKU-B-ONLY");
                csv.ShouldNotContain("SKU-A-ONLY");
            }

            // 2. Import under Store B trying to overwrite Store A's handle/SKU -> rejected, Store A product untouched
            const string hijackCsv =
                "Handle,Title,Type,Variant SKU,Variant Price,Variant Tax Code\n" +
                "store-a-exclusive,HACKED TITLE,Apparel,SKU-A-ONLY,0.01,Standard\n";

            Guid hijackRunId;
            using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
            {
                await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(hijackCsv));
                var importRes = await productSyncService.StartImportAsync(
                    stream,
                    "hijack.csv",
                    new StartProductImportDto { Profile = ProductSyncProfile.ShopifyStrict },
                    "u-b",
                    "User B");
                importRes.Success.ShouldBeTrue(string.Join("; ", importRes.Messages.Select(m => m.Message)));
                hijackRunId = importRes.ResultObject!.Id;
            }

            (await productSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

            _fixture.DbContext.ChangeTracker.Clear();
            var reloadedProdA = await _fixture.DbContext.Products.AsNoTracking()
                .Include(p => p.ProductRoot)
                .SingleAsync(p => p.Id == prodA.Id);
            reloadedProdA.Price.ShouldBe(100m);
            reloadedProdA.ProductRoot.RootName.ShouldBe("Store A Exclusive");

            using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
            {
                var hijackRun = await productSyncService.GetRunAsync(hijackRunId);
                hijackRun.ShouldNotBeNull();
                hijackRun!.Status.ShouldBe(ProductSyncRunStatus.Failed);
                var issues = await productSyncService.GetIssuesAsync(hijackRunId, ProductSyncIssueSeverity.Error, 1, 50);
                issues.Items.ShouldContain(i => i.Code == "cross_store_handle_conflict" || i.Code == "cross_store_sku_conflict");
            }

            // 3. Import a brand-new product under Store B -> succeeds and is auto-assigned to Store B's restricted catalog
            const string validStoreBCsv =
                "Handle,Title,Type,Variant SKU,Variant Price,Variant Tax Code\n" +
                "store-b-new-item,Store B New Item,Apparel,SKU-B-NEW,42.00,Standard\n";

            Guid validRunId;
            using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
            {
                await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(validStoreBCsv));
                var importRes = await productSyncService.StartImportAsync(
                    stream,
                    "store-b-new.csv",
                    new StartProductImportDto { Profile = ProductSyncProfile.ShopifyStrict },
                    "u-b",
                    "User B");
                importRes.Success.ShouldBeTrue(string.Join("; ", importRes.Messages.Select(m => m.Message)));
                validRunId = importRes.ResultObject!.Id;
            }

            (await productSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

            _fixture.DbContext.ChangeTracker.Clear();
            var createdRoot = await _fixture.DbContext.RootProducts.AsNoTracking()
                .SingleOrDefaultAsync(r => r.RootUrl == "store-b-new-item");
            createdRoot.ShouldNotBeNull();
            var assignedToStoreB = await multiStoreService.GetStoreProductIdsAsync(storeB.Id);
            assignedToStoreB.ShouldContain(createdRoot!.Id);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task S09_06_DataSync_CommitSessionIsAtomicIdempotent_AndTryProcessEnforcesSingleRunningImport()
    {
        _fixture.ResetDatabase();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        const string customersCsv =
            "First Name,Last Name,Email,Phone\n" +
            "Alice,Atomic,alice.atomic@example.com,+441234567890\n";

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(customersCsv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = "customers.csv",
            EntityType = DataSyncEntityType.Customers
        });
        sessionRes.Success.ShouldBeTrue();
        var sessionId = sessionRes.ResultObject!.Id;

        var firstCommit = await dataSyncService.CommitSessionAsync(sessionId, "u1", "User 1");
        firstCommit.Success.ShouldBeTrue(string.Join("; ", firstCommit.Messages.Select(m => m.Message)));

        var secondCommit = await dataSyncService.CommitSessionAsync(sessionId, "u1", "User 1");
        secondCommit.Success.ShouldBeFalse();
        secondCommit.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("already been committed", StringComparison.OrdinalIgnoreCase));

        _fixture.DbContext.ChangeTracker.Clear();
        var runCount = await _fixture.DbContext.DataSyncRuns.CountAsync(r => r.SessionId == sessionId);
        runCount.ShouldBe(1);

        // Mark first import run as Running and queue a second import run -> TryProcessNextQueuedRunAsync must NOT claim the second import!
        var firstRunId = firstCommit.ResultObject!.Id;
        await _fixture.DbContext.DataSyncRuns
            .Where(r => r.Id == firstRunId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, DataSyncRunStatus.Running)
                .SetProperty(r => r.StartedAtUtc, DateTime.UtcNow));

        await using var stream2 = new MemoryStream(Encoding.UTF8.GetBytes(customersCsv));
        var session2Res = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream2,
            FileName = "customers2.csv",
            EntityType = DataSyncEntityType.Customers
        });
        session2Res.Success.ShouldBeTrue();
        var secondRunRes = await dataSyncService.CommitSessionAsync(session2Res.ResultObject!.Id, "u1", "User 1");
        secondRunRes.Success.ShouldBeTrue();
        var secondRunId = secondRunRes.ResultObject!.Id;

        var claimedWhileRunning = await dataSyncService.TryProcessNextQueuedRunAsync();
        claimedWhileRunning.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var secondRunStatus = await _fixture.DbContext.DataSyncRuns
            .AsNoTracking()
            .Where(r => r.Id == secondRunId)
            .Select(r => r.Status)
            .SingleAsync();
        secondRunStatus.ShouldBe(DataSyncRunStatus.Queued);
    }

    private ProductSyncService CreateProductSyncService(
        string contentRoot,
        IStoreContext storeContext,
        IMerchelloMultiStoreService multiStoreService)
    {
        var psSettings = new ProductSyncSettings
        {
            ArtifactStoragePath = "App_Data/ProductSync",
            MaxCsvBytes = 1024 * 1024,
            MaxValidationIssuesReturned = 1000
        };
        var hostEnvMock = new Mock<IHostEnvironment>();
        hostEnvMock.SetupGet(x => x.ContentRootPath).Returns(contentRoot);

        var artifactService = new ProductSyncArtifactService(
            hostEnvMock.Object,
            Options.Create(psSettings),
            NullLogger<ProductSyncArtifactService>.Instance);

        return new ProductSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ShopifyCsvMapper(),
            new ShopifyCsvImportValidator(),
            artifactService,
            new ProductSyncRunFactory(),
            new ProductSyncIssueFactory(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IProductTypeService>(),
            _fixture.GetService<ITaxService>(),
            Mock.Of<IMediaService>(),
            null!,
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IShortStringHelper>(),
            Mock.Of<IContentTypeBaseServiceProvider>(),
            Mock.Of<IHttpClientFactory>(),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { WebsiteUrl = "https://test.example.com" } }),
            Options.Create(psSettings),
            NullLogger<ProductSyncService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            storeContext,
            multiStoreService);
    }
}
