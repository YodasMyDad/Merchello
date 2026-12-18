using System.Text;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Seo;

[Collection("Integration Tests")]
public class UrlRedirectServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IUrlRedirectService _urlRedirectService;
    private readonly IProductService _productService;
    private readonly ICatalogLocalizationService _localizationService;
    private readonly IStoreContext _storeContext;
    private readonly IMerchelloMultiStoreService _multiStoreService;

    public UrlRedirectServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _urlRedirectService = fixture.GetService<IUrlRedirectService>();
        _productService = fixture.GetService<IProductService>();
        _localizationService = fixture.GetService<ICatalogLocalizationService>();
        _storeContext = fixture.GetService<IStoreContext>();
        _multiStoreService = fixture.GetService<IMerchelloMultiStoreService>();
    }

    private async Task<(ProductRoot Root, Product Variant)> SeedProductAsync(
        string name = "Winter Jacket",
        string rootUrl = "winter-jacket",
        string variantUrl = "navy-m")
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Apparel");
        var root = builder.CreateProductRoot(name, taxGroup: taxGroup, productType: productType);
        root.RootUrl = rootUrl;
        root.Status = ProductStatus.Active;
        var variant = builder.CreateProduct($"{name} - Navy M", root, price: 99m);
        variant.Url = variantUrl;
        variant.Default = true;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (root, variant);
    }

    [Fact]
    public async Task UpdatingProductRootTranslationAndVariantUrls_RecordsPendingHistoryFlags_AndCreatesZeroAutomaticRedirects()
    {
        var (root, variant) = await SeedProductAsync("Wool Coat", "wool-coat-v1", "charcoal-v1");

        // 1. Update ProductRoot.RootUrl
        var updateRoot = await _productService.UpdateProductRoot(root.Id, new UpdateProductRootDto
        {
            RootUrl = "wool-coat-v2"
        });
        updateRoot.Success.ShouldBeTrue();

        // 2. Save translated URL once, then change it to trigger LocalizedUrl history
        var saveTr1 = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = root.Id,
            Culture = "da-DK",
            RootName = "Uldfrakke",
            RootUrl = "uldfrakke-v1"
        });
        saveTr1.Success.ShouldBeTrue();

        var saveTr2 = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = root.Id,
            Culture = "da-DK",
            RootName = "Uldfrakke",
            RootUrl = "uldfrakke-v2"
        });
        saveTr2.Success.ShouldBeTrue();

        // 3. Update variant URL
        var updateVariant = await _productService.UpdateVariant(root.Id, variant.Id, new UpdateVariantDto
        {
            Url = "charcoal-v2"
        });
        updateVariant.Success.ShouldBeTrue();

        // CRITICAL INVARIANT: ZERO automatic 301/302 redirects created!
        var allRedirects = await _fixture.DbContext.UrlRedirects.AsNoTracking().ToListAsync();
        allRedirects.ShouldBeEmpty();

        // History records all 3 distinct URL changes as Pending
        var history = await _urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
        {
            ProductRootId = root.Id
        });
        history.Count.ShouldBe(3);
        history.ShouldAllBe(h => h.Resolution == ProductUrlChangeResolution.Pending);
        history.ShouldContain(h => h.ChangeKind == ProductUrlChangeKind.RootUrl && h.PreviousPath == "/wool-coat-v1" && h.NewPath == "/wool-coat-v2");
        history.ShouldContain(h => h.ChangeKind == ProductUrlChangeKind.LocalizedUrl && h.Culture == "da-DK" && h.PreviousPath == "/uldfrakke-v1" && h.NewPath == "/uldfrakke-v2");
        history.ShouldContain(h => h.ChangeKind == ProductUrlChangeKind.VariantUrl && h.ProductId == variant.Id && h.PreviousPath == "/wool-coat-v2/charcoal-v1" && h.NewPath == "/wool-coat-v2/charcoal-v2");

        // PendingUrlChangeCount is populated on both ProductRootDetailDto and ProductListItemDto
        var detail = await _productService.GetProductRootWithDetails(root.Id);
        detail.ShouldNotBeNull();
        detail.PendingUrlChangeCount.ShouldBe(3);

        var summaryPage = await _productService.QueryProductsSummary(new ProductQueryParameters
        {
            CurrentPage = 1,
            AmountPerPage = 20
        });
        var summaryItem = summaryPage.Items.FirstOrDefault(p => p.ProductRootId == root.Id);
        summaryItem.ShouldNotBeNull();
        summaryItem.PendingUrlChangeCount.ShouldBe(3);
    }

    [Fact]
    public async Task DismissSingleAndAllPendingUrlChanges_ClearsFlagsWithoutCreatingRedirects()
    {
        var (root, _) = await SeedProductAsync("Parka", "parka-1");

        await _productService.UpdateProductRoot(root.Id, new UpdateProductRootDto { RootUrl = "parka-2" });
        await _productService.UpdateProductRoot(root.Id, new UpdateProductRootDto { RootUrl = "parka-3" });

        var history = await _urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
        {
            ProductRootId = root.Id,
            Resolution = ProductUrlChangeResolution.Pending
        });
        history.Count.ShouldBe(2);

        // Dismiss first item
        var dismissOne = await _urlRedirectService.DismissProductUrlChangeAsync(new DismissProductUrlChangeParameters
        {
            HistoryId = history[0].Id,
            ResolvedBy = "Tester"
        });
        dismissOne.Success.ShouldBeTrue();
        dismissOne.ResultObject.ShouldBe(1);

        // Dismiss remaining via product-wide DismissAll
        var dismissAll = await _urlRedirectService.DismissProductUrlChangeAsync(new DismissProductUrlChangeParameters
        {
            ProductRootId = root.Id,
            ResolvedBy = "Tester"
        });
        dismissAll.Success.ShouldBeTrue();
        dismissAll.ResultObject.ShouldBe(1);

        var detail = await _productService.GetProductRootWithDetails(root.Id);
        detail!.PendingUrlChangeCount.ShouldBe(0);

        (await _fixture.DbContext.UrlRedirects.AsNoTracking().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ActivateRedirectFromHistory_PointsToCurrentLiveUrl_AndDeletingRedirectSafelyClearsFk()
    {
        var (root, _) = await SeedProductAsync("Trail Boot", "boot-a");

        // Multi-rename: boot-a -> boot-b -> boot-c (zero auto redirects!)
        await _productService.UpdateProductRoot(root.Id, new UpdateProductRootDto { RootUrl = "boot-b" });
        await _productService.UpdateProductRoot(root.Id, new UpdateProductRootDto { RootUrl = "boot-c" });

        var history = await _urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
        {
            ProductRootId = root.Id
        });
        var firstRename = history.Single(h => h.PreviousPath == "/boot-a");

        // Explicitly activate 301 from the earliest rename -> must target the CURRENT live URL /boot-c
        var activated = await _urlRedirectService.ActivateRedirectFromHistoryAsync(new ActivateRedirectFromHistoryParameters
        {
            HistoryId = firstRename.Id,
            StatusCode = 301,
            ActorName = "Merchant"
        });
        activated.Success.ShouldBeTrue();
        activated.ResultObject.ShouldNotBeNull();
        activated.ResultObject.SourcePath.ShouldBe("/boot-a");
        activated.ResultObject.TargetPath.ShouldBe("/boot-c");
        activated.ResultObject.StatusCode.ShouldBe(301);
        activated.ResultObject.IsFromHistory.ShouldBeTrue();

        var resolved = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
        {
            Path = "/boot-a"
        });
        resolved.ShouldNotBeNull();
        resolved.TargetPath.ShouldBe("/boot-c");
        resolved.StatusCode.ShouldBe(301);

        // Delete the redirect -> must null UrlRedirectId on history (NoAction FK safety) and transition to Dismissed
        var deleted = await _urlRedirectService.DeleteRedirectAsync(activated.ResultObject.Id);
        deleted.Success.ShouldBeTrue();

        var updatedHistory = await _urlRedirectService.GetProductUrlHistoryAsync(new GetProductUrlHistoryParameters
        {
            ProductRootId = root.Id
        });
        var refreshedFirst = updatedHistory.Single(h => h.Id == firstRename.Id);
        refreshedFirst.UrlRedirectId.ShouldBeNull();
        refreshedFirst.Resolution.ShouldBe(ProductUrlChangeResolution.Dismissed);
    }

    [Fact]
    public async Task ManualRedirects_FlattenChainsBothWays_AndPreventLoopsAndSelfRedirects()
    {
        // A -> B
        var r1 = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/step-a",
            TargetPath = "/step-b",
            StatusCode = 301
        });
        r1.Success.ShouldBeTrue();

        // B -> C should flatten upstream A -> C
        var r2 = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/step-b",
            TargetPath = "/step-c",
            StatusCode = 301
        });
        r2.Success.ShouldBeTrue();

        var resolvedA = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters { Path = "/step-a" });
        resolvedA.ShouldNotBeNull();
        resolvedA.TargetPath.ShouldBe("/step-c");

        // Adding X -> A should flatten downstream to X -> C immediately
        var r3 = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/step-x",
            TargetPath = "/step-a",
            StatusCode = 302
        });
        r3.Success.ShouldBeTrue();
        r3.ResultObject!.TargetPath.ShouldBe("/step-c");
        r3.ResultObject.StatusCode.ShouldBe(302);

        // Loop attempt C -> A must fail
        var loop = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/step-c",
            TargetPath = "/step-a",
            StatusCode = 301
        });
        loop.Success.ShouldBeFalse();

        // Self-redirect must fail
        var self = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/same-slug",
            TargetPath = "/same-slug/",
            StatusCode = 301
        });
        self.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ResolveRedirect_SupportsCulturePrecedence_LanguagePrefix_AndVariantSuffixFallback()
    {
        var (root, _) = await SeedProductAsync("Rain Jacket", "new-jacket", "red-xl");

        // Product-linked global fallback /old-jacket -> /new-jacket (supports variant suffix fallback)
        (await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/old-jacket",
            TargetPath = "/new-jacket",
            ProductRootId = root.Id,
            StatusCode = 301
        })).Success.ShouldBeTrue();

        // Non-product manual redirect should NOT wildcard-redirect arbitrary child paths
        (await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/about-old",
            TargetPath = "/about-new",
            StatusCode = 301
        })).Success.ShouldBeTrue();

        // Culture-specific da-dk override
        (await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/old-jacket",
            TargetPath = "/da/ny-jakke",
            Culture = "da-DK",
            ProductRootId = root.Id,
            StatusCode = 301
        })).Success.ShouldBeTrue();

        // Exact culture match wins
        var daMatch = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
        {
            Path = "/old-jacket",
            Culture = "da-DK"
        });
        daMatch.ShouldNotBeNull();
        daMatch.TargetPath.ShouldBe("/da/ny-jakke");

        // Product-linked variant suffix fallback preserves trailing variant segment
        var variantMatch = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
        {
            Path = "/old-jacket/red-xl",
            Culture = "en-US"
        });
        variantMatch.ShouldNotBeNull();
        variantMatch.TargetPath.ShouldBe("/new-jacket/red-xl");

        // Non-product manual redirect does not hijack unrelated child paths
        var nonProductChild = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
        {
            Path = "/about-old/team"
        });
        nonProductChild.ShouldBeNull();
    }

    [Fact]
    public async Task MultiStoreIsolation_UpgradeCompatibleNullStoreRows_AndAllStoresWriteProtection()
    {
        await _multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = await _multiStoreService.GetDefaultStoreAsync();
        defaultStore.ShouldNotBeNull();

        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "eu-store",
            DisplayName = "EU Store",
            StoreCurrencyCode = "EUR"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;

        // Simulate a legacy / single-store upgraded redirect row with StoreId == null
        var legacyRow = new UrlRedirect
        {
            StoreId = null,
            Culture = null,
            CultureKey = string.Empty,
            SourcePath = "/legacy-item",
            TargetPath = "/modern-item",
            StatusCode = 301
        };
        _fixture.DbContext.UrlRedirects.Add(legacyRow);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Default store resolves legacy StoreId == null redirect seamlessly
        var defaultResolved = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
        {
            Path = "/legacy-item",
            StoreId = defaultStore.Id,
            IsDefaultStore = true
        });
        defaultResolved.ShouldNotBeNull();
        defaultResolved.TargetPath.ShouldBe("/modern-item");

        // Store B does NOT inherit Store A / legacy StoreId == null redirects
        var storeBResolved = await _urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
        {
            Path = "/legacy-item",
            StoreId = storeB.Id,
            IsDefaultStore = false
        });
        storeBResolved.ShouldBeNull();

        // Creating a redirect inside Store B is scoped to Store B only
        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var createdInB = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
            {
                SourcePath = "/eu-old",
                TargetPath = "/eu-new",
                StatusCode = 301
            });
            createdInB.Success.ShouldBeTrue();
            createdInB.ResultObject!.StoreId.ShouldBe(storeB.Id);
        }

        // All Stores aggregate scope blocks mutations cleanly
        using (_storeContext.BeginAllStoresScope())
        {
            var blocked = await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
            {
                SourcePath = "/blocked-old",
                TargetPath = "/blocked-new",
                StatusCode = 301
            });
            blocked.Success.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task CsvImportAndExport_HandlesCreateSkipOverwriteErrors_AndNeutralizesCsvFormulas()
    {
        var csv = string.Join('\n',
        [
            "sourcePath,targetPath,statusCode,culture",
            "/csv-old-1,/csv-new-1,301,",
            "/csv-old-2,/csv-new-2,302,da-DK",
            "/bad-open,https://evil.example/steal,301,"
        ]);

        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
        {
            var import1 = await _urlRedirectService.ImportRedirectsCsvAsync(new ImportUrlRedirectsCsvParameters
            {
                CsvStream = stream,
                OverwriteExisting = false,
                ActorName = "Importer"
            });
            import1.Success.ShouldBeTrue();
            import1.ResultObject!.CreatedCount.ShouldBe(2);
            import1.ResultObject.UpdatedCount.ShouldBe(0);
            import1.ResultObject.SkippedCount.ShouldBe(0);
            import1.ResultObject.ErrorCount.ShouldBe(1);
        }

        // Re-import with OverwriteExisting = false skips duplicates; OverwriteExisting = true updates them
        var csv2 = "sourcePath,targetPath,statusCode,culture\n/csv-old-1,/csv-updated-1,302,\n";
        await using (var streamSkip = new MemoryStream(Encoding.UTF8.GetBytes(csv2)))
        {
            var skipResult = await _urlRedirectService.ImportRedirectsCsvAsync(new ImportUrlRedirectsCsvParameters
            {
                CsvStream = streamSkip,
                OverwriteExisting = false
            });
            skipResult.ResultObject!.SkippedCount.ShouldBe(1);
            skipResult.ResultObject.UpdatedCount.ShouldBe(0);
        }

        await using (var streamOverwrite = new MemoryStream(Encoding.UTF8.GetBytes(csv2)))
        {
            var overwriteResult = await _urlRedirectService.ImportRedirectsCsvAsync(new ImportUrlRedirectsCsvParameters
            {
                CsvStream = streamOverwrite,
                OverwriteExisting = true
            });
            overwriteResult.ResultObject!.UpdatedCount.ShouldBe(1);
        }

        // Export CSV with formula-like CreatedBy value and verify neutralization
        (await _urlRedirectService.CreateRedirectAsync(new CreateUrlRedirectParameters
        {
            SourcePath = "/formula-test",
            TargetPath = "/formula-target",
            StatusCode = 301,
            CreatedBy = "=CMD|' /C calc'!A0"
        })).Success.ShouldBeTrue();

        var exportedBytes = await _urlRedirectService.ExportRedirectsCsvAsync(new ExportUrlRedirectsCsvParameters());
        var exportedText = Encoding.UTF8.GetString(exportedBytes).TrimStart('\uFEFF');
        exportedText.ShouldContain("sourcePath,targetPath,statusCode,culture");
        exportedText.ShouldContain("/csv-old-1,/csv-updated-1,302");
        exportedText.ShouldContain("'=CMD|");
    }
}
