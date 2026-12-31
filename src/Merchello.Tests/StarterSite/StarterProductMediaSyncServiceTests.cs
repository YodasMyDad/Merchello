using System.Reflection;
using Merchello.Controllers;
using Merchello.Core.Data;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Site.Shared.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.StarterSite;

/// <summary>
/// The job that gives the sample products their photos must leave every other product alone.
/// </summary>
[Collection("Integration Tests")]
public class StarterProductMediaSyncServiceTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly InMemoryKeyValueService _keyValues = new();
    private readonly HttpContextAccessor _httpContext = new();
    private StarterProductLedger _ledger;
    private Action? _whenPhotosAreImported;

    public StarterProductMediaSyncServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _ledger = new StarterProductLedger(_keyValues);
    }

    [Theory]
    [InlineData("Pink Dress", "PINK-DRESS")]
    [InlineData("Stainless Steel Bottle", "BOTTLE-1")]
    [InlineData("Classic Cotton Tee", "CLASSIC-COTTON-TEE")]
    public async Task MerchantProduct_KeepsItsPicturesAndOptions(string name, string sku)
    {
        var id = await CreateMerchantProductAsync(name, sku);

        await RunJobAsync();

        await ShouldBeUntouchedAsync(id);
    }

    [Theory]
    [InlineData(typeof(SeedDataApiController))]
    [InlineData(typeof(SetupApiController))]
    public async Task SampleProducts_GetTheirPhotosAndKeepTheirOptions(Type installer)
    {
        await InstallSampleDataAsync(installer);
        var before = await LoadAllAsync();
        before.ShouldNotBeEmpty();
        before.ShouldAllBe(r => r.RootImages.Count == 0);

        await RunJobAsync();

        var after = await LoadAllAsync();
        after.ShouldAllBe(r => r.RootImages.Count == 1);
        var tee = after.Single(r => r.RootName == "Classic Cotton T-Shirt");
        tee.Products.Count.ShouldBe(12);
        tee.Products.ShouldAllBe(p => p.Images.Count == 1);
        tee.Products.SelectMany(p => p.Images).Distinct().Count().ShouldBe(3);
        Options(after).ShouldBe(Options(before));
    }

    [Fact]
    public async Task MerchantProduct_WithTheNameOfAStarterProduct_IsLeftAlone()
    {
        await InstallSampleDataAsync();
        var id = await CreateMerchantProductAsync("Classic Cotton T-Shirt", "MY-TEE", typeof(ProductsApiController));

        await RunJobAsync();

        await ShouldBeUntouchedAsync(id);
    }

    [Fact]
    public async Task ClearedPictures_StayClearedAfterARestart()
    {
        await InstallSampleDataAsync();
        await RunJobAsync();
        var id = await FindAsync("Ceramic Coffee Mug");
        await ClearPicturesAsync(id);

        Restart();
        await RunJobAsync();

        await ShouldHaveNoPicturesAsync(id);
    }

    [Fact]
    public async Task StarterProduct_SavedByTheMerchantBeforeTheJobRuns_IsLeftAlone()
    {
        await InstallSampleDataAsync();
        var id = await FindAsync("Ceramic Coffee Mug");
        await ClearPicturesAsync(id);

        Restart();
        await RunJobAsync();

        await ShouldHaveNoPicturesAsync(id);
        (await LoadAsync(await FindAsync("Canvas Tote Bag"))).RootImages.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task StarterProduct_SavedByTheMerchantWhileTheJobRuns_IsLeftAlone()
    {
        await InstallSampleDataAsync();
        var id = await FindAsync("Ceramic Coffee Mug");
        _whenPhotosAreImported = () => ClearPicturesAsync(id).GetAwaiter().GetResult();

        await RunJobAsync();

        await ShouldHaveNoPicturesAsync(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StarterProduct_WithAnotherDefaultVariantChosenByTheMerchant_IsLeftAlone(bool whileTheJobRuns)
    {
        await InstallSampleDataAsync();
        var id = await FindAsync("Ceramic Coffee Mug");
        var other = (await LoadAsync(id)).Products.First(p => !p.Default).Id;
        async Task ChooseAsync()
        {
            using var scope = _fixture.CreateScope();
            (await Products(scope).SetDefaultVariant(other)).Success.ShouldBeTrue();
        }

        if (whileTheJobRuns)
        {
            _whenPhotosAreImported = () => ChooseAsync().GetAwaiter().GetResult();
        }
        else
        {
            await ChooseAsync();
        }

        await RunJobAsync();
        _whenPhotosAreImported = null;
        await RunJobAsync();

        await ShouldHaveNoPicturesAsync(id);
        (await LoadAsync(await FindAsync("Canvas Tote Bag"))).RootImages.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task SampleDataInstalledThroughAnotherServer_GetsItsPhotos()
    {
        var schedulingServer = _ledger;
        schedulingServer.MayHaveWaitingProducts.ShouldBeFalse();
        _ledger = new StarterProductLedger(_keyValues);
        await InstallSampleDataAsync();

        _ledger = schedulingServer;
        _ledger.MayHaveWaitingProducts.ShouldBeTrue();
        await RunJobAsync();

        (await LoadAllAsync()).ShouldAllBe(r => r.RootImages.Count == 1);
        _ledger.MayHaveWaitingProducts.ShouldBeFalse();
    }

    [Fact]
    public async Task ShopFromBeforeTheLedger_IsNotTouched()
    {
        // The sample data of an older version left no record, so its products cannot be told from the merchant's.
        await InstallSampleDataAsync(installer: null);

        await RunJobAsync();

        (await LoadAllAsync()).ShouldAllBe(r => r.RootImages.Count == 0 && r.Products.All(p => p.Images.Count == 0));
    }

    [Fact]
    public async Task FailedImport_IsTriedAgain()
    {
        await InstallSampleDataAsync();
        _whenPhotosAreImported = () => throw new IOException("The media folder is locked.");
        await Should.ThrowAsync<IOException>(RunJobAsync);
        _ledger.MayHaveWaitingProducts.ShouldBeTrue();

        _whenPhotosAreImported = null;
        await RunJobAsync();

        (await LoadAllAsync()).ShouldAllBe(r => r.RootImages.Count == 1);
    }

    private async Task InstallSampleDataAsync(Type? installer)
    {
        using var scope = _fixture.CreateScope();
        _httpContext.HttpContext = installer != null ? Request(installer) : null;
        var seeder = ActivatorUtilities.CreateInstance<DbSeeder>(
            scope.ServiceProvider,
            Products(scope),
            new ProductFilterService(
                scope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                new ProductFilterGroupFactory(),
                new ProductFilterFactory(),
                NullLogger<ProductFilterService>.Instance),
            Mock.Of<ISupplierService>());
        await seeder.SeedAsync(StoreMode.Simple);
        _httpContext.HttpContext = null;
    }

    private Task InstallSampleDataAsync() => InstallSampleDataAsync(typeof(SeedDataApiController));

    private static DefaultHttpContext Request(Type controller)
    {
        var context = new DefaultHttpContext();
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(
            new ControllerActionDescriptor { ControllerTypeInfo = controller.GetTypeInfo() }), controller.Name));
        return context;
    }

    /// <summary>The real product service, with the starter site's handler listening.</summary>
    private IProductService Products(IServiceScope scope) => ActivatorUtilities.CreateInstance<ProductService>(
        scope.ServiceProvider,
        new ProductNotificationForwarder(new StarterProductTracker(_ledger, _httpContext, NullLogger<StarterProductTracker>.Instance)));

    private void Restart() => _ledger = new StarterProductLedger(_keyValues);

    private async Task ClearPicturesAsync(Guid id)
    {
        using var scope = _fixture.CreateScope();
        var products = Products(scope);
        (await products.UpdateProductRoot(id, new UpdateProductRootDto { RootImages = [] })).Success.ShouldBeTrue();
        foreach (var variant in (await LoadAsync(id)).Products)
        {
            (await products.UpdateVariant(id, variant.Id, new UpdateVariantDto { Images = [] })).Success.ShouldBeTrue();
        }
    }

    private async Task ShouldHaveNoPicturesAsync(Guid id)
    {
        var root = await LoadAsync(id);
        root.RootImages.ShouldBeEmpty();
        root.Products.ShouldAllBe(p => p.Images.Count == 0);
    }

    private async Task<Guid> FindAsync(string name) => (await LoadAllAsync()).Single(r => r.RootName == name).Id;

    private async Task<List<ProductRoot>> LoadAllAsync()
    {
        List<ProductRoot> roots = [];
        await using var db = _fixture.CreateDbContext();
        foreach (var id in await db.RootProducts.Select(r => r.Id).ToListAsync())
        {
            roots.Add(await LoadAsync(id));
        }

        return roots;
    }

    private static List<string> Options(IEnumerable<ProductRoot> roots) => roots
        .SelectMany(r => r.ProductOptions.SelectMany(o => o.ProductOptionValues.Select(v =>
            $"{r.Id} {o.Id} {o.Name} {o.OptionUiAlias} {v.Id} {v.Name} {v.HexValue}")))
        .Order()
        .ToList();

    private async Task<Guid> CreateMerchantProductAsync(string name, string sku, Type? controller = null)
    {
        var data = _fixture.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup();
        var type = data.CreateProductType();
        await _fixture.DbContext.SaveChangesAsync();

        using var scope = _fixture.CreateScope();
        _httpContext.HttpContext = controller != null ? Request(controller) : null;
        var products = Products(scope);
        var created = await products.CreateProductRoot(new CreateProductRootDto
        {
            RootName = name,
            TaxGroupId = taxGroup.Id,
            ProductTypeId = type.Id,
            DefaultVariant = new CreateVariantDto { Name = name, Sku = sku, Price = 20m }
        });
        created.Success.ShouldBeTrue();
        var options = await products.SaveProductOptions(created.ResultObject!.Id,
        [
            Dropdown("Color", "color", "Black", "White"),
            // Sizes the sample data does not use: SKUs are made from the name and the values, and must be unique
            Dropdown("Size", "size", "XXS", "XXXL")
        ]);
        options.Success.ShouldBeTrue(string.Join(" ", options.Messages.Select(m => m.Message)));
        return created.ResultObject.Id;
    }

    private static SaveProductOptionDto Dropdown(string name, string alias, params string[] values) => new()
    {
        Name = name,
        Alias = alias,
        OptionTypeAlias = alias,
        OptionUiAlias = "dropdown",
        IsVariant = true,
        Values = values.Select((v, i) => new SaveOptionValueDto { Name = v, SortOrder = i }).ToList()
    };

    private async Task ShouldBeUntouchedAsync(Guid id)
    {
        var root = await LoadAsync(id);
        root.RootImages.ShouldBeEmpty();
        root.Products.ShouldAllBe(p => p.Images.Count == 0 && !p.ExcludeRootProductImages);
        root.ProductOptions.ShouldAllBe(o => o.OptionUiAlias == "dropdown");
        root.ProductOptions.SelectMany(o => o.ProductOptionValues).ShouldAllBe(v => v.HexValue == null);
    }

    private async Task<ProductRoot> LoadAsync(Guid id)
    {
        using var scope = _fixture.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IProductService>()
            .GetProductRoot(id, includeProducts: true)).ShouldNotBeNull();
    }

    private async Task RunJobAsync()
    {
        using var job = new StarterProductMediaSyncService(
            ScopeFactory(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<IWebHostEnvironment>(e =>
                e.WebRootPath == Path.Combine(RepositoryRoot.Path, "src", "Merchello.Site", "wwwroot")),
            _ledger,
            NullLogger<StarterProductMediaSyncService>.Instance);
        await job.TryAttachStarterMediaAsync();
    }

    private IServiceScopeFactory ScopeFactory()
    {
        // The fixture's own services, plus a media library that already holds the bundled photos.
        var services = new Mock<IServiceProvider>();
        var scope = _fixture.CreateScope();
        services.Setup(s => s.GetService(It.IsAny<Type>())).Returns((Type t) => scope.ServiceProvider.GetService(t));
        services.Setup(s => s.GetService(typeof(IProductService))).Returns(Products(scope));
        services.Setup(s => s.GetService(typeof(IKeyValueService))).Returns(_keyValues);
        services.Setup(s => s.GetService(typeof(IMediaService))).Returns(MediaLibrary());
        services.Setup(s => s.GetService(typeof(MediaFileManager))).Returns(new MediaFileManager(
            Mock.Of<IFileSystem>(),
            Mock.Of<IMediaPathScheme>(),
            NullLogger<MediaFileManager>.Instance,
            Mock.Of<IShortStringHelper>(),
            Mock.Of<IServiceProvider>(),
            new Lazy<Umbraco.Cms.Core.Scoping.ICoreScopeProvider>(() => Mock.Of<Umbraco.Cms.Core.Scoping.ICoreScopeProvider>())));
        services.Setup(s => s.GetService(typeof(MediaUrlGeneratorCollection))).Returns(new MediaUrlGeneratorCollection(() => []));
        services.Setup(s => s.GetService(typeof(IShortStringHelper))).Returns(Mock.Of<IShortStringHelper>());
        services.Setup(s => s.GetService(typeof(IContentTypeBaseServiceProvider))).Returns(Mock.Of<IContentTypeBaseServiceProvider>());

        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(Mock.Of<IServiceScope>(s => s.ServiceProvider == services.Object));
        return factory.Object;
    }

    private IMediaService MediaLibrary()
    {
        var folder = Mock.Of<IMedia>(m =>
            m.Id == 5 && m.Name == "Starter Products" && m.ContentType == Mock.Of<ISimpleContentType>(t => t.Alias == "Folder"));
        var photos = Directory
            .GetFiles(Path.Combine(RepositoryRoot.Path, "src", "Merchello.Site", "wwwroot", "images", "starter", "products"))
            .Select(f => Mock.Of<IMedia>(m => m.Key == Guid.NewGuid() && m.Name == Path.GetFileNameWithoutExtension(f)))
            .ToList();
        var media = new Mock<IMediaService>();
        media.Setup(m => m.GetRootMedia()).Callback(() => _whenPhotosAreImported?.Invoke()).Returns([folder]);
        var total = (long)photos.Count;
        media.Setup(m => m.GetPagedChildren(5, 0, 500, out total, It.IsAny<Umbraco.Cms.Core.Persistence.Querying.IQuery<IMedia>?>(), It.IsAny<Ordering?>()))
            .Returns(photos);
        return media.Object;
    }
}
