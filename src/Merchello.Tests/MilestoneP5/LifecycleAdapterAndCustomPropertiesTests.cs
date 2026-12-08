using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.MilestoneP5;

[Collection("Integration Tests")]
public class LifecycleAdapterAndCustomPropertiesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public LifecycleAdapterAndCustomPropertiesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ProductLifecycle_PublishedOnlyFiltersDraftArchivedAndUnscheduled_AndScheduleJobTransitions()
    {
        var data = _fixture.CreateDataBuilder();
        var activeRoot = data.CreateProductRoot("Live Jacket");
        activeRoot.Status = ProductStatus.Active;
        data.CreateProduct("Live Jacket M", activeRoot, price: 80m);

        var draftRoot = data.CreateProductRoot("Upcoming Drop");
        draftRoot.Status = ProductStatus.Draft;
        draftRoot.PublishAtUtc = DateTime.UtcNow.AddMinutes(-5); // Due now!
        data.CreateProduct("Upcoming Drop M", draftRoot, price: 90m);

        var expiringRoot = data.CreateProductRoot("Seasonal Promo");
        expiringRoot.Status = ProductStatus.Active;
        expiringRoot.UnpublishAtUtc = DateTime.UtcNow.AddMinutes(-2); // Past unpublish!
        data.CreateProduct("Seasonal Promo M", expiringRoot, price: 50m);

        var archivedRoot = data.CreateProductRoot("Discontinued Hat");
        archivedRoot.Status = ProductStatus.Archived;
        data.CreateProduct("Discontinued Hat", archivedRoot, price: 20m);

        await data.SaveChangesAsync();

        var productService = _fixture.GetService<IProductService>();

        // Backoffice default query (PublishedOnly = false) sees all 4 products
        var allProducts = await productService.QueryProducts(new ProductQueryParameters { AmountPerPage = 50 });
        allProducts.TotalItems.ShouldBe(4);

        // Storefront published query (PublishedOnly = true) sees ONLY Live Jacket
        var publishedBeforeJob = await productService.QueryProducts(new ProductQueryParameters
        {
            AmountPerPage = 50,
            PublishedOnly = true
        });
        publishedBeforeJob.TotalItems.ShouldBe(1);
        publishedBeforeJob.Items.Single().ProductRootId.ShouldBe(activeRoot.Id);

        // Run ProductPublishingScheduleJob transitions
        var seedState = new Mock<ISeedDataInstallationState>();
        seedState.SetupGet(s => s.IsInstalling).Returns(false);
        var serverRole = new Mock<IServerRoleAccessor>();
        serverRole.SetupGet(r => r.CurrentServerRole).Returns(ServerRole.Single);

        var job = new ProductPublishingScheduleJob(
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            new Mock<Umbraco.Cms.Core.Services.IRuntimeState>().Object,
            serverRole.Object,
            seedState.Object,
            NullLogger<ProductPublishingScheduleJob>.Instance);

        var transitioned = await job.ProcessScheduledTransitionsAsync(CancellationToken.None);
        transitioned.ShouldBe(2);

        var draftAfter = await _fixture.DbContext.RootProducts.AsNoTracking().FirstAsync(pr => pr.Id == draftRoot.Id);
        var expiringAfter = await _fixture.DbContext.RootProducts.AsNoTracking().FirstAsync(pr => pr.Id == expiringRoot.Id);
        draftAfter.Status.ShouldBe(ProductStatus.Active);
        expiringAfter.Status.ShouldBe(ProductStatus.Archived);
    }

    [Fact]
    public async Task ProductAdapterAndPricingResolver_ResolveDatabaseSnapshotAndUnitPrice()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Adapter Mug");
        var variant = data.CreateProduct("Adapter Mug Blue", root, price: 24.50m);
        variant.Sku = "ADAPT-MUG-01";
        await data.SaveChangesAsync();

        var adapter = _fixture.GetService<IProductAdapter>();
        var resolver = _fixture.GetService<IProductPricingResolver>();

        var snapshot = await adapter.TryResolveBySkuAsync("ADAPT-MUG-01");
        snapshot.ShouldNotBeNull();
        snapshot.ProductId.ShouldBe(variant.Id);
        snapshot.UnitPriceInStoreCurrency.ShouldBe(24.50m);
        snapshot.Status.ShouldBe(ProductStatus.Active);

        var price = await resolver.ResolveUnitPriceAsync(new ProductPricingResolutionContext
        {
            ProductId = variant.Id,
            Sku = variant.Sku,
            BasePriceInStoreCurrency = variant.Price,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "USD",
            Quantity = 2
        });
        price.UnitPrice.ShouldBe(24.50m);
    }

    [Fact]
    public void CustomPropertiesHash_PreventsMergingDistinctPersonalizations_AndMergesIdenticalSets()
    {
        var lineItemService = _fixture.GetService<ILineItemService>();
        var items = new List<LineItem>();

        var lineAlice = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "RING-GOLD",
            Name = "Gold Ring",
            Quantity = 1,
            Amount = 120m,
            LineItemType = LineItemType.Product
        };
        lineAlice.SetCustomProperties(new Dictionary<string, string> { ["engraving"] = "Alice", ["font"] = "Serif" });

        var lineBob = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "RING-GOLD",
            Name = "Gold Ring",
            Quantity = 1,
            Amount = 120m,
            LineItemType = LineItemType.Product
        };
        lineBob.SetCustomProperties(new Dictionary<string, string> { ["engraving"] = "Bob", ["font"] = "Serif" });

        var lineAliceAgain = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "RING-GOLD",
            Name = "Gold Ring",
            Quantity = 2,
            Amount = 120m,
            LineItemType = LineItemType.Product
        };
        // Different key insertion order — canonical JSON hash MUST match Alice!
        lineAliceAgain.SetCustomProperties(new Dictionary<string, string> { ["font"] = "Serif", ["engraving"] = "Alice" });

        lineItemService.AddLineItem(items, lineAlice).ShouldBeEmpty();
        lineItemService.AddLineItem(items, lineBob).ShouldBeEmpty();
        items.Count.ShouldBe(2); // Distinct custom properties NEVER merge!

        lineItemService.AddLineItem(items, lineAliceAgain).ShouldBeEmpty();
        items.Count.ShouldBe(2); // Identical canonical custom properties DO merge!
        items.First(i => i.GetCustomProperties()["engraving"] == "Alice").Quantity.ShouldBe(3);
        items.First(i => i.GetCustomProperties()["engraving"] == "Bob").Quantity.ShouldBe(1);
    }

    [Fact]
    public async Task CustomLineItemFileService_EnforcesMagicBytesAllowlistSizeCapAndPathTraversalSafety()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello-p5-uploads-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var envMock = new Mock<IWebHostEnvironment>();
            envMock.SetupGet(e => e.ContentRootPath).Returns(tempRoot);
            var fileService = new CustomLineItemFileService(envMock.Object);

            // 1. Reject executable / disallowed extension
            using (var exeStream = new MemoryStream(Encoding.UTF8.GetBytes("MZfakeexe")))
            {
                var exeRes = await fileService.SaveUploadAsync(exeStream, "payload.exe");
                exeRes.Success.ShouldBeFalse();
            }

            // 2. Reject spoofed .png with invalid magic bytes
            using (var spoofStream = new MemoryStream(Encoding.UTF8.GetBytes("<script>alert(1)</script>")))
            {
                var spoofRes = await fileService.SaveUploadAsync(spoofStream, "evil.png");
                spoofRes.Success.ShouldBeFalse();
            }

            // 3. Reject oversized payload
            using (var bigStream = new MemoryStream(new byte[1024]))
            {
                var bigRes = await fileService.SaveUploadAsync(bigStream, "note.txt", maxFileSizeBytes: 100);
                bigRes.Success.ShouldBeFalse();
            }

            // 4. Valid PNG with real PNG header magic bytes succeeds and reads back cleanly outside wwwroot
            var validPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
            using (var pngStream = new MemoryStream(validPng))
            {
                var okRes = await fileService.SaveUploadAsync(pngStream, "artwork.png");
                okRes.Success.ShouldBeTrue(okRes.ErrorMessage);
                okRes.OpaqueToken.ShouldNotBeNullOrWhiteSpace();
                okRes.VerifiedContentType.ShouldBe("image/png");

                var loaded = await fileService.ReadUploadAsync(okRes.OpaqueToken!);
                loaded.ShouldNotBeNull();
                loaded.Value.Content.ShouldBe(validPng);
                loaded.Value.ContentType.ShouldBe("image/png");
            }

            // 5. Reject path traversal token
            var traversal = await fileService.ReadUploadAsync("../../appsettings.json");
            traversal.ShouldBeNull();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ProtectedExtendedData_PreservedAcrossFactoryClones_AndNeverExposedOnStorefrontDto()
    {
        var factory = _fixture.GetService<LineItemFactory>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var currencyConversion = new CurrencyConversionService(currencyService);
        var mapper = new StorefrontDtoMapper(currencyService, currencyConversion);

        var line = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "B2B-SKU",
            Name = "Enterprise Item",
            Quantity = 1,
            Amount = 250m,
            LineItemType = LineItemType.Product
        };
        line.SetCustomProperties(new Dictionary<string, string> { ["monogram"] = "LM" });
        line.SetProtectedExtendedData(new Dictionary<string, string>
        {
            ["erpCostCenter"] = "CC-999-SECRET",
            ["wholesaleMargin"] = "42.5%"
        });

        var clonedForOrder = factory.CreateForOrder(line, allocatedQuantity: 1, allocatedAmount: 250m);
        clonedForOrder.GetCustomProperties()["monogram"].ShouldBe("LM");
        clonedForOrder.GetProtectedExtendedData()["erpCostCenter"].ShouldBe("CC-999-SECRET");

        var basket = new Merchello.Core.Checkout.Models.Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            LineItems = [line],
            SubTotal = 250m,
            Total = 250m
        };

        var dto = mapper.MapBasket(
            basket,
            new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null),
            "$");
        var serialized = System.Text.Json.JsonSerializer.Serialize(dto);
        serialized.ShouldContain("monogram");
        serialized.ShouldContain("LM");
        serialized.ShouldNotContain("CC-999-SECRET");
        serialized.ShouldNotContain("erpCostCenter");
        serialized.ShouldNotContain("wholesaleMargin");
    }
}
