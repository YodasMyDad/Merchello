using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.ProductSync.Dtos;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductSync.Services;

/// <summary>
/// Wave 4 regression tests for SEC-02:
/// - ShopifyCsvMapper neutralizes spreadsheet formula-prefixed cells while preserving plain signed numbers.
/// - ProductSyncService sanitizes Body (HTML) with HtmlSanitizer on import before writing TipTap JSON.
/// </summary>
[Collection("Integration Tests")]
public class Wave4ProductSyncSecurityTests
{
    private readonly ServiceTestFixture _fixture;

    public Wave4ProductSyncSecurityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ShopifyCsvMapper_WriteAsync_NeutralizesFormulaInjectionCellsWhilePreservingPlainNumbers()
    {
        var mapper = new ShopifyCsvMapper();
        var row = new ProductSyncCsvRow(2, new Dictionary<string, string?>
        {
            [ShopifyCsvSchema.Handle] = "formula-test",
            [ShopifyCsvSchema.Title] = "=SUM(A1:A2)",
            [ShopifyCsvSchema.BodyHtml] = "+cmd|' /C calc'!A0",
            [ShopifyCsvSchema.Vendor] = "-1+1",
            [ShopifyCsvSchema.Type] = "@SUM(1,2)",
            [ShopifyCsvSchema.Tags] = "\t=HYPERLINK(\"http://evil.test\")",
            [ShopifyCsvSchema.Option1Name] = "\r=2+2",
            [ShopifyCsvSchema.VariantSku] = "SAFE-SKU-1",
            [ShopifyCsvSchema.VariantPrice] = "-12.50",
            [ShopifyCsvSchema.VariantCompareAtPrice] = "+19.99"
        });

        await using var output = new MemoryStream();
        await mapper.WriteAsync(output, ProductSyncProfile.ShopifyStrict, [row], CancellationToken.None);

        output.Position = 0;
        var parsed = await mapper.ParseAsync(output, ProductSyncProfile.ShopifyStrict, CancellationToken.None);
        parsed.Rows.Count.ShouldBe(1);
        var exportedRow = parsed.Rows[0];

        exportedRow[ShopifyCsvSchema.Title].ShouldBe("'=SUM(A1:A2)");
        exportedRow[ShopifyCsvSchema.BodyHtml].ShouldBe("'+cmd|' /C calc'!A0");
        exportedRow[ShopifyCsvSchema.Vendor].ShouldBe("'-1+1");
        exportedRow[ShopifyCsvSchema.Type].ShouldBe("'@SUM(1,2)");
        exportedRow[ShopifyCsvSchema.Tags].ShouldBe("'\t=HYPERLINK(\"http://evil.test\")");
        exportedRow[ShopifyCsvSchema.Option1Name]!.StartsWith("'", StringComparison.Ordinal).ShouldBeTrue();
        exportedRow[ShopifyCsvSchema.VariantSku].ShouldBe("SAFE-SKU-1");

        // Plain numeric values must NOT be mangled with leading apostrophes
        exportedRow[ShopifyCsvSchema.VariantPrice].ShouldBe("-12.50");
        exportedRow[ShopifyCsvSchema.VariantCompareAtPrice].ShouldBe("+19.99");
    }

    [Fact]
    public async Task ProductSyncService_Import_SanitizesDangerousScriptsAndEventHandlersFromBodyHtml()
    {
        // Direct unit check on SanitizeBodyHtml
        var sanitizedDirect = ProductSyncService.SanitizeBodyHtml(
            "<p class=\"intro\">Safe <strong>copy</strong></p><script>alert(1)</script><img src=\"https://cdn.example.com/a.jpg\" onerror=\"alert(2)\"><a href=\"javascript:alert(3)\">click</a>");
        sanitizedDirect.ShouldContain("<p class=\"intro\">Safe <strong>copy</strong></p>");
        sanitizedDirect.ShouldNotContain("<script", Case.Insensitive);
        sanitizedDirect.ShouldNotContain("onerror", Case.Insensitive);
        sanitizedDirect.ShouldNotContain("javascript:", Case.Insensitive);

        // Full import pipeline check through ProductSyncService -> UpdateProductRoot
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Import Warehouse");
        var productType = dataBuilder.CreateProductType("Apparel");
        await dataBuilder.SaveChangesAsync();

        var contentRoot = Path.Combine(Path.GetTempPath(), $"merchello-wave4-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(contentRoot);
        var hostEnvMock = new Mock<IHostEnvironment>();
        hostEnvMock.SetupGet(x => x.ContentRootPath).Returns(contentRoot);
        var syncSettings = new ProductSyncSettings();
        var artifactService = new ProductSyncArtifactService(
            hostEnvMock.Object,
            Options.Create(syncSettings),
            NullLogger<ProductSyncArtifactService>.Instance);

        var service = new ProductSyncService(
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
            Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://test.example.com" }
            }),
            Options.Create(syncSettings),
            NullLogger<ProductSyncService>.Instance);

        try
        {
            const string csv =
                "Handle,Title,Body (HTML),Type,Variant SKU,Variant Price,Published\n" +
                "xss-tee,XSS Tee,\"<p>Hello <b>World</b></p><script>alert(1)</script><img src=x onerror=alert(2)>\",Apparel,XSS-SKU-1,25.00,TRUE\n";

            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
            var startResult = await service.StartImportAsync(
                stream,
                "xss-import.csv",
                new StartProductImportDto
                {
                    Profile = ProductSyncProfile.ShopifyStrict,
                    ContinueOnImageFailure = true
                },
                requestedByUserId: "admin",
                requestedByUserName: "Admin");
            startResult.Success.ShouldBeTrue();

            var processed = await service.TryProcessNextQueuedRunAsync();
            processed.ShouldBeTrue();

            var run = await service.GetRunAsync(startResult.ResultObject!.Id);
            run.ShouldNotBeNull();
            run!.Status.ShouldBe(ProductSyncRunStatus.Completed);

            using var verifyScope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
            var importedRoot = await verifyScope.ExecuteWithContextAsync(async db =>
                await db.RootProducts.AsNoTracking().FirstOrDefaultAsync(r => r.RootUrl == "xss-tee"));
            verifyScope.Complete();

            importedRoot.ShouldNotBeNull();
            importedRoot!.Description.ShouldNotBeNullOrWhiteSpace();
            using var doc = JsonDocument.Parse(importedRoot.Description!);
            var markup = doc.RootElement.GetProperty("markup").GetString() ?? string.Empty;
            markup.ShouldContain("<p>Hello <b>World</b></p>");
            markup.ShouldNotContain("<script", Case.Insensitive);
            markup.ShouldNotContain("onerror", Case.Insensitive);
        }
        finally
        {
            if (Directory.Exists(contentRoot))
            {
                Directory.Delete(contentRoot, recursive: true);
            }
        }
    }
}
