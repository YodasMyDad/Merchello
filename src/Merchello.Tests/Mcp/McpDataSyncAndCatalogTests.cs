using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Email;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class McpDataSyncAndCatalogTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStoreSettingsService _storeSettingsService;
    private readonly McpAuditService _auditService;
    private readonly IOptionsMonitor<McpOptions> _mcpOptions;

    public McpDataSyncAndCatalogTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                string _,
                Func<CancellationToken, Task<MerchelloStore?>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) => factory(ct));

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>())).Returns((Guid? _) => null);
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? _) => null);

        _storeSettingsService = new MerchelloStoreSettingsService(
            scopeProvider,
            cacheMock.Object,
            CreateOptionsMonitor(new MerchelloSettings()),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            Mock.Of<ILogger<MerchelloStoreSettingsService>>());

        var cfg = _storeSettingsService.GetStoreConfiguration();
        cfg.Mcp.Enabled = true;
        cfg.Mcp.AllowWriteProposals = true;
        _storeSettingsService.SaveStoreConfigurationAsync(cfg).GetAwaiter().GetResult();

        _auditService = new McpAuditService(
            scopeProvider,
            new Core.Auditing.Factories.AuditTrailEntryFactory(),
            Mock.Of<ILogger<McpAuditService>>());
        _mcpOptions = CreateOptionsMonitor(new McpOptions { AllowEnable = true });
    }

    [Fact]
    public async Task StageProductImport_TenStructuredMultiVariantProducts_StagesZeroErrorsAndCommitsAccurately()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 10m);
        await dataBuilder.SaveChangesAsync();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var productService = _fixture.GetService<IProductService>();

        var stageTool = new StageProductImportMcpTool(
            dataSyncService,
            warehouseService,
            _storeSettingsService,
            _auditService,
            _mcpOptions);

        var products = Enumerable.Range(1, 10).Select(i => new
        {
            title = $"Alpine Jacket {i}",
            handle = $"alpine-jacket-{i}",
            description = $"<p>Waterproof jacket model {i}</p>",
            vendor = "Alpine Gear",
            productType = "Outerwear",
            collections = new[] { "Winter Collection" },
            optionNames = new[] { "Size" },
            variants = new[]
            {
                new { options = new Dictionary<string, string> { ["Size"] = "M" }, sku = $"ALP-{i:00}-M", price = 99.00m + i, stock = 15, weightKg = 0.8m },
                new { options = new Dictionary<string, string> { ["Size"] = "L" }, sku = $"ALP-{i:00}-L", price = 109.00m + i, stock = 20, weightKg = 0.9m }
            }
        }).ToList();

        var args = ParseJson(JsonSerializer.Serialize(new
        {
            entityType = "Products",
            defaultWarehouseId = warehouse.Id,
            defaultTaxGroupId = taxGroup.Id,
            products
        }, CamelCaseJson));

        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);
        var stageRes = await stageTool.ExecuteAsync(ctx, args);
        stageRes.IsError.ShouldBeFalse(JsonSerializer.Serialize(stageRes.Data, CamelCaseJson));

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(stageRes.Data, CamelCaseJson));
        var sessionId = doc.RootElement.GetProperty("sessionId").GetGuid();
        doc.RootElement.GetProperty("totalRows").GetInt32().ShouldBe(20);
        doc.RootElement.GetProperty("errorCount").GetInt32().ShouldBe(0);
        doc.RootElement.GetProperty("isValid").GetBoolean().ShouldBeTrue();
        (doc.RootElement.GetProperty("reviewUrl").GetString() ?? string.Empty)
            .ShouldContain($"/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId={sessionId:D}");

        // Live catalog MUST still be untouched before human commits in Backoffice!
        (await productService.GetProductCountAsync()).ShouldBe(0);

        // Human clicks Commit in Backoffice
        var commitRes = await dataSyncService.CommitSessionAsync(sessionId, admin.Key.ToString("D"), admin.Username);
        commitRes.Success.ShouldBeTrue(string.Join("; ", commitRes.Messages.Select(m => m.Message)));
        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        var run = await dataSyncService.GetRunAsync(commitRes.ResultObject!.Id);
        run.ShouldNotBeNull();
        run!.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(10);

        // Verify all 10 ProductRoots, 20 variants, options, and warehouse stock created accurately
        await using var db = _fixture.CreateDbContext();
        var roots = await db.RootProducts
            .Include(r => r.Products)
                .ThenInclude(p => p.ProductWarehouses)
            .AsNoTracking()
            .ToListAsync();

        roots.Count.ShouldBe(10);
        roots.Sum(r => r.Products.Count).ShouldBe(20);
        var sampleVariant = roots.SelectMany(r => r.Products).Single(p => p.Sku == "ALP-01-M");
        sampleVariant.Price.ShouldBe(100.00m);
        sampleVariant.ProductWarehouses.ShouldContain(pw => pw.WarehouseId == warehouse.Id && pw.Stock == 15);
    }

    [Fact]
    public async Task StageProductImport_InvalidRows_PatchedAndAutoFixedWithoutMutatingLiveCatalog()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 10m);
        await dataBuilder.SaveChangesAsync();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var productService = _fixture.GetService<IProductService>();

        var stageTool = new StageProductImportMcpTool(dataSyncService, warehouseService, _storeSettingsService, _auditService, _mcpOptions);
        var patchTool = new PatchDataSyncSessionMcpTool(dataSyncService, _storeSettingsService, _auditService, _mcpOptions);
        var autoFixTool = new ApplyDataSyncAutoFixMcpTool(dataSyncService, _storeSettingsService, _auditService, _mcpOptions);

        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);

        // Reject forbidden entityType (Customers PII) on catalog:stage
        var piiRejected = await stageTool.ExecuteAsync(ctx, ParseJson("""{"entityType":"Customers","csvText":"Email\na@b.com"}"""));
        piiRejected.IsError.ShouldBeTrue();

        // Stage CSV with deliberate errors: invalid negative price + missing SKU + duplicate SKU across rows
        const string badCsv =
            "Handle,Title,Type,Published,Status,Option1 Name,Option1 Value,Variant SKU,Variant Price,Variant Inventory Qty\n" +
            "bad-mug,Ceramic Mug,Drinkware,true,active,Size,Standard,MUG-1,-5.00,10\n" +
            "bad-cup,Travel Cup,Drinkware,true,active,Size,Standard,MUG-1,19.99,8\n";

        var staged = await stageTool.ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            entityType = "Products",
            defaultWarehouseId = warehouse.Id,
            defaultTaxGroupId = taxGroup.Id,
            csvText = badCsv
        }, CamelCaseJson)));
        staged.IsError.ShouldBeFalse();

        using var doc1 = JsonDocument.Parse(JsonSerializer.Serialize(staged.Data, CamelCaseJson));
        var sessionId = doc1.RootElement.GetProperty("sessionId").GetGuid();
        doc1.RootElement.GetProperty("errorCount").GetInt32().ShouldBeGreaterThan(0);

        var firstIssueRow = doc1.RootElement.GetProperty("topIssues")[0].GetProperty("rowNumber").GetInt32();
        firstIssueRow.ShouldBeGreaterThanOrEqualTo(2);

        // Patch invalid price on data row 1 (CSV line 2) and duplicate SKU on data row 2 (CSV line 3)
        var patched = await patchTool.ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            sessionId,
            overrides = new[]
            {
                new { rowNumber = 2, columnName = "Variant Price", value = "14.50" },
                new { rowNumber = 3, columnName = "Variant SKU", value = "CUP-1" }
            }
        }, CamelCaseJson)));
        patched.IsError.ShouldBeFalse();

        using var doc2 = JsonDocument.Parse(JsonSerializer.Serialize(patched.Data, CamelCaseJson));
        doc2.RootElement.GetProperty("errorCount").GetInt32().ShouldBe(0, JsonSerializer.Serialize(patched.Data, CamelCaseJson));

        // Apply a standard auto-fix code on the uncommitted session
        var autoFixed = await autoFixTool.ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            sessionId,
            autoFixCode = DataSyncAutoFixCodes.CleanInvisibleUnicode
        }, CamelCaseJson)));
        autoFixed.IsError.ShouldBeFalse();

        // Live catalog MUST still remain completely untouched until human commits!
        (await productService.GetProductCountAsync()).ShouldBe(0);
    }

    /// <summary>
    /// A merchant uploaded a file, mapped a column by hand and looks at the preview while the assistant works on the session.
    /// </summary>
    [Fact]
    public async Task PatchingASession_KeepsTheMappingOfTheMerchant_AndIsNotImportedBeforeTheMerchantSeesIt()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        await dataBuilder.SaveChangesAsync();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        using var file = new MemoryStream("Handle,Title,Variant SKU,Variant Price,Made by\nmug,Mug,MUG,12,Acme\n"u8.ToArray());
        var uploaded = (await dataSyncService.CreateSessionFromUploadAsync(
            new CreateDataSyncUploadSessionParameters { Content = file, FileName = "products.csv" })).ResultObject!;
        uploaded.ColumnMappings.Single(m => m.SourceHeader == "Made by").TargetField = "Vendor";
        var seen = (await dataSyncService.UpdateSessionAsync(
            uploaded.Id, new UpdateDataSyncSessionDto { ColumnMappings = uploaded.ColumnMappings })).ResultObject!;

        var patchTool = new PatchDataSyncSessionMcpTool(dataSyncService, _storeSettingsService, _auditService, _mcpOptions);
        var patched = await patchTool.ExecuteAsync(CreateToolContext(CreateAdminUser()), ParseJson(JsonSerializer.Serialize(new
        {
            sessionId = seen.Id,
            defaultWarehouseId = warehouse.Id,
            overrides = new[] { new { rowNumber = 2, columnName = "Variant Price", value = "1" } }
        }, CamelCaseJson)));

        patched.IsError.ShouldBeFalse();
        var now = (await dataSyncService.GetSessionAsync(seen.Id))!;
        now.Options.DefaultWarehouseId.ShouldBe(warehouse.Id);
        now.ColumnMappings.Single(m => m.SourceHeader == "Made by").TargetField.ShouldBe("Vendor");
        (await dataSyncService.CommitSessionAsync(
            new CommitDataSyncSessionParameters { SessionId = seen.Id, SessionFingerprint = seen.Fingerprint })).Success.ShouldBeFalse();
        (await dataSyncService.CommitSessionAsync(
            new CommitDataSyncSessionParameters { SessionId = seen.Id, SessionFingerprint = now.Fingerprint })).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task BulkCatalogUpdate_EnforcesCapAndNoWildcards_AndAppliesValidExplicitBatch()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 10m);
        var productType = dataBuilder.CreateProductType("General", "general");
        var root = dataBuilder.CreateProductRoot("Classic Tee", taxGroup, productType);
        var v1 = dataBuilder.CreateProduct("TEE-S", root, price: 20.00m);
        var v2 = dataBuilder.CreateProduct("TEE-M", root, price: 25.00m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        await dataBuilder.SaveChangesAsync();

        var productService = _fixture.GetService<IProductService>();
        var taxService = _fixture.GetService<ITaxService>();
        var handler = new BulkCatalogUpdateProposalHandler(productService, taxService);
        var proposalService = CreateProposalService([handler]);
        var tool = new StageBulkCatalogUpdateMcpTool(proposalService);
        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);

        // 1. Reject empty target list
        var emptyRes = await tool.ExecuteAsync(ctx, ParseJson("""{"productIds":[],"priceAdjustment":{"mode":"percent","value":10}}"""));
        emptyRes.IsError.ShouldBeTrue();

        // 2. Reject wildcard target list
        var wildcardRes = await tool.ExecuteAsync(ctx, ParseJson("""{"productIds":["*"],"priceAdjustment":{"mode":"percent","value":10}}"""));
        wildcardRes.IsError.ShouldBeTrue();

        var allRes = await tool.ExecuteAsync(ctx, ParseJson("""{"productIds":["all"],"priceAdjustment":{"mode":"percent","value":10}}"""));
        allRes.IsError.ShouldBeTrue();

        // 3. Reject >100 variants
        var tooMany = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid().ToString("D")).ToList();
        var overCapRes = await tool.ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            productIds = tooMany,
            priceAdjustment = new { mode = "percent", value = 10 }
        }, CamelCaseJson)));
        overCapRes.IsError.ShouldBeTrue();

        // 4. Stage valid explicit 2-variant 10% increase & execute with typed confirmation "UPDATE 2 VARIANTS"
        var validStage = await tool.ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            productIds = new[] { v1.Id, v2.Id },
            priceAdjustment = new { mode = "percent", value = 10 }
        }, CamelCaseJson)));
        validStage.IsError.ShouldBeFalse();

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(validStage.Data, CamelCaseJson));
        var proposalId = doc.RootElement.GetProperty("proposalId").GetGuid();
        doc.RootElement.GetProperty("confirmationPhrase").GetString().ShouldBe("UPDATE 2 VARIANTS");

        var exec = await proposalService.ExecuteAsync(proposalId, "UPDATE 2 VARIANTS", admin, "https://shop.example.com");
        exec.Succeeded.ShouldBeTrue(exec.ErrorMessage);

        await using var db = _fixture.CreateDbContext();
        (await db.Products.SingleAsync(p => p.Id == v1.Id)).Price.ShouldBe(22.00m);
        (await db.Products.SingleAsync(p => p.Id == v2.Id)).Price.ShouldBe(27.50m);
    }

    [Fact]
    public async Task CatalogTaxonomyAndSafeOrderOps_StageAndExecuteCleanly()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse", "US");
        dataBuilder.CreateShippingOption("Standard Shipping", warehouse, fixedCost: 5.00m);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard Tax", 10m);
        var productType = dataBuilder.CreateProductType("Apparel", "apparel");
        await dataBuilder.SaveChangesAsync();

        var productService = _fixture.GetService<IProductService>();
        var taxService = _fixture.GetService<ITaxService>();
        var productTypeService = _fixture.GetService<IProductTypeService>();
        var collectionService = _fixture.GetService<IProductCollectionService>();
        var filterService = new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            Mock.Of<ILogger<ProductFilterService>>());
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var invoiceService = _fixture.GetService<IInvoiceService>();
        var paymentService = _fixture.GetService<IPaymentService>();

        var fulfilmentSubMock = new Mock<IFulfilmentSubmissionService>();
        fulfilmentSubMock
            .Setup(s => s.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SubmitFulfilmentOrderParameters p, CancellationToken _) =>
                new CrudResult<Core.Accounting.Models.Order>
                {
                    ResultObject = new Core.Accounting.Models.Order
                    {
                        Id = p.OrderId,
                        FulfilmentProviderReference = "SD-REL-001",
                        FulfilmentSubmittedAt = DateTime.UtcNow
                    }
                });

        var handlers = new IMcpProposalHandler[]
        {
            new CreateProductProposalHandler(productService, taxService, productTypeService, warehouseService),
            new UpdateProductProposalHandler(productService),
            new ManageCollectionProposalHandler(collectionService),
            new ManageProductTypeProposalHandler(productTypeService),
            new ManageFilterGroupProposalHandler(filterService),
            new CreateManualOrderProposalHandler(invoiceService, taxService, warehouseService, _storeSettingsService),
            new AddOrderNoteProposalHandler(invoiceService),
            new ReleaseSupplierFulfilmentProposalHandler(invoiceService, paymentService, fulfilmentSubMock.Object)
        };

        var proposalService = CreateProposalService(handlers);
        var admin = CreateAdminUser();
        var ctx = CreateToolContext(admin);

        // 1. Collection, ProductType, FilterGroup
        var colStage = await new StageManageCollectionMcpTool(proposalService).ExecuteAsync(ctx, ParseJson("""{"name":"Summer Drop"}"""));
        colStage.IsError.ShouldBeFalse();
        var colId = ExtractProposalId(colStage);
        (await proposalService.ExecuteAsync(colId, null, admin, "https://shop.example.com")).Succeeded.ShouldBeTrue();
        (await collectionService.GetProductCollections()).ShouldContain(c => c.Name == "Summer Drop");

        var ptStage = await new StageManageProductTypeMcpTool(proposalService).ExecuteAsync(ctx, ParseJson("""{"name":"Footwear"}"""));
        ptStage.IsError.ShouldBeFalse();
        (await proposalService.ExecuteAsync(ExtractProposalId(ptStage), null, admin, "https://shop.example.com")).Succeeded.ShouldBeTrue();
        (await productTypeService.GetProductTypes()).ShouldContain(t => t.Name == "Footwear");

        var fgStage = await new StageManageFilterGroupMcpTool(proposalService).ExecuteAsync(ctx, ParseJson("""{"name":"Color","filters":[{"name":"Navy","hexColour":"#001f3f"}]}"""));
        fgStage.IsError.ShouldBeFalse();
        (await proposalService.ExecuteAsync(ExtractProposalId(fgStage), null, admin, "https://shop.example.com")).Succeeded.ShouldBeTrue();
        (await filterService.GetFilterGroups()).ShouldContain(g => g.Name == "Color");

        // 2. Create & update product
        var createProdStage = await new StageCreateProductMcpTool(proposalService).ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            rootName = "Trail Runner",
            sku = "TRL-01",
            price = 120.00m,
            taxGroupId = taxGroup.Id,
            productTypeId = productType.Id,
            warehouseIds = new[] { warehouse.Id },
            trackStock = true,
            initialStock = 12
        }, CamelCaseJson)));
        createProdStage.IsError.ShouldBeFalse();
        var createProdExec = await proposalService.ExecuteAsync(ExtractProposalId(createProdStage), null, admin, "https://shop.example.com");
        createProdExec.Succeeded.ShouldBeTrue(createProdExec.ErrorMessage);

        var createdRoot = (await _fixture.DbContext.RootProducts.Include(r => r.Products).AsNoTracking().SingleAsync(r => r.RootName == "Trail Runner"));
        var updProdStage = await new StageUpdateProductMcpTool(proposalService).ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            productRootId = createdRoot.Id,
            rootUpdates = new { rootName = "Trail Runner Pro" },
            variantUpdates = new[] { new { variantId = createdRoot.Products.First().Id, price = 135.00m } }
        }, CamelCaseJson)));
        updProdStage.IsError.ShouldBeFalse();
        (await proposalService.ExecuteAsync(ExtractProposalId(updProdStage), null, admin, "https://shop.example.com")).Succeeded.ShouldBeTrue();

        // 3. Create manual order + add internal note
        var manualOrderStage = await new StageCreateManualOrderMcpTool(proposalService).ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            billingAddress = new
            {
                name = "Jordan Taylor",
                email = "jordan@example.com",
                addressOne = "100 Main St",
                townCity = "Austin",
                regionCode = "TX",
                postalCode = "78701",
                countryCode = "US"
            },
            customItems = new[]
            {
                new { name = "Bespoke Trail Kit", sku = "KIT-01", price = 75.00m, quantity = 2, taxGroupId = taxGroup.Id, isPhysicalProduct = true, warehouseId = warehouse.Id }
            }
        }, CamelCaseJson)));
        manualOrderStage.IsError.ShouldBeFalse();
        // Erasure finds a proposal by the email address in its payload, and the payload is cleared after 90 days
        (await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(p => p.Id == ExtractProposalId(manualOrderStage))).Summary.ShouldNotContain("Taylor");
        var manualOrderExec = await proposalService.ExecuteAsync(ExtractProposalId(manualOrderStage), "CREATE ORDER", admin, "https://shop.example.com");
        manualOrderExec.Succeeded.ShouldBeTrue(manualOrderExec.ErrorMessage);

        var invoice = await _fixture.DbContext.Invoices.Include(i => i.Orders).AsNoTracking().FirstAsync();
        var noteStage = await new StageAddOrderNoteMcpTool(proposalService).ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new
        {
            invoiceId = invoice.Id,
            text = "Customer requested afternoon courier delivery.",
            visibleToCustomer = false
        }, CamelCaseJson)));
        noteStage.IsError.ShouldBeFalse();
        (await proposalService.ExecuteAsync(ExtractProposalId(noteStage), null, admin, "https://shop.example.com")).Succeeded.ShouldBeTrue();

        // 4. Release Supplier Direct fulfilment — MUST fail while unpaid, then succeed once paid!
        var orderId = invoice.Orders!.First().Id;
        var unpaidRelease = await new StageReleaseSupplierFulfilmentMcpTool(proposalService).ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new { orderId }, CamelCaseJson)));
        unpaidRelease.IsError.ShouldBeTrue();

        // Record full payment on the invoice
        var recPay = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = "TXN-PAID-001",
            Amount = invoice.Total
        });
        recPay.Success.ShouldBeTrue();

        var paidReleaseStage = await new StageReleaseSupplierFulfilmentMcpTool(proposalService).ExecuteAsync(ctx, ParseJson(JsonSerializer.Serialize(new { orderId }, CamelCaseJson)));
        paidReleaseStage.IsError.ShouldBeFalse();
        var releaseExec = await proposalService.ExecuteAsync(ExtractProposalId(paidReleaseStage), "RELEASE FULFILMENT", admin, "https://shop.example.com");
        releaseExec.Succeeded.ShouldBeTrue(releaseExec.ErrorMessage);
        fulfilmentSubMock.Verify(s => s.SubmitOrderAsync(
            It.Is<SubmitFulfilmentOrderParameters>(p =>
                p.OrderId == orderId &&
                p.Source == FulfilmentSubmissionSource.ExplicitRelease &&
                p.RequirePaidInvoice),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ToolRegistryReflection_ContainsZeroCommitDataSyncOrDeleteProductTools()
    {
        var toolTypes = typeof(IMcpTool).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IMcpTool).IsAssignableFrom(t))
            .ToList();

        toolTypes.ShouldNotBeEmpty();
        foreach (var t in toolTypes)
        {
            t.Name.ShouldNotContain("CommitDataSync", Case.Insensitive);
            t.Name.ShouldNotContain("DeleteProduct", Case.Insensitive);
            t.Name.ShouldNotContain("DeleteOrder", Case.Insensitive);
            t.Name.ShouldNotContain("Refund", Case.Insensitive);
            t.Name.ShouldNotContain("EraseCustomer", Case.Insensitive);
        }
    }

    private McpProposalService CreateProposalService(IEnumerable<IMcpProposalHandler> handlers)
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var permEvalMock = new Mock<IMerchelloPermissionEvaluator>();
        permEvalMock.Setup(e => e.HasSectionAccess(It.IsAny<IUser>())).Returns(true);
        permEvalMock.Setup(e => e.HasPermission(It.IsAny<IUser>(), It.IsAny<string>())).Returns(true);
        permEvalMock.Setup(e => e.HasAllPermissions(It.IsAny<IUser>(), It.IsAny<IEnumerable<string>>())).Returns(true);
        permEvalMock.Setup(e => e.IsAdministrator(It.IsAny<IUser>())).Returns(true);

        return new McpProposalService(
            scopeProvider,
            new McpActionProposalFactory(),
            handlers,
            _storeSettingsService,
            permEvalMock.Object,
            _auditService,
            _mcpOptions,
            Mock.Of<ILogger<McpProposalService>>());
    }

    private static Guid ExtractProposalId(McpToolResult result)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Data, CamelCaseJson));
        return doc.RootElement.GetProperty("proposalId").GetGuid();
    }

    private static IOptionsMonitor<T> CreateOptionsMonitor<T>(T value) where T : class
    {
        var mock = new Mock<IOptionsMonitor<T>>();
        mock.Setup(x => x.CurrentValue).Returns(value);
        mock.Setup(x => x.Get(It.IsAny<string?>())).Returns(value);
        return mock.Object;
    }

    private static IUser CreateAdminUser()
    {
        var groupMock = new Mock<IReadOnlyUserGroup>();
        groupMock.SetupGet(g => g.Alias).Returns("admin");
        groupMock.SetupGet(g => g.AllowedSections).Returns([Constants.Sections.Merchello]);
        groupMock.SetupGet(g => g.Permissions).Returns(new HashSet<string>(MerchelloPermissions.All));
        groupMock.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Username).Returns("admin@shop.example");
        userMock.SetupGet(u => u.Name).Returns("Store Admin");
        userMock.SetupGet(u => u.IsApproved).Returns(true);
        userMock.SetupGet(u => u.IsLockedOut).Returns(false);
        userMock.SetupGet(u => u.Groups).Returns([groupMock.Object]);
        return userMock.Object;
    }

    private static McpToolExecutionContext CreateToolContext(IUser user) =>
        new()
        {
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "oauth",
                CredentialId = Guid.NewGuid().ToString("D"),
                CredentialPrefix = "mch_mcp_test",
                UserKey = user.Key,
                UserName = user.Username,
                GrantedScopes = new HashSet<string>(McpScopes.AllNames, StringComparer.OrdinalIgnoreCase),
                EffectiveScopes = new HashSet<string>(McpScopes.AllNames, StringComparer.OrdinalIgnoreCase),
                EffectivePermissions = new HashSet<string>(MerchelloPermissions.All, StringComparer.OrdinalIgnoreCase),
                AllowWriteProposals = true,
                RateLimitLimit = 60
            },
            BaseUrl = "https://shop.example.com",
            RequestId = "req-phase6"
        };

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
