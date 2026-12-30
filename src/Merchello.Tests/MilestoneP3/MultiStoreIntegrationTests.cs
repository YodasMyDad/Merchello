using System.Reflection;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Middleware;
using Merchello.Routing;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MilestoneP3;

[Collection("Integration Tests")]
public class MultiStoreIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public MultiStoreIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task CreateStore_AutoPersistsDefaultStore_ClonesNonSecretArtifactsOnly_AndGuardsDefaultArchive()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();

        // Seed a legacy/global template, custom status, email config, AND a payment provider config with secret JSON
        await using (var db = _fixture.CreateDbContext())
        {
            db.DocumentTemplates.Add(new DocumentTemplate
            {
                Id = Guid.NewGuid(),
                Name = "Invoice Standard",
                Alias = "invoice-standard",
                TemplateType = DocumentTemplateType.Print,
                EntityType = DocumentEntityType.Invoice,
                TemplateContent = "<html>Invoice</html>",
                IsDefault = true,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            db.CustomOrderStatuses.Add(new CustomOrderStatus
            {
                Id = Guid.NewGuid(),
                Name = "Quality Check",
                Alias = "qa-check",
                ColorHex = "#3544b1",
                SortOrder = 1,
                DateCreated = DateTime.UtcNow,
                DateUpdated = DateTime.UtcNow
            });
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = "Order Placed",
                Topic = "order.created",
                TemplatePath = "OrderConfirmation.cshtml",
                SubjectExpression = "Order {{order.number}}",
                ToExpression = "{{order.email}}",
                Enabled = true
            });
            db.ProviderConfigurations.Add(new PaymentProviderSetting
            {
                Id = Guid.NewGuid(),
                ProviderAlias = "stripe",
                DisplayName = "Stripe Global",
                IsEnabled = true,
                SettingsJson = """{"secretKey":"sk_live_never_clone_me"}""",
                StoreId = null
            });
            await db.SaveChangesAsync();
        }

        // First create a store without clone so default store is auto-persisted, then verify default store exists
        var ukCreated = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Flagship",
            StoreKey = "uk-flagship",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB",
            StoreMode = StoreMode.Advanced,
            Hostname = "shop.example.co.uk",
            PathPrefix = "/uk"
        });
        ukCreated.Success.ShouldBeTrue();
        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        defaultStore.ShouldNotBeNull();
        defaultStore.StoreKey.ShouldBe(Constants.MultiStore.DefaultStoreKey);
        defaultStore.IsDefault.ShouldBeTrue();

        // Create Store C cloned from Default Store
        var euCreated = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu-store",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE",
            CloneFromStoreId = defaultStore.Id
        });
        euCreated.Success.ShouldBeTrue();
        var euStore = euCreated.ResultObject!;
        euStore.StoreCurrencyCode.ShouldBe("EUR");

        await using (var db = _fixture.CreateDbContext())
        {
            // Non-secret artifacts cloned to EU store
            (await db.DocumentTemplates.CountAsync(t => t.StoreId == euStore.Id && t.Alias == "invoice-standard")).ShouldBe(1);
            (await db.CustomOrderStatuses.CountAsync(s => s.StoreId == euStore.Id && s.Alias == "qa-check")).ShouldBe(1);
            (await db.EmailConfigurations.CountAsync(e => e.StoreId == euStore.Id && e.Name == "Order Placed")).ShouldBe(1);

            // Provider secrets MUST NEVER be cloned
            (await db.ProviderConfigurations.CountAsync(p => p.StoreId == euStore.Id)).ShouldBe(0);
        }

        // Archiving default store must be rejected; archiving secondary store succeeds
        var archiveDefault = await multiStoreService.ArchiveStoreAsync(defaultStore.Id);
        archiveDefault.Success.ShouldBeFalse();

        var archiveEu = await multiStoreService.ArchiveStoreAsync(euStore.Id);
        archiveEu.Success.ShouldBeTrue();
        (await multiStoreService.GetActiveStoreCountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task ResolveStore_FollowsStrictPriority_ExplicitToken_UmbracoRootKey_HostLongestPathPrefix_DefaultFallback()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var ukRootKey = Guid.NewGuid();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP",
            UmbracoRootKey = ukRootKey,
            Hostname = "shop.example.com",
            PathPrefix = "/uk"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        var ukB2bRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK B2B",
            StoreKey = "uk-b2b",
            StoreCurrencyCode = "GBP",
            Hostname = "shop.example.com",
            PathPrefix = "/uk/b2b"
        });
        ukB2bRes.Success.ShouldBeTrue();
        var ukB2bStore = ukB2bRes.ResultObject!;

        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        // 1. Explicit StoreKey / GUID beats root key and host
        var (byExplicit, isMulti) = await multiStoreService.ResolveStoreAsync(
            explicitStoreToken: ukB2bStore.StoreKey,
            umbracoRootKey: ukRootKey,
            host: "shop.example.com",
            path: "/uk/products");
        isMulti.ShouldBeTrue();
        byExplicit!.Id.ShouldBe(ukB2bStore.Id);

        // 2. UmbracoRootKey beats Hostname/PathPrefix
        var (byRoot, _) = await multiStoreService.ResolveStoreAsync(
            explicitStoreToken: null,
            umbracoRootKey: ukRootKey,
            host: "shop.example.com",
            path: "/uk/b2b/catalog");
        byRoot!.Id.ShouldBe(ukStore.Id);

        // 3. Longest PathPrefix wins on shared Hostname (/uk/b2b beats /uk)
        var (byLongestPrefix, _) = await multiStoreService.ResolveStoreAsync(
            explicitStoreToken: null,
            umbracoRootKey: null,
            host: "shop.example.com:443",
            path: "/uk/b2b/checkout");
        byLongestPrefix!.Id.ShouldBe(ukB2bStore.Id);

        var (byShortPrefix, _) = await multiStoreService.ResolveStoreAsync(
            explicitStoreToken: null,
            umbracoRootKey: null,
            host: "shop.example.com",
            path: "/uk/cart");
        byShortPrefix!.Id.ShouldBe(ukStore.Id);

        // 4. Unmatched host falls back to Default store
        var (byFallback, _) = await multiStoreService.ResolveStoreAsync(
            explicitStoreToken: null,
            umbracoRootKey: null,
            host: "unknown.example.org",
            path: "/");
        byFallback!.Id.ShouldBe(defaultStore.Id);
    }

    [Fact]
    public async Task FilteredUniqueIndexes_AllowSameCodeAcrossDistinctStores_WhileRejectingIntraStoreAndGlobalDuplicates()
    {
        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();

        await using var db = _fixture.CreateDbContext();

        // Same Discount.Code, GiftCard.Code, DraftNumber, CustomOrderStatus.Alias, DocumentTemplate.Alias, ProviderKey
        // MUST be allowed across Store A and Store B
        db.Discounts.AddRange(
            new Discount { Id = Guid.NewGuid(), Name = "Save10 A", Code = "SAVE10", StoreId = storeA },
            new Discount { Id = Guid.NewGuid(), Name = "Save10 B", Code = "SAVE10", StoreId = storeB },
            new Discount { Id = Guid.NewGuid(), Name = "Save10 Global", Code = "SAVE10", StoreId = null });

        db.GiftCards.AddRange(
            new GiftCard { Id = Guid.NewGuid(), Code = "GIFT-SHARED-0001", CurrencyCode = "USD", InitialBalance = 50m, CurrentBalance = 50m, StoreId = storeA },
            new GiftCard { Id = Guid.NewGuid(), Code = "GIFT-SHARED-0001", CurrencyCode = "GBP", InitialBalance = 50m, CurrentBalance = 50m, StoreId = storeB },
            new GiftCard { Id = Guid.NewGuid(), Code = "GIFT-SHARED-0001", CurrencyCode = "USD", InitialBalance = 50m, CurrentBalance = 50m, StoreId = null });

        db.DraftOrders.AddRange(
            new DraftOrder { Id = Guid.NewGuid(), DraftNumber = "DRF-0001", CustomerEmail = "a@example.com", StoreId = storeA },
            new DraftOrder { Id = Guid.NewGuid(), DraftNumber = "DRF-0001", CustomerEmail = "b@example.com", StoreId = storeB });

        db.CustomOrderStatuses.AddRange(
            new CustomOrderStatus { Id = Guid.NewGuid(), Name = "Awaiting", Alias = "awaiting", StoreId = storeA },
            new CustomOrderStatus { Id = Guid.NewGuid(), Name = "Awaiting", Alias = "awaiting", StoreId = storeB });

        db.DocumentTemplates.AddRange(
            new DocumentTemplate { Id = Guid.NewGuid(), Name = "Inv A", Alias = "inv-1", TemplateType = DocumentTemplateType.Print, EntityType = DocumentEntityType.Invoice, StoreId = storeA },
            new DocumentTemplate { Id = Guid.NewGuid(), Name = "Inv B", Alias = "inv-1", TemplateType = DocumentTemplateType.Print, EntityType = DocumentEntityType.Invoice, StoreId = storeB });

        db.ProviderConfigurations.AddRange(
            new PaymentProviderSetting { Id = Guid.NewGuid(), ProviderAlias = "manual", DisplayName = "Global Manual", StoreId = null },
            new PaymentProviderSetting { Id = Guid.NewGuid(), ProviderAlias = "manual", DisplayName = "Store A Manual", StoreId = storeA },
            new PaymentProviderSetting { Id = Guid.NewGuid(), ProviderAlias = "manual", DisplayName = "Store B Manual", StoreId = storeB });

        await db.SaveChangesAsync();

        // Duplicate within the SAME store MUST fail unique constraint
        await using (var dupStoreDb = _fixture.CreateDbContext())
        {
            dupStoreDb.Discounts.Add(new Discount { Id = Guid.NewGuid(), Name = "Dup A", Code = "SAVE10", StoreId = storeA });
            await Should.ThrowAsync<DbUpdateException>(() => dupStoreDb.SaveChangesAsync());
        }

        // Duplicate global (StoreId IS NULL) MUST fail unique constraint
        await using (var dupGlobalDb = _fixture.CreateDbContext())
        {
            dupGlobalDb.ProviderConfigurations.Add(new PaymentProviderSetting { Id = Guid.NewGuid(), ProviderAlias = "manual", DisplayName = "Dup Global", StoreId = null });
            await Should.ThrowAsync<DbUpdateException>(() => dupGlobalDb.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task StoreScopedServices_IsolateGiftCardsAndDraftOrdersPerStore_WhileDefaultStoreIncludesLegacyNullRows()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var giftCardService = _fixture.GetService<IGiftCardService>();
        var draftOrderService = _fixture.GetService<IDraftOrderService>();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        // 1. Seed a legacy StoreId == null gift card directly in DB
        await using (var db = _fixture.CreateDbContext())
        {
            db.GiftCards.Add(new GiftCard
            {
                Id = Guid.NewGuid(),
                Code = "LEGACY-NULL-0001",
                CurrencyCode = "USD",
                InitialBalance = 25m,
                CurrentBalance = 25m,
                Status = GiftCardStatus.Active,
                StoreId = null
            });
            await db.SaveChangesAsync();
        }

        // 2. Create gift card & draft order inside Default store scope
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var gcUs = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
            {
                InitialBalance = 100m,
                CurrencyCode = "USD",
                ActivateImmediately = true
            });
            gcUs.Success.ShouldBeTrue();
            gcUs.ResultObject!.StoreId.ShouldBe(defaultStore.Id);

            var drUs = await draftOrderService.CreateAsync(new CreateDraftOrderDto
            {
                CustomerEmail = "us@example.com",
                CurrencyCode = "USD",
                LineItems = [new CreateDraftOrderLineItemDto { Name = "US Item", Sku = "US-1", Quantity = 1, UnitPrice = 50m }]
            });
            drUs.Success.ShouldBeTrue();
            drUs.ResultObject!.StoreId.ShouldBe(defaultStore.Id);
        }

        // 3. Create gift card & draft order inside UK store scope
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var gcUk = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
            {
                InitialBalance = 80m,
                CurrencyCode = "GBP",
                ActivateImmediately = true
            });
            gcUk.Success.ShouldBeTrue();
            gcUk.ResultObject!.StoreId.ShouldBe(ukStore.Id);

            var drUk = await draftOrderService.CreateAsync(new CreateDraftOrderDto
            {
                CustomerEmail = "uk@example.com",
                CurrencyCode = "GBP",
                LineItems = [new CreateDraftOrderLineItemDto { Name = "UK Item", Sku = "UK-1", Quantity = 1, UnitPrice = 40m }]
            });
            drUk.Success.ShouldBeTrue();
            drUk.ResultObject!.StoreId.ShouldBe(ukStore.Id);

            // UK store MUST see ONLY its own rows (NOT US rows, NOT legacy null rows)
            var ukCards = (await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters { Page = 1, PageSize = 50 })).Items.ToList();
            ukCards.Count.ShouldBe(1);
            ukCards[0].StoreId.ShouldBe(ukStore.Id);

            var ukDrafts = (await draftOrderService.QueryAsync(new DraftOrderQueryParameters { Page = 1, PageSize = 50 })).Items.ToList();
            ukDrafts.Count.ShouldBe(1);
            ukDrafts[0].StoreId.ShouldBe(ukStore.Id);
        }

        // 4. Default store sees BOTH its own rows AND legacy StoreId == null rows (NOT UK rows)
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var defaultCards = (await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters { Page = 1, PageSize = 50 })).Items.ToList();
            defaultCards.Count.ShouldBe(2);
            defaultCards.ShouldContain(c => c.StoreId == null);
            defaultCards.ShouldContain(c => c.StoreId == defaultStore.Id);
            defaultCards.ShouldNotContain(c => c.StoreId == ukStore.Id);
        }

        // 5. "All" aggregate scope sees every store's rows
        using (storeContext.BeginAllStoresScope())
        {
            var allCards = (await giftCardService.QueryGiftCardsAsync(new GiftCardQueryParameters { Page = 1, PageSize = 50 })).Items.ToList();
            allCards.Count.ShouldBe(3);

            var allDrafts = (await draftOrderService.QueryAsync(new DraftOrderQueryParameters { Page = 1, PageSize = 50 })).Items.ToList();
            allDrafts.Count.ShouldBe(2);
        }
    }

    [Fact]
    public async Task PaymentProviderManager_IsolatesStatefulInstancesAndCredentialsPerStore_AndRevertsToGlobal()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var efCoreScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var extensionManager = _fixture.GetService<ExtensionManager>();
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        using var manager = new PaymentProviderManager(
            extensionManager,
            scopeFactory,
            efCoreScopeProvider,
            NullLogger<PaymentProviderManager>.Instance,
            providerSettingsProtector: null,
            storeContext: storeContext);

        // Save Global setting for manual provider with distinct label
        var globalSave = await manager.SaveProviderSettingAsync(new PaymentProviderSetting
        {
            ProviderAlias = "manual",
            DisplayName = "Manual Global",
            IsEnabled = true,
            SettingsJson = """{"instructions":"GLOBAL-WIRE-ACCOUNT"}"""
        });
        globalSave.Success.ShouldBeTrue();

        // Save UK Store override for manual provider with distinct UK instructions
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukSave = await manager.SaveProviderSettingAsync(new PaymentProviderSetting
            {
                ProviderAlias = "manual",
                DisplayName = "Manual UK",
                IsEnabled = true,
                SettingsJson = """{"instructions":"UK-SORT-CODE-OVERRIDE"}"""
            });
            ukSave.Success.ShouldBeTrue();
        }

        // Verify Default store resolves Global config while UK store resolves isolated UK override on a distinct instance
        RegisteredPaymentProvider? defaultManual;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            defaultManual = await manager.GetProviderAsync("manual", requireEnabled: false);
        }

        RegisteredPaymentProvider? ukManual;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            ukManual = await manager.GetProviderAsync("manual", requireEnabled: false);
        }

        defaultManual.ShouldNotBeNull();
        ukManual.ShouldNotBeNull();
        ReferenceEquals(defaultManual.Provider, ukManual.Provider).ShouldBeFalse();
        defaultManual.Setting!.StoreId.ShouldBeNull();
        defaultManual.Setting.SettingsJson!.ShouldContain("GLOBAL-WIRE-ACCOUNT");
        ukManual.Setting!.StoreId.ShouldBe(ukStore.Id);
        ukManual.Setting.SettingsJson!.ShouldContain("UK-SORT-CODE-OVERRIDE");

        // Verify override summary exposes store-scoped webhook path
        var overrides = await multiStoreService.GetStoreProviderOverridesAsync(ukStore.Id);
        var manualSummary = overrides.First(o => o.ProviderKey == "manual");
        manualSummary.HasGlobalConfiguration.ShouldBeTrue();
        manualSummary.HasStoreOverride.ShouldBeTrue();
        manualSummary.StoreWebhookPath.ShouldBe("/umbraco/merchello/webhooks/payments/manual/uk");

        // Revert UK override and refresh cache -> UK now inherits Global config
        var revert = await multiStoreService.RevertProviderOverrideAsync(ukStore.Id, ProviderConfigurationTypes.Payment, "manual");
        revert.Success.ShouldBeTrue();
        manager.RefreshCache();

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            var ukAfterRevert = await manager.GetProviderAsync("manual", requireEnabled: false);
            ukAfterRevert.ShouldNotBeNull();
            ukAfterRevert.Setting!.StoreId.ShouldBeNull();
            ukAfterRevert.Setting.SettingsJson!.ShouldContain("GLOBAL-WIRE-ACCOUNT");
        }
    }

    [Fact]
    public void StoreCacheKeyHelper_And_MerchelloCacheRefresher_PreservePrefixAndResolveStoreTags()
    {
        var storeId = Guid.NewGuid();
        var key = StoreCacheKeyHelper.BuildKey(storeId, "discounts", "active");
        var storeTag = StoreCacheKeyHelper.BuildStoreTag(storeId);

        key.ShouldStartWith("merchello:");
        key.ShouldBe($"merchello:s:{storeId:N}:discounts:active");
        storeTag.ShouldBe($"merchello:s:{storeId:N}");

        var resolveMethod = typeof(MerchelloCacheRefresher).GetMethod(
            "ResolvePrefixForTag",
            BindingFlags.Static | BindingFlags.NonPublic);
        resolveMethod.ShouldNotBeNull();

        var resolvedDirectory = (string?)resolveMethod.Invoke(null, [Constants.CacheTags.StoreDirectory]);
        resolvedDirectory.ShouldBe(Constants.CacheKeys.StoreDirectoryPrefix);

        var resolvedStoreTag = (string?)resolveMethod.Invoke(null, [storeTag]);
        resolvedStoreTag.ShouldBe($"{storeTag}:");
    }

    [Fact]
    public async Task PerStoreRbac_And_Middleware_EnforceAllowedGroupsAndAdminBypass()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var permissionEvaluator = _fixture.GetService<IMerchelloPermissionEvaluator>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var ukGroupKey = Guid.NewGuid();
        var otherGroupKey = Guid.NewGuid();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Restricted",
            StoreKey = "uk-restricted",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        var updateRes = await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = ukStore.Id,
            DisplayName = ukStore.DisplayName,
            IsActive = true,
            AllowedUserGroupKeys = [ukGroupKey]
        });
        updateRes.Success.ShouldBeTrue();
        ukStore = updateRes.ResultObject!;

        var unauthorizedUser = BuildMockUser(isAdmin: false, groupKeys: [otherGroupKey]);
        var authorizedUser = BuildMockUser(isAdmin: false, groupKeys: [ukGroupKey]);
        var adminUser = BuildMockUser(isAdmin: true, groupKeys: [otherGroupKey]);

        permissionEvaluator.HasStoreAccess(unauthorizedUser, ukStore).ShouldBeFalse();
        permissionEvaluator.HasStoreAccess(authorizedUser, ukStore).ShouldBeTrue();
        permissionEvaluator.HasStoreAccess(adminUser, ukStore).ShouldBeTrue();

        // Middleware blocks unauthorized Backoffice API call targeting restricted store with HTTP 403
        var nextCalled = false;
        var middleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var forbiddenContext = new DefaultHttpContext();
        forbiddenContext.Request.Path = "/umbraco/api/v1/orders";
        forbiddenContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = ukStore.Id.ToString();

        var backOfficeSecurity = new Mock<IBackOfficeSecurity>();
        backOfficeSecurity.SetupGet(s => s.CurrentUser).Returns(unauthorizedUser);
        var backOfficeAccessor = new Mock<IBackOfficeSecurityAccessor>();
        backOfficeAccessor.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurity.Object);

        await middleware.InvokeAsync(
            forbiddenContext,
            storeContext,
            multiStoreService,
            permissionEvaluator,
            backOfficeAccessor.Object);

        forbiddenContext.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        nextCalled.ShouldBeFalse();

        // Authorized user passes middleware and gets StoreId set in IStoreContext
        Guid? capturedStoreId = null;
        var allowMiddleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                capturedStoreId = storeContext.CurrentStoreId;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var okContext = new DefaultHttpContext();
        okContext.Request.Path = "/umbraco/api/v1/orders";
        okContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = ukStore.Id.ToString();
        backOfficeSecurity.SetupGet(s => s.CurrentUser).Returns(authorizedUser);

        await allowMiddleware.InvokeAsync(
            okContext,
            storeContext,
            multiStoreService,
            permissionEvaluator,
            backOfficeAccessor.Object);

        okContext.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        capturedStoreId.ShouldBe(ukStore.Id);
    }

    [Fact]
    public async Task MultiStoreBackgroundJobHelper_IteratesOnlyActiveStoresWithIsolatedScopes()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Active",
            StoreKey = "uk-active",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();

        var archivedRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "FR Archived",
            StoreKey = "fr-archived",
            StoreCurrencyCode = "EUR"
        });
        archivedRes.Success.ShouldBeTrue();
        (await multiStoreService.ArchiveStoreAsync(archivedRes.ResultObject!.Id)).Success.ShouldBeTrue();

        var visited = new List<(Guid? StoreId, string StoreKey)>();
        var scopeFactory = _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            scopeFactory,
            NullLogger.Instance,
            "TestJob",
            (sp, store, _) =>
            {
                var ctx = sp.GetRequiredService<IStoreContext>();
                visited.Add((ctx.CurrentStoreId, ctx.CurrentStoreKey));
                store.ShouldNotBeNull();
                ctx.CurrentStoreId.ShouldBe(store.Id);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        visited.Count.ShouldBe(2);
        visited.Select(v => v.StoreKey).ShouldContain(Constants.MultiStore.DefaultStoreKey);
        visited.Select(v => v.StoreKey).ShouldContain("uk-active");
        visited.Select(v => v.StoreKey).ShouldNotContain("fr-archived");
    }

    [Fact]
    public async Task PaymentWebhookController_StoreScopedRoute_RejectsUnknownStoreKeyWith404_AndEntersScopeForValidStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Webhook Store",
            StoreKey = "uk-wh",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;

        Guid? observedStoreId = null;
        var providerManager = new Mock<IPaymentProviderManager>();
        providerManager
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => observedStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync((RegisteredPaymentProvider?)null);

        var securityMock = new Mock<IWebhookSecurityService>();
        securityMock.Setup(s => s.IsRateLimited(It.IsAny<string>(), It.IsAny<string?>())).Returns(false);

        var controller = new PaymentWebhookController(
            providerManager.Object,
            Mock.Of<IPaymentService>(),
            Mock.Of<IInvoiceService>(),
            securityMock.Object,
            NullLogger<PaymentWebhookController>.Instance,
            storeContext,
            multiStoreService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // Unknown storeKey returns 404 immediately before touching provider manager
        var unknownResult = await controller.HandleStoreScopedWebhook("stripe", "does-not-exist", CancellationToken.None);
        unknownResult.ShouldBeOfType<NotFoundObjectResult>();
        observedStoreId.ShouldBeNull();

        // Valid storeKey enters UK store scope before resolving provider
        var validResult = await controller.HandleStoreScopedWebhook("stripe", "uk-wh", CancellationToken.None);
        validResult.ShouldBeOfType<NotFoundObjectResult>(); // provider "stripe" mock returns null -> 404 after scope entered
        observedStoreId.ShouldBe(ukStore.Id);
        // Scope restored after request completes
        storeContext.CurrentStoreId.ShouldBe(Guid.Empty);
    }

    [Fact]
    public async Task DefaultStoreCreatedViaSettingsService_SetsIsDefaultAndPreservesLegacyStoreIdNullRecords()
    {
        var settingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var discountService = _fixture.GetService<IDiscountService>();

        // Simulate clicking "Skip for now" on a fresh install before any second store exists
        await settingsService.MarkSetupSkippedAsync();

        // Seed a legacy discount record with StoreId == null (e.g. from sample data or pre-multi-store)
        var legacyDiscount = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Legacy Welcome",
            Method = DiscountMethod.Code,
            Code = "LEGACY10",
            ValueType = DiscountValueType.Percentage,
            Value = 10m
        });
        legacyDiscount.Success.ShouldBeTrue();

        // Now create a second store
        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Flagship",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB"
        });
        ukRes.Success.ShouldBeTrue();

        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: true);
        var defaultStore = stores.First(s => s.StoreKey == Constants.MultiStore.DefaultStoreKey);
        defaultStore.IsDefault.ShouldBeTrue();
        defaultStore.DisplayName.ShouldNotBeNullOrWhiteSpace();

        // Legacy StoreId == null records MUST remain visible when scoped to default store
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, defaultStore.IsDefault))
        {
            var page = await discountService.QueryAsync(new DiscountQueryParameters { Page = 1, PageSize = 20 });
            page.Items.Select(d => d.Code).ShouldContain("LEGACY10");
        }
    }

    [Fact]
    public async Task EnsureDefaultStoreExistsAsync_RepairsLegacyDefaultStoreMissingIsDefaultFlag()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // Simulate a corrupted pre-fix DB where "default" exists with IsDefault = false and empty DisplayName
        var defaultId = Guid.NewGuid();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                db.MerchelloStores.Add(new MerchelloStore
                {
                    Id = defaultId,
                    StoreKey = Constants.MultiStore.DefaultStoreKey,
                    DisplayName = string.Empty,
                    IsDefault = false,
                    IsActive = true
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var repaired = await multiStoreService.GetStoreByIdAsync(defaultId);
        repaired.ShouldNotBeNull();
        repaired.IsDefault.ShouldBeTrue();
        repaired.DisplayName.ShouldBe("Default Store");
    }

    [Fact]
    public async Task DiscountService_AllowsSameDiscountCodeAcrossDistinctStores_BlocksDuplicateInSameStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var discountService = _fixture.GetService<IDiscountService>();

        var ukRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Flagship",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP"
        });
        ukRes.Success.ShouldBeTrue();
        var ukStore = ukRes.ResultObject!;
        var defaultStore = (await multiStoreService.GetAllStoresAsync(false))
            .First(s => s.StoreKey == Constants.MultiStore.DefaultStoreKey);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, defaultStore.IsDefault))
        {
            var usDiscount = await discountService.CreateAsync(new CreateDiscountParameters
            {
                Name = "US Welcome",
                Method = DiscountMethod.Code,
                Code = "WELCOME10",
                ValueType = DiscountValueType.Percentage,
                Value = 10m
            });
            usDiscount.Success.ShouldBeTrue();
        }

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, ukStore.IsDefault))
        {
            // Same code WELCOME10 MUST be allowed in a distinct store
            var ukDiscount = await discountService.CreateAsync(new CreateDiscountParameters
            {
                Name = "UK Welcome",
                Method = DiscountMethod.Code,
                Code = "WELCOME10",
                ValueType = DiscountValueType.Percentage,
                Value = 15m
            });
            ukDiscount.Success.ShouldBeTrue();

            // Duplicate in the SAME store MUST still be rejected
            var ukDuplicate = await discountService.CreateAsync(new CreateDiscountParameters
            {
                Name = "UK Duplicate",
                Method = DiscountMethod.Code,
                Code = "WELCOME10",
                ValueType = DiscountValueType.Percentage,
                Value = 20m
            });
            ukDuplicate.Success.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task HostAgnosticPathPrefix_ResolvesOnAnyHost_DetectsConflicts_AndRespectsSegmentBoundaries()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();

        // Create store with blank hostname + /eu path prefix (works on localhost, staging, and prod)
        var euRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU B2B",
            StoreKey = "eu",
            StoreCurrencyCode = "EUR",
            Hostname = null,
            PathPrefix = "/eu"
        });
        euRes.Success.ShouldBeTrue();
        var euStore = euRes.ResultObject!;

        // Resolves on any host with /eu or /eu/checkout
        var (fromLocalhost, _) = await multiStoreService.ResolveStoreAsync(null, null, "localhost:46091", "/eu");
        fromLocalhost.ShouldNotBeNull().Id.ShouldBe(euStore.Id);

        var (fromStaging, _) = await multiStoreService.ResolveStoreAsync(null, null, "staging.example.com", "/eu/checkout");
        fromStaging.ShouldNotBeNull().Id.ShouldBe(euStore.Id);

        // Segment boundary: /europe must NOT match /eu!
        var (nonMatchingSegment, _) = await multiStoreService.ResolveStoreAsync(null, null, "localhost:46091", "/europe");
        (nonMatchingSegment?.Id).ShouldNotBe(euStore.Id);

        // Duplicate host-agnostic /eu binding on another store MUST be blocked
        var secondRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Duplicate",
            StoreKey = "eu2",
            StoreCurrencyCode = "EUR"
        });
        secondRes.Success.ShouldBeTrue();

        var conflictRes = await multiStoreService.SetStoreDomainsAsync(
            secondRes.ResultObject!.Id,
            [
                new StoreDomainInput { Hostname = null, PathPrefix = "/eu", IsPrimary = true }
            ]);
        conflictRes.Success.ShouldBeFalse();
    }

    [Fact]
    public void StorefrontCookieHelper_And_StoreRoutingHelper_IsolateNonDefaultStoreCookiesAndPaths()
    {
        var storeContext = new StoreContext();

        // Single-store / unset context preserves exact legacy cookie names
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, null)
            .ShouldBe(Constants.Cookies.BasketId);
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)
            .ShouldBe(Constants.Cookies.BasketId);

        // Default store in multi-store mode preserves legacy cookie names
        storeContext.SetStore(Guid.NewGuid(), "default", isDefaultStore: true, isMultiStoreActive: true);
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)
            .ShouldBe(Constants.Cookies.BasketId);

        // Non-default store gets an isolated per-store cookie name
        storeContext.SetStore(Guid.NewGuid(), "uk-flagship", isDefaultStore: false, isMultiStoreActive: true);
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)
            .ShouldBe($"{Constants.Cookies.BasketId}_uk-flagship");
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.Currency, storeContext)
            .ShouldBe($"{Constants.Cookies.Currency}_uk-flagship");

        // Another default store changes no cookie name, so both stores keep their carts
        storeContext.SetStore(Guid.NewGuid(), "uk-flagship", isDefaultStore: true, isMultiStoreActive: true);
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)
            .ShouldBe($"{Constants.Cookies.BasketId}_uk-flagship");
        storeContext.SetStore(Guid.NewGuid(), "default", isDefaultStore: false, isMultiStoreActive: true);
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)
            .ShouldBe(Constants.Cookies.BasketId);

        // StoreRoutingHelper path prefix stripping & URL building
        StoreRoutingHelper.StripPathPrefix("uk/canvas-tote-bag", "/uk").ShouldBe("canvas-tote-bag");
        StoreRoutingHelper.StripPathPrefix("ukraine/canvas-tote-bag", "/uk").ShouldBe("ukraine/canvas-tote-bag");

        var ukHttpContext = new DefaultHttpContext();
        ukHttpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/uk";
        StoreRoutingHelper.BuildCheckoutUrl(ukHttpContext, "confirmation/abc").ShouldBe("/uk/checkout/confirmation/abc");
        StoreRoutingHelper.BuildStoreHomeUrl(ukHttpContext).ShouldBe("/uk/");
        StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(ukHttpContext, "/checkout/confirmation/abc")
            .ShouldBe("/uk/checkout/confirmation/abc");
        StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(ukHttpContext, "/uk/checkout/confirmation/abc")
            .ShouldBe("/uk/checkout/confirmation/abc");
        StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(ukHttpContext, "/checkout/post-purchase/abc")
            .ShouldBe("/uk/checkout/post-purchase/abc");
        StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(ukHttpContext, "https://checkout.stripe.com/session/123")
            .ShouldBe("https://checkout.stripe.com/session/123");

        var defaultHttpContext = new DefaultHttpContext();
        StoreRoutingHelper.BuildCheckoutUrl(defaultHttpContext, "confirmation/abc").ShouldBe("/checkout/confirmation/abc");
        StoreRoutingHelper.BuildStoreHomeUrl(defaultHttpContext).ShouldBe("/");
        StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(defaultHttpContext, "/checkout/confirmation/abc")
            .ShouldBe("/checkout/confirmation/abc");
    }

    [Fact]
    public void StoreRoutingHelper_ResolvesPerStoreCheckoutRazorViewOverrides_AndFallsBackSafely()
    {
        var actionContext = new Microsoft.AspNetCore.Mvc.ActionContext
        {
            HttpContext = new DefaultHttpContext()
        };
        var fakeView = new Mock<Microsoft.AspNetCore.Mvc.ViewEngines.IView>().Object;
        var viewEngine = new Mock<Microsoft.AspNetCore.Mvc.ViewEngines.ICompositeViewEngine>();

        viewEngine
            .Setup(v => v.FindView(actionContext, "Checkout/uk/SinglePage", true))
            .Returns(Microsoft.AspNetCore.Mvc.ViewEngines.ViewEngineResult.Found("Checkout/uk/SinglePage", fakeView));
        viewEngine
            .Setup(v => v.FindView(actionContext, "Checkout/uk/_Layout", false))
            .Returns(Microsoft.AspNetCore.Mvc.ViewEngines.ViewEngineResult.Found("Checkout/uk/_Layout", fakeView));
        viewEngine
            .Setup(v => v.FindView(actionContext, "Checkout/eu/SinglePage", true))
            .Returns(Microsoft.AspNetCore.Mvc.ViewEngines.ViewEngineResult.NotFound("Checkout/eu/SinglePage", []));

        // Store with dedicated Razor overrides gets them automatically
        StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(viewEngine.Object, actionContext, "Checkout/SinglePage", "uk", isMainPage: true)
            .ShouldBe("Checkout/uk/SinglePage");
        StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(viewEngine.Object, actionContext, "Checkout/_Layout", "uk", isMainPage: false)
            .ShouldBe("Checkout/uk/_Layout");

        // Store without override falls back cleanly to shared checkout view
        StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(viewEngine.Object, actionContext, "Checkout/SinglePage", "eu", isMainPage: true)
            .ShouldBe("Checkout/SinglePage");

        // Unsafe traversal store keys are rejected and never probed
        StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(viewEngine.Object, actionContext, "Checkout/SinglePage", "../evil", isMainPage: true)
            .ShouldBe("Checkout/SinglePage");

        // Header text color auto-contrasts against dark vs light checkout header backgrounds
        Merchello.Extensions.CheckoutCssHelper.GetContrastingTextColor("#1e3a8a", "#111827")
            .ShouldBe("#FFFFFF");
        Merchello.Extensions.CheckoutCssHelper.GetContrastingTextColor("#FFFFFF", "#111827")
            .ShouldBe("#111827");
        Merchello.Extensions.CheckoutCssHelper.GetContrastingTextColor("#FFFFFF", "#F8FAFC")
            .ShouldBe("#111827");
    }

    private static IUser BuildMockUser(bool isAdmin, Guid[] groupKeys)
    {
        var groups = groupKeys.Select((k, i) =>
        {
            var g = new Mock<IReadOnlyUserGroup>();
            g.SetupGet(x => x.Key).Returns(k);
            g.SetupGet(x => x.Alias).Returns(isAdmin && i == 0 ? "admin" : $"group-{i}");
            g.SetupGet(x => x.AllowedSections).Returns([Constants.Sections.Merchello]);
            g.SetupGet(x => x.Permissions).Returns(new HashSet<string>());
            return g.Object;
        }).ToArray();

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(isAdmin ? "admin" : "staff");
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns(groups);
        return user.Object;
    }
}
