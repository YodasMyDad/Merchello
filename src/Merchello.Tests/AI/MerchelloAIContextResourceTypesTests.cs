using System.Reflection;
using System.Text.Json;
using Merchello.AI.Constants;
using Merchello.AI.ContextResources;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Contexts.ResourceTypes;
using Umbraco.AI.Core.EditableModels;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.AI;

[Collection("Integration Tests")]
public class MerchelloAIContextResourceTypesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public MerchelloAIContextResourceTypesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void AllContextResourceTypes_CanBeConstructedAsSingletons_AndDeclareNativePickerFields()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new Mock<IAIContextResourceTypeInfrastructure>().Object);

        // Register all Merchello services as Scoped to prove no singleton captures a scoped service.
        services.AddScoped(_ => new Mock<IMerchelloAIToolAuthorizer>().Object);
        services.AddScoped(_ => new Mock<IMerchelloStoreSettingsService>().Object);
        services.AddScoped(_ => new Mock<IProductService>().Object);
        services.AddScoped(_ => new Mock<IProductCollectionService>().Object);
        services.AddScoped(_ => new Mock<IWarehouseService>().Object);
        services.AddScoped(_ => new Mock<IMarketService>().Object);

        var aiAssembly = typeof(MerchelloStoreContextResourceType).Assembly;
        var resourceTypes = aiAssembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IAIContextResourceType).IsAssignableFrom(t))
            .ToList();

        resourceTypes.Count.ShouldBe(3);

        foreach (var type in resourceTypes)
        {
            services.AddSingleton(type);
        }

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var resolved = resourceTypes.Select(t => (IAIContextResourceType)provider.GetRequiredService(t)).ToList();
        resolved.Select(r => r.Id).ShouldBe(
            [
                MerchelloAIConstants.ContextResourceTypes.MerchelloStore,
                MerchelloAIConstants.ContextResourceTypes.MerchelloProduct,
                MerchelloAIConstants.ContextResourceTypes.MerchelloCollection
            ],
            ignoreOrder: true);

        // Verify each settings type uses a native Merchello picker (no raw GUID text boxes)
        typeof(MerchelloStoreContextResourceSettings)
            .GetProperty(nameof(MerchelloStoreContextResourceSettings.StoreId))!
            .GetCustomAttribute<AIFieldAttribute>()!.EditorUiAlias
            .ShouldBe(MerchelloAIConstants.EditorUiAliases.StorePicker);

        typeof(MerchelloProductContextResourceSettings)
            .GetProperty(nameof(MerchelloProductContextResourceSettings.ProductRootId))!
            .GetCustomAttribute<AIFieldAttribute>()!.EditorUiAlias
            .ShouldBe(MerchelloAIConstants.EditorUiAliases.ProductRootPicker);

        typeof(MerchelloCollectionContextResourceSettings)
            .GetProperty(nameof(MerchelloCollectionContextResourceSettings.CollectionId))!
            .GetCustomAttribute<AIFieldAttribute>()!.EditorUiAlias
            .ShouldBe(MerchelloAIConstants.EditorUiAliases.CollectionPicker);
    }

    [Fact]
    public async Task StoreProductAndCollectionContextResources_EnforceRbac_AndSanitizeLlmOutput()
    {
        var infra = new Mock<IAIContextResourceTypeInfrastructure>().Object;
        var productRootId = Guid.NewGuid();
        var collectionId = Guid.NewGuid();

        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings.Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreConfigurationDto
            {
                Store = new StoreConfigurationStorePanelDto
                {
                    Name = "Acme Flagship",
                    WebsiteUrl = "https://acme.example.com",
                    DisplayPricesIncTax = true,
                    LowStockThreshold = 5
                }
            });
        storeSettings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "GBP", DefaultShippingCountry = "GB" }
            });

        var warehouseService = new Mock<IWarehouseService>();
        warehouseService.Setup(w => w.GetWarehouses(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Warehouse { Id = Guid.NewGuid(), Name = "London Hub", Code = "LON" }]);

        var dummyStripeSecret = string.Concat("sk_", "live_", "1234567890abcdefghijklmnop");
        var productService = new Mock<IProductService>();
        productService.Setup(p => p.GetProductRootWithDetails(productRootId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductRootDetailDto
            {
                Id = productRootId,
                RootName = "Wool Coat",
                Description = $"Warm coat with {dummyStripeSecret} secret",
                ProductTypeName = "Apparel",
                TaxGroupName = "Standard VAT",
                Variants =
                [
                    new ProductVariantDto { Id = Guid.NewGuid(), Name = "Medium", Sku = "COAT-M", Price = 199.50m, CanPurchase = true }
                ]
            });
        productService.Setup(p => p.QueryProductsSummary(It.IsAny<ProductQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaginatedList<ProductListItemDto>(
                [new ProductListItemDto { ProductRootId = productRootId, RootName = "Wool Coat", Sku = "COAT-M", Price = 199.50m, VariantCount = 1 }],
                1, 1, 20));

        var collectionService = new Mock<IProductCollectionService>();
        collectionService.Setup(c => c.GetCollection(collectionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductCollection { Id = collectionId, Name = "Winter Collection" });

        // 1. Denied user receives null data from all 3 resource types
        var denyAuth = new Mock<IMerchelloAIToolAuthorizer>();
        denyAuth.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(false);
        var denyServices = new ServiceCollection();
        denyServices.AddScoped(_ => denyAuth.Object);
        await using var denySp = denyServices.BuildServiceProvider();
        var denyScopeFactory = denySp.GetRequiredService<IServiceScopeFactory>();

        ((await new MerchelloStoreContextResourceType(infra, denyScopeFactory)
            .ResolveDataAsync(new MerchelloStoreContextResourceSettings(), CancellationToken.None))).ShouldBeNull();
        ((await new MerchelloProductContextResourceType(infra, denyScopeFactory)
            .ResolveDataAsync(new MerchelloProductContextResourceSettings { ProductRootId = productRootId.ToString() }, CancellationToken.None))).ShouldBeNull();
        ((await new MerchelloCollectionContextResourceType(infra, denyScopeFactory)
            .ResolveDataAsync(new MerchelloCollectionContextResourceSettings { CollectionId = collectionId.ToString() }, CancellationToken.None))).ShouldBeNull();

        // 2. Authorized user gets sanitized Markdown output with untrusted boundaries and secret redaction
        var allowAuth = new Mock<IMerchelloAIToolAuthorizer>();
        allowAuth.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        allowAuth.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var allowServices = new ServiceCollection();
        allowServices.AddScoped(_ => allowAuth.Object);
        allowServices.AddScoped(_ => storeSettings.Object);
        allowServices.AddScoped(_ => warehouseService.Object);
        allowServices.AddScoped(_ => productService.Object);
        allowServices.AddScoped(_ => collectionService.Object);
        await using var allowSp = allowServices.BuildServiceProvider();
        var allowScopeFactory = allowSp.GetRequiredService<IServiceScopeFactory>();

        var storeRes = new MerchelloStoreContextResourceType(infra, allowScopeFactory);
        var storeData = await storeRes.ResolveDataAsync(new MerchelloStoreContextResourceSettings(), CancellationToken.None);
        storeData.ShouldNotBeNull();
        var storeMarkdown = ((IAIContextResourceType)storeRes).FormatDataForLlm(storeData);
        storeMarkdown.ShouldContain("Acme Flagship");
        storeMarkdown.ShouldContain("GBP");
        storeMarkdown.ShouldContain("London Hub (LON)");
        storeMarkdown.ShouldContain("<untrusted>");

        var productRes = new MerchelloProductContextResourceType(infra, allowScopeFactory);
        var productData = await productRes.ResolveDataAsync(
            new MerchelloProductContextResourceSettings { ProductRootId = productRootId.ToString() },
            CancellationToken.None);
        productData.ShouldNotBeNull();
        var productMarkdown = ((IAIContextResourceType)productRes).FormatDataForLlm(productData);
        productMarkdown.ShouldContain("Wool Coat");
        productMarkdown.ShouldContain("COAT-M");
        productMarkdown.ShouldNotContain(dummyStripeSecret);

        var collectionRes = new MerchelloCollectionContextResourceType(infra, allowScopeFactory);
        var collectionData = await collectionRes.ResolveDataAsync(
            new MerchelloCollectionContextResourceSettings { CollectionId = collectionId.ToString() },
            CancellationToken.None);
        collectionData.ShouldNotBeNull();
        var collectionMarkdown = ((IAIContextResourceType)collectionRes).FormatDataForLlm(collectionData);
        collectionMarkdown.ShouldContain("Winter Collection");
        collectionMarkdown.ShouldContain("Wool Coat");
    }

    [Fact]
    public async Task ACollectionOfAStoreWithItsOwnCatalogue_NamesAllProductsOfTheStore_NotOnlyThoseThatAreListed()
    {
        var catalogue = _fixture.CreateDataBuilder();
        var collection = catalogue.CreateProductCollection("Winter Collection");
        var taxGroup = catalogue.CreateTaxGroup();
        var coats = Enumerable.Range(1, 6).Select(number =>
        {
            var root = catalogue.CreateProductRoot($"Coat {number}", taxGroup);
            root.Collections.Add(collection);
            catalogue.CreateProduct($"Coat {number}", root, price: 100m);
            return root;
        }).ToList();
        await catalogue.SaveChangesAsync();

        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        var store = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "outlet", DisplayName = "Outlet" })).ResultObject.ShouldNotBeNull();
        (await stores.SetStoreProductsAsync(store.Id, restrictCatalogToAssignedProducts: true, coats.Take(4).Select(c => c.Id).ToList())).Success.ShouldBeTrue();

        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer.Object);
        services.AddScoped(_ => _fixture.GetService<IMerchelloStoreSettingsService>());
        services.AddScoped(_ => _fixture.GetService<IProductService>());
        services.AddScoped(_ => _fixture.GetService<IProductCollectionService>());
        services.AddScoped(_ => _fixture.GetService<IStoreContext>());
        services.AddScoped(_ => _fixture.GetService<IMerchelloMultiStoreService>());
        await using var provider = services.BuildServiceProvider();
        var resource = new MerchelloCollectionContextResourceType(
            new Mock<IAIContextResourceTypeInfrastructure>().Object,
            provider.GetRequiredService<IServiceScopeFactory>());

        using (_fixture.GetService<IStoreContext>().BeginScope(store.Id, store.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var data = (await resource.ResolveDataAsync(
                new MerchelloCollectionContextResourceSettings { CollectionId = collection.Id.ToString(), MaxProducts = 3 },
                CancellationToken.None)).ShouldNotBeNull();

            data.Products.Count.ShouldBe(3);
            data.TotalProducts.ShouldBe(4);
        }
    }

    [Fact]
    public async Task StoreScopedAITools_HonorExplicitStoreKey_AndRejectUnauthorizedOrUnknownStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productService = _fixture.GetService<IProductService>();
        var customerService = _fixture.GetService<ICustomerService>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var discountService = _fixture.GetService<Core.Discounts.Services.Interfaces.IDiscountService>();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Flagship",
            StoreKey = "uk-flagship",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        // Build a store-context-aware IMerchelloStoreSettingsService so we prove IStoreContext.BeginScope switched stores
        var observedStoreKeys = new List<string>();
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                observedStoreKeys.Add(storeContext.CurrentStoreKey);
                var activeStore = await multiStoreService.GetStoreByKeyAsync(storeContext.CurrentStoreKey, ct);
                return new StoreConfigurationDto
                {
                    Store = new StoreConfigurationStorePanelDto
                    {
                        Name = activeStore?.DisplayName ?? "Default Store",
                        WebsiteUrl = "https://uk.example.com",
                        DisplayPricesIncTax = true,
                        LowStockThreshold = 5
                    }
                };
            });
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                var activeStore = await multiStoreService.GetStoreByKeyAsync(storeContext.CurrentStoreKey, ct);
                return new MerchelloStoreRuntimeSettings
                {
                    Merchello = new MerchelloSettings
                    {
                        StoreCurrencyCode = activeStore?.StoreCurrencyCode ?? "USD",
                        DefaultShippingCountry = activeStore?.DefaultShippingCountry ?? "US"
                    }
                };
            });

        // Allow access to UK store only for this test user
        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(ukStore.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.Is<Guid>(id => id != ukStore.Id), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer.Object);
        services.AddScoped(_ => storeContext);
        services.AddScoped(_ => multiStoreService);
        services.AddScoped(_ => storeSettingsMock.Object);
        services.AddScoped(_ => productService);
        services.AddScoped(_ => customerService);
        services.AddScoped(_ => warehouseService);
        services.AddScoped(_ => discountService);
        await using var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();

        IAITool overviewTool = new GetStoreOverviewTool(scopeFactory);

        // 1. Explicit storeKey ("uk-flagship") switches scope and returns GBP store settings
        var byKey = JsonSerializer.SerializeToElement(
            await overviewTool.ExecuteAsync(new StoreScopedToolArgs(StoreKey: "uk-flagship"), CancellationToken.None));
        byKey.GetProperty("storeCurrencyCode").GetString().ShouldBe("GBP");
        byKey.GetProperty("storeName").GetString().ShouldBe("UK Flagship");
        storeContext.CurrentStoreKey.ShouldBe("default");

        // 2. Explicit store GUID also works
        var byId = JsonSerializer.SerializeToElement(
            await overviewTool.ExecuteAsync(new StoreScopedToolArgs(StoreKey: ukStore.Id.ToString()), CancellationToken.None));
        byId.GetProperty("storeCurrencyCode").GetString().ShouldBe("GBP");
        observedStoreKeys.ShouldBe(["uk-flagship", "uk-flagship"]);

        // 3. Unknown store key returns clear NotFound error
        var unknown = JsonSerializer.SerializeToElement(
            await overviewTool.ExecuteAsync(new StoreScopedToolArgs(StoreKey: "does-not-exist"), CancellationToken.None));
        unknown.GetProperty("error").GetString()!.ShouldContain("was not found");

        // 4. Unauthorized default store is rejected
        var denied = JsonSerializer.SerializeToElement(
            await overviewTool.ExecuteAsync(new StoreScopedToolArgs(StoreKey: "default"), CancellationToken.None));
        denied.GetProperty("error").GetString()!.ShouldContain("Unauthorized");
    }
}
