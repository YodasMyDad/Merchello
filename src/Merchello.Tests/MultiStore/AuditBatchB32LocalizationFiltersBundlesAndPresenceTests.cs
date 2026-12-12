using System.Security.Claims;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Upsells.Models;
using Merchello.Presence;
using Merchello.Presence.Models;
using Merchello.Presence.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

[Collection("Integration Tests")]
public class AuditBatchB32LocalizationFiltersBundlesAndPresenceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IStoreContext _storeContext;
    private readonly ICatalogLocalizationService _localizationService;
    private readonly IProductFilterService _filterService;
    private readonly IProductBundleService _bundleService;

    public AuditBatchB32LocalizationFiltersBundlesAndPresenceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        _storeContext = _fixture.GetService<IStoreContext>();
        _localizationService = _fixture.GetService<ICatalogLocalizationService>();
        _filterService = new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            NullLogger<ProductFilterService>.Instance,
            storeContext: _storeContext,
            multiStoreService: _multiStoreService);
        _bundleService = _fixture.GetService<IProductBundleService>();
    }

    [Fact]
    public async Task S02_04_CatalogLocalizationService_BlocksCrossStoreEmailProductAndShippingTranslations()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b",
            DisplayName = "Store B"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var warehouseA = builder.CreateWarehouse("Warehouse A", "US");
        var warehouseB = builder.CreateWarehouse("Warehouse B", "GB");
        var shippingOptionA = builder.CreateShippingOption("Store A Express", warehouseA, fixedCost: 10m);
        var shippingOptionB = builder.CreateShippingOption("Store B Standard", warehouseB, fixedCost: 5m);
        var rootA = builder.CreateProductRoot("Store A Exclusive", taxGroup);
        rootA.RootUrl = "store-a-exclusive";
        var rootB = builder.CreateProductRoot("Store B Product", taxGroup);
        rootB.RootUrl = "store-b-product";
        await builder.SaveChangesAsync();

        var emailA = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = defaultStore.Id,
            Name = "Store A Order Confirmation",
            Topic = "order.created",
            SubjectExpression = "Store A Subject",
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{invoice.billingAddress.email}}",
            Enabled = true
        };
        var emailB = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            Name = "Store B Order Confirmation",
            Topic = "order.created",
            SubjectExpression = "Store B Subject",
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{invoice.billingAddress.email}}",
            Enabled = true
        };
        _fixture.DbContext.EmailConfigurations.AddRange(emailA, emailB);
        await _fixture.DbContext.SaveChangesAsync();

        (await _multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootB.Id])).Success.ShouldBeTrue();
        (await _multiStoreService.SetStoreWarehousesAsync(storeB.Id, restrictWarehousesToAssigned: true, [warehouseB.Id])).Success.ShouldBeTrue();

        // Seed Store A translations in Store A scope
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            (await _localizationService.SaveEmailTranslationAsync(new EmailConfigurationTranslationDto
            {
                EmailConfigurationId = emailA.Id,
                Culture = "fr-FR",
                SubjectExpression = "Store A Original FR Subject",
                BodyTemplate = "<p>Store A FR</p>"
            })).Success.ShouldBeTrue();

            (await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
            {
                ProductRootId = rootA.Id,
                Culture = "fr-FR",
                RootName = "Produit A FR",
                RootUrl = "produit-a-fr"
            })).Success.ShouldBeTrue();

            (await _localizationService.SaveShippingOptionTranslationAsync(new SimpleEntityTranslationDto
            {
                EntityId = shippingOptionA.Id,
                Culture = "fr-FR",
                Name = "Livraison A FR"
            })).Success.ShouldBeTrue();
        }

        // Act as restricted Store B
        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            // Email translation IDOR blocked
            (await _localizationService.GetEmailTranslationAsync(emailA.Id, "fr-FR")).ShouldBeNull();
            var emailTamper = await _localizationService.SaveEmailTranslationAsync(new EmailConfigurationTranslationDto
            {
                EmailConfigurationId = emailA.Id,
                Culture = "fr-FR",
                SubjectExpression = "PHISHING SUBJECT",
                BodyTemplate = "<p>evil</p>"
            });
            emailTamper.Success.ShouldBeFalse();
            emailTamper.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Product translation IDOR blocked across all read/write/routing helpers
            (await _localizationService.GetProductRootTranslationAsync(rootA.Id, "fr-FR")).ShouldBeNull();
            (await _localizationService.GetTranslatedCulturesForProductRootAsync(rootA.Id)).ShouldBeEmpty();
            (await _localizationService.ResolveProductRootIdByLocalizedUrlAsync("fr-FR", "produit-a-fr")).ShouldBeNull();
            (await _localizationService.GetAlternateUrlsForProductRootAsync(rootA.Id, rootA.RootUrl)).ShouldBeEmpty();
            var productTamper = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
            {
                ProductRootId = rootA.Id,
                Culture = "fr-FR",
                RootName = "Hacked Product"
            });
            productTamper.Success.ShouldBeFalse();
            productTamper.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Shipping option translation IDOR blocked
            (await _localizationService.GetShippingOptionTranslationAsync(shippingOptionA.Id, "fr-FR")).ShouldBeNull();
            var shipTamper = await _localizationService.SaveShippingOptionTranslationAsync(new SimpleEntityTranslationDto
            {
                EntityId = shippingOptionA.Id,
                Culture = "fr-FR",
                Name = "Hacked Shipping"
            });
            shipTamper.Success.ShouldBeFalse();
            shipTamper.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Store B CAN read & save its own email, product, and shipping option translations
            (await _localizationService.SaveEmailTranslationAsync(new EmailConfigurationTranslationDto
            {
                EmailConfigurationId = emailB.Id,
                Culture = "fr-FR",
                SubjectExpression = "Store B FR Subject"
            })).Success.ShouldBeTrue();
            (await _localizationService.GetEmailTranslationAsync(emailB.Id, "fr-FR"))!.SubjectExpression.ShouldBe("Store B FR Subject");

            (await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
            {
                ProductRootId = rootB.Id,
                Culture = "fr-FR",
                RootName = "Produit B FR",
                RootUrl = "produit-b-fr"
            })).Success.ShouldBeTrue();
            (await _localizationService.GetProductRootTranslationAsync(rootB.Id, "fr-FR"))!.RootName.ShouldBe("Produit B FR");

            (await _localizationService.SaveShippingOptionTranslationAsync(new SimpleEntityTranslationDto
            {
                EntityId = shippingOptionB.Id,
                Culture = "fr-FR",
                Name = "Livraison B FR"
            })).Success.ShouldBeTrue();
            (await _localizationService.GetShippingOptionTranslationAsync(shippingOptionB.Id, "fr-FR"))!.Name.ShouldBe("Livraison B FR");
        }

        // Verify Store A translations remain completely intact
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            (await _localizationService.GetEmailTranslationAsync(emailA.Id, "fr-FR"))!.SubjectExpression.ShouldBe("Store A Original FR Subject");
            (await _localizationService.GetProductRootTranslationAsync(rootA.Id, "fr-FR"))!.RootName.ShouldBe("Produit A FR");
            (await _localizationService.GetShippingOptionTranslationAsync(shippingOptionA.Id, "fr-FR"))!.Name.ShouldBe("Livraison A FR");
        }
    }

    [Fact]
    public async Task S02_04_ProductFilterService_And_ProductBundleService_BlockCrossStoreProductsAndComponents()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-catalog",
            DisplayName = "Store B Catalog"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var collection = builder.CreateProductCollection("Shared Collection");
        var rootA = builder.CreateProductRoot("Store A Secret Root", taxGroup);
        rootA.Collections.Add(collection);
        var variantA = builder.CreateProduct("Store A Secret SKU", rootA, price: 250m);
        variantA.CostOfGoods = 42.50m;
        variantA.AvailableForPurchase = true;
        variantA.CanPurchase = true;

        var rootB = builder.CreateProductRoot("Store B Bundle Root", taxGroup);
        rootB.Collections.Add(collection);
        var variantB = builder.CreateProduct("Store B Bundle SKU", rootB, price: 100m);
        variantB.AvailableForPurchase = true;
        variantB.CanPurchase = true;

        var rootBComp = builder.CreateProductRoot("Store B Component Root", taxGroup);
        var variantBComp = builder.CreateProduct("Store B Component SKU", rootBComp, price: 30m);
        variantBComp.CostOfGoods = 12m;
        await builder.SaveChangesAsync();

        var groupResult = await _filterService.CreateFilterGroup("Material");
        groupResult.Success.ShouldBeTrue();
        var filterAResult = await _filterService.CreateFilter(new Core.Products.Services.Parameters.CreateFilterParameters
        {
            FilterGroupId = groupResult.ResultObject!.Id,
            Name = "Titanium"
        });
        var filterBResult = await _filterService.CreateFilter(new Core.Products.Services.Parameters.CreateFilterParameters
        {
            FilterGroupId = groupResult.ResultObject!.Id,
            Name = "Cotton"
        });
        var filterA = filterAResult.ResultObject!;
        var filterB = filterBResult.ResultObject!;

        (await _multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootB.Id, rootBComp.Id])).Success.ShouldBeTrue();

        // Assign filterA to Store A's product under Store A scope
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            (await _filterService.AssignFiltersToProduct(variantA.Id, [filterA.Id])).Success.ShouldBeTrue();
        }

        // Act as restricted Store B
        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            // Cannot read or mutate filters on Store A product
            (await _filterService.GetFiltersForProduct(variantA.Id)).ShouldBeEmpty();
            var assignCrossStore = await _filterService.AssignFiltersToProduct(variantA.Id, [filterB.Id]);
            assignCrossStore.Success.ShouldBeFalse();
            assignCrossStore.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Collection filter groups & filter product counts do not leak Store A exclusive products
            var collectionGroups = await _filterService.GetFilterGroupsForCollection(collection.Id);
            collectionGroups.SelectMany(g => g.Filters).Select(f => f.Id).ShouldNotContain(filterA.Id);
            var counts = await _filterService.GetProductCountsForFiltersAsync([filterA.Id]);
            counts[filterA.Id].ShouldBe(0);

            // Can assign & read filters on Store B product
            (await _filterService.AssignFiltersToProduct(variantB.Id, [filterB.Id])).Success.ShouldBeTrue();
            (await _filterService.GetFiltersForProduct(variantB.Id)).Select(f => f.Id).ShouldBe([filterB.Id]);

            // Cannot read or save bundle config for Store A product
            (await _bundleService.GetBundleConfigAsync(variantA.Id)).ShouldBeNull();
            var saveCrossBundle = await _bundleService.SaveBundleConfigAsync(variantA.Id, new SaveProductBundleConfigDto
            {
                IsBundle = true,
                FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
                Components = [new ProductBundleComponentInputDto { ComponentProductId = variantBComp.Id, Quantity = 1 }]
            });
            saveCrossBundle.Success.ShouldBeFalse();
            saveCrossBundle.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Cannot attach Store A's restricted SKU as a component on Store B's bundle (blocks COGS exfiltration)
            var attachCrossComponent = await _bundleService.SaveBundleConfigAsync(variantB.Id, new SaveProductBundleConfigDto
            {
                IsBundle = true,
                FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
                Components = [new ProductBundleComponentInputDto { ComponentProductId = variantA.Id, Quantity = 1 }]
            });
            attachCrossComponent.Success.ShouldBeFalse();
            attachCrossComponent.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Can attach Store B's own component product onto Store B's bundle
            var attachOwnComponent = await _bundleService.SaveBundleConfigAsync(variantB.Id, new SaveProductBundleConfigDto
            {
                IsBundle = true,
                FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
                Components = [new ProductBundleComponentInputDto { ComponentProductId = variantBComp.Id, Quantity = 2 }]
            });
            attachOwnComponent.Success.ShouldBeTrue();
            attachOwnComponent.ResultObject.ShouldNotBeNull();
            attachOwnComponent.ResultObject.Components.Single().ComponentProductId.ShouldBe(variantBComp.Id);
        }

        // Verify Store A's product filter assignment was not modified
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            (await _filterService.GetFiltersForProduct(variantA.Id)).Select(f => f.Id).ShouldBe([filterA.Id]);
        }
    }

    [Fact]
    public async Task XB_12_MerchelloPresenceHub_FailsClosedOnNullMultiStore_NonGuidStoreKeys_AndCrossStoreDiscountsUpsellsGiftCardsSettings()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-presence",
            DisplayName = "Store B Presence"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;

        // Persist Store A (explicit & legacy null StoreId) and Store B discounts, upsells, and gift cards
        var discountA = new Discount { Id = Guid.NewGuid(), StoreId = defaultStore.Id, Name = "Store A Discount" };
        var discountLegacyNull = new Discount { Id = Guid.NewGuid(), StoreId = null, Name = "Legacy Default Discount" };
        var discountB = new Discount { Id = Guid.NewGuid(), StoreId = storeB.Id, Name = "Store B Discount" };

        var upsellA = new UpsellRule { Id = Guid.NewGuid(), StoreId = defaultStore.Id, Name = "Store A Upsell" };
        var upsellB = new UpsellRule { Id = Guid.NewGuid(), StoreId = storeB.Id, Name = "Store B Upsell" };

        var giftCardA = new GiftCard { Id = Guid.NewGuid(), StoreId = defaultStore.Id, Code = "GC-STORE-A-001", CurrencyCode = "USD" };
        var giftCardB = new GiftCard { Id = Guid.NewGuid(), StoreId = storeB.Id, Code = "GC-STORE-B-001", CurrencyCode = "USD" };

        _fixture.DbContext.Discounts.AddRange(discountA, discountLegacyNull, discountB);
        _fixture.DbContext.UpsellRules.AddRange(upsellA, upsellB);
        _fixture.DbContext.GiftCards.AddRange(giftCardA, giftCardB);
        await _fixture.DbContext.SaveChangesAsync();

        var userKey = Guid.NewGuid();
        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(userKey);
        userMock.SetupGet(u => u.Name).Returns("Store B Operator");
        userMock.SetupGet(u => u.Avatar).Returns((string?)null);

        var userService = new Mock<IUserService>();
        userService.Setup(s => s.GetAsync(userKey)).ReturnsAsync(userMock.Object);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.IsAdministrator(userMock.Object)).Returns(false);
        evaluator.Setup(e => e.HasPermission(userMock.Object, It.IsAny<string>())).Returns(true);
        evaluator.Setup(e => e.FilterAccessibleStores(userMock.Object, It.IsAny<IEnumerable<MerchelloStore>>()))
            .Returns([storeB]);
        evaluator.Setup(e => e.HasStoreAccess(userMock.Object, It.Is<MerchelloStore>(s => s.Id == storeB.Id))).Returns(true);
        evaluator.Setup(e => e.HasStoreAccess(userMock.Object, It.Is<MerchelloStore>(s => s.Id != storeB.Id))).Returns(false);

        var presenceTracking = new Mock<IPresenceTrackingService>();
        presenceTracking.Setup(p => p.Join(It.IsAny<string>(), It.IsAny<EntityPresenceRecord>(), true)).Returns(true);
        presenceTracking.Setup(p => p.GetPresence(It.IsAny<string>())).Returns([]);

        var groups = new Mock<IGroupManager>();
        var clientProxy = new Mock<IClientProxy>();
        var clients = new Mock<IHubCallerClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(clientProxy.Object);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(Constants.Security.OpenIdDictSubClaimType, userKey.ToString())],
            "test"));
        var hubContext = new Mock<HubCallerContext>();
        hubContext.SetupGet(c => c.ConnectionId).Returns("conn-b");
        hubContext.SetupGet(c => c.User).Returns(principal);
        hubContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // 1. Fail closed when multiStoreService is null for non-admin user
        var hubWithoutMultiStore = new MerchelloPresenceHub(
            presenceTracking.Object,
            userService.Object,
            authorizationHelper: null,
            permissionEvaluator: evaluator.Object,
            invoiceService: Mock.Of<IInvoiceService>(),
            productService: null,
            multiStoreService: null,
            efCoreScopeProvider: efScopeProvider)
        {
            Context = hubContext.Object,
            Groups = groups.Object,
            Clients = clients.Object
        };
        await hubWithoutMultiStore.JoinEntity($"discount:{discountB.Id}");
        groups.Verify(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. Full hub with multiStoreService + efCoreScopeProvider
        var hub = new MerchelloPresenceHub(
            presenceTracking.Object,
            userService.Object,
            authorizationHelper: null,
            permissionEvaluator: evaluator.Object,
            invoiceService: Mock.Of<IInvoiceService>(),
            productService: null,
            multiStoreService: _multiStoreService,
            efCoreScopeProvider: efScopeProvider)
        {
            Context = hubContext.Object,
            Groups = groups.Object,
            Clients = clients.Object
        };

        // Cross-store & non-GUID keys MUST all be rejected
        string[] deniedKeys =
        [
            $"discount:{discountA.Id}",
            $"discount:{discountLegacyNull.Id}",
            $"upsell:{upsellA.Id}",
            $"gift-card:{giftCardA.Id}",
            $"giftcard:{giftCardA.Id}",
            $"store:{defaultStore.Id}",
            $"store:{defaultStore.StoreKey}",
            "store:unknown-store",
            $"settings:{defaultStore.Id}",
            $"settings:{defaultStore.StoreKey}",
            "settings:default",
            "settings:store",
            "settings:unknown-store",
            "invoice:not-a-guid",
            "discount:not-a-guid",
            "upsell:not-a-guid",
            "gift-card:not-a-guid",
            "product:not-a-guid",
            $"discount:{Guid.NewGuid()}" // nonexistent entity
        ];

        foreach (var deniedKey in deniedKeys)
        {
            await hub.JoinEntity(deniedKey);
        }

        groups.Verify(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        presenceTracking.Verify(p => p.Join(It.IsAny<string>(), It.IsAny<EntityPresenceRecord>(), true), Times.Never);

        // Same-store Store B entities MUST be allowed
        string[] allowedKeys =
        [
            $"discount:{discountB.Id}",
            $"upsell:{upsellB.Id}",
            $"gift-card:{giftCardB.Id}",
            $"store:{storeB.Id}",
            $"store:{storeB.StoreKey}",
            $"settings:{storeB.Id}",
            $"settings:{storeB.StoreKey}"
        ];

        foreach (var allowedKey in allowedKeys)
        {
            await hub.JoinEntity(allowedKey);
            groups.Verify(g => g.AddToGroupAsync("conn-b", allowedKey, It.IsAny<CancellationToken>()), Times.Once);
        }
    }
}
