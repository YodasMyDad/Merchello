using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Webhooks.Models;
using Merchello.Deploy;
using Merchello.Deploy.Connectors;
using Merchello.Deploy.Models;
using Merchello.Testing.Builders;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Merchello.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Xunit;

namespace Merchello.Tests.Protocols;

[Collection("Integration Tests")]
public class AuditBatchB17UcpConfigSyncAndAsyncSettingsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB17UcpConfigSyncAndAsyncSettingsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S02_04_CommerceProtocolManager_GetCachedManifestAsync_PartitionsCacheByStore()
    {
        var storeContext = new StoreContext();
        var cacheStore = new Dictionary<string, object?>(StringComparer.Ordinal);
        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<object?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (string key, Func<CancellationToken, Task<object?>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) =>
            {
                if (cacheStore.TryGetValue(key, out var existing))
                {
                    return existing;
                }

                var created = await factory(ct);
                cacheStore[key] = created;
                return created;
            });

        var generateCalls = 0;
        var adapterMock = new Mock<ICommerceProtocolAdapter>();
        adapterMock.SetupGet(a => a.Metadata).Returns(new CommerceProtocolAdapterMetadata(
            Alias: "ucp",
            DisplayName: "UCP",
            Version: "2026-08-25",
            Icon: "icon-globe",
            Description: "Test"));
        adapterMock.SetupGet(a => a.IsEnabled).Returns(true);
        adapterMock.Setup(a => a.GenerateManifestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                generateCalls++;
                return (object)new { store = storeContext.CurrentStoreKey, storeId = storeContext.CurrentStoreId };
            });

        var manager = new CommerceProtocolManager(
            [adapterMock.Object],
            cacheMock.Object,
            NullLogger<CommerceProtocolManager>.Instance,
            storeContext);

        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        object? manifestA1;
        object? manifestA2;
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            manifestA1 = await manager.GetCachedManifestAsync("ucp");
            manifestA2 = await manager.GetCachedManifestAsync("ucp");
        }

        object? manifestB;
        using (storeContext.BeginScope(storeBId, "store-b", isDefaultStore: false))
        {
            manifestB = await manager.GetCachedManifestAsync("ucp");
        }

        generateCalls.ShouldBe(2);
        manifestA1.ShouldBe(manifestA2);
        manifestA1.ShouldNotBe(manifestB);
        cacheStore.Keys.Count.ShouldBe(2);
        cacheStore.Keys.ShouldAllBe(k =>
            k.StartsWith("merchello:s:", StringComparison.Ordinal) &&
            k.Contains(":protocols:manifest:ucp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task S11_03_UCPProtocolAdapter_IsolatesProtocolSessionsAndCartsByStore()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var adapter = _fixture.GetService<ICommerceProtocolAdapter>();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "ucp-store-b",
            DisplayName = "UCP Store B"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("UCP WH", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var root = builder.CreateProductRoot("UCP Mug", taxGroup);
        var product = builder.CreateProduct("UCP Mug White", root, 20m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 25, trackStock: true);
        await builder.SaveChangesAsync();

        var agent = new AgentIdentity
        {
            AgentId = "https://shared-agent.example/profile",
            ProfileUri = "https://shared-agent.example/profile",
            Protocol = ProtocolAliases.Ucp
        };

        string cartId;
        string checkoutId;
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            var cartRes = await adapter.CreateCartAsync(new UcpCreateCartRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2000 },
                        Quantity = 1
                    }
                ]
            }, agent);
            cartRes.Success.ShouldBeTrue();
            cartId = JsonSerializer.SerializeToElement(cartRes.Data!).GetProperty("id").GetString()!;

            var sessionRes = await adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
            {
                Currency = "USD",
                LineItems =
                [
                    new UcpLineItemRequestDto
                    {
                        Item = new UcpItemInfoDto { Id = product.Id.ToString(), Title = product.Name, Price = 2000 },
                        Quantity = 1
                    }
                ]
            }, agent);
            sessionRes.Success.ShouldBeTrue();
            checkoutId = JsonSerializer.SerializeToElement(sessionRes.Data!).GetProperty("id").GetString()!;
        }

        // Verify ProtocolSession.StoreId is stamped in DB
        _fixture.DbContext.ChangeTracker.Clear();
        var persistedCheckout = await _fixture.DbContext.ProtocolSessions.AsNoTracking()
            .SingleAsync(s => s.Id == Guid.Parse(checkoutId));
        persistedCheckout.StoreId.ShouldBe(storeA.Id);

        // Under Store B with the SAME AgentId: all cross-store cart/checkout operations must return 404 NotFound
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var crossGetCheckout = await adapter.GetSessionAsync(checkoutId, agent);
            crossGetCheckout.Success.ShouldBeFalse();
            crossGetCheckout.StatusCode.ShouldBe(404);

            var crossGetCart = await adapter.GetCartAsync(cartId, agent);
            crossGetCart.Success.ShouldBeFalse();
            crossGetCart.StatusCode.ShouldBe(404);

            var crossConvert = await adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
            {
                CartId = cartId
            }, agent);
            crossConvert.Success.ShouldBeFalse();
            crossConvert.StatusCode.ShouldBe(404);
        }

        // Under Store A: still accessible
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            var ownGetCheckout = await adapter.GetSessionAsync(checkoutId, agent);
            ownGetCheckout.Success.ShouldBeTrue();
            ownGetCheckout.StatusCode.ShouldBe(200);
        }
    }

    [Fact]
    public async Task S11_04_UcpOrderWebhookHandler_EntersInvoiceStoreScope_WhenAmbientIsAllStores()
    {
        var storeContext = new StoreContext();
        var storeBId = Guid.NewGuid();
        var storeB = new MerchelloStore { Id = storeBId, StoreKey = "store-b", DisplayName = "Store B", IsDefault = false };

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeBId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeB);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (storeContext.CurrentStoreId == storeBId && !storeContext.IsAllStoresScope)
                {
                    return new MerchelloStoreRuntimeSettings
                    {
                        Merchello = new MerchelloSettings { StoreCurrencyCode = "GBP" },
                        Ucp = new MerchelloStoreUcpSettings
                        {
                            PublicBaseUrl = "https://store-b.example",
                            CapabilityOrder = true,
                            WebhookTimeoutSeconds = 10
                        }
                    };
                }

                // Default / AllStores has CapabilityOrder = false and wrong URL
                return new MerchelloStoreRuntimeSettings
                {
                    Merchello = new MerchelloSettings { StoreCurrencyCode = "USD" },
                    Ucp = new MerchelloStoreUcpSettings
                    {
                        PublicBaseUrl = "https://default.example",
                        CapabilityOrder = false,
                        WebhookTimeoutSeconds = 10
                    }
                };
            });

        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        var invoiceFactory = new InvoiceFactory(currencyService);
        var orderFactory = new OrderFactory();

        var invoice = invoiceFactory.CreateForImport(new ImportInvoiceCreationParameters
        {
            InvoiceNumber = "UCP-B-001",
            CustomerId = Guid.NewGuid(),
            StoreId = storeBId,
            BillingAddress = new Core.Locality.Models.Address { Name = "Buyer", Email = "b@example.com", CountryCode = "GB" },
            ShippingAddress = new Core.Locality.Models.Address { Name = "Buyer", Email = "b@example.com", CountryCode = "GB" },
            CurrencyCode = "GBP",
            StoreCurrencyCode = "GBP",
            SubTotal = 50m,
            AdjustedSubTotal = 50m,
            Total = 50m,
            DateCreatedUtc = DateTime.UtcNow,
            Source = new InvoiceSource
            {
                Type = Core.Constants.InvoiceSources.Ucp,
                SourceId = "https://agent.example/profile",
                Metadata = new Dictionary<string, object>
                {
                    [Core.Constants.UcpMetadataKeys.WebhookUrl] = "https://93.184.216.34/ucp/webhook"
                }
            }
        });
        var order = orderFactory.Create(invoice, Guid.NewGuid(), Guid.Empty, status: OrderStatus.Shipped);
        invoice.Orders = [order];

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock.Setup(s => s.GetInvoiceAsync(invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var httpHandler = new RecordingHttpHandler();
        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        httpClientFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(httpHandler));

        var signingKeyStoreMock = new Mock<ISigningKeyStore>();
        signingKeyStoreMock.Setup(k => k.GetCurrentKeyIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync("kid-1");

        var signerMock = new Mock<IUcpHttpMessageSigner>();
        var pubMock = new Mock<IMerchelloNotificationPublisher>();

        using var host = new InMemoryMerchelloTestHost();
        var handler = new UcpOrderWebhookHandler(
            invoiceServiceMock.Object,
            new UcpOrderMapper(currencyService),
            new UcpWebhookDeliveryService(
                host.ScopeProvider,
                signerMock.Object,
                signingKeyStoreMock.Object,
                httpClientFactoryMock.Object,
                pubMock.Object,
                Options.Create(new ProtocolSettings()),
                Options.Create(new MerchelloSettings()),
                Options.Create(new WebhookSettings()),
                NullLogger<UcpWebhookDeliveryService>.Instance,
                storeSettingsMock.Object,
                storeContext),
            pubMock.Object,
            Options.Create(new ProtocolSettings()),
            NullLogger<UcpOrderWebhookHandler>.Instance,
            Options.Create(new MerchelloSettings()),
            storeSettingsMock.Object,
            storeContext,
            multiStoreMock.Object);

        using (storeContext.BeginAllStoresScope())
        {
            await handler.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Processing, OrderStatus.Shipped), CancellationToken.None);
        }

        httpHandler.SentRequests.Count.ShouldBe(1);
        var sentReq = httpHandler.SentRequests[0];
        sentReq.Headers.GetValues(ProtocolHeaders.UcpAgent).Single()
            .ShouldContain("https://store-b.example/.well-known/ucp");
        httpHandler.SentBodies[0].ShouldContain("https://store-b.example");
    }

    [Fact]
    public async Task S02_05_And_S02_06_AllStoresWriteGuard_SnapshotStoreKeyMismatch_TaxRateCollision_AndDeployEmptyGuid()
    {
        using var host = new InMemoryMerchelloTestHost(storeCurrencyCode: "USD", defaultShippingCountry: "US");
        var storeContext = new StoreContext();

        var defaultStore = new StoreBuilder()
            .WithStoreKey("default")
            .WithDisplayName("Default Store")
            .WithCurrency("USD")
            .WithDefaultCountry("US")
            .AsDefault(true)
            .Build();
        var ukStore = new StoreBuilder()
            .WithStoreKey("uk")
            .WithDisplayName("UK Store")
            .WithCurrency("GBP")
            .WithDefaultCountry("GB")
            .AsDefault(false)
            .Build();

        var collidingRateId = GuidExtensions.NewSequentialGuid;
        await host.SeedAsync(db =>
        {
            db.MerchelloStores.AddRange(defaultStore, ukStore);
            db.TaxGroups.Add(new TaxGroup
            {
                Id = GuidExtensions.NewSequentialGuid,
                Name = "Existing US Tax",
                TaxPercentage = 5m,
                Rates =
                [
                    new TaxGroupRate
                    {
                        Id = collidingRateId,
                        CountryCode = "US",
                        RegionCode = "CA",
                        TaxPercentage = 7.25m
                    }
                ]
            });
            return Task.CompletedTask;
        });

        var configSyncService = new StoreConfigSyncService(host.ScopeProvider, storeContext);

        // S02-05: ConfigSyncApiController & StoreConfigSyncService reject AllStoresScope mutations
        var configController = new ConfigSyncApiController(configSyncService, storeContext: storeContext);
        using (storeContext.BeginAllStoresScope())
        {
            var ctrlResult = await configController.ImportConfig(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                Snapshot = new StoreConfigSnapshotDto { StoreKey = "default" }
            });
            ctrlResult.ShouldBeOfType<ConflictObjectResult>();

            var svcResult = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                Snapshot = new StoreConfigSnapshotDto { StoreKey = "default" }
            });
            svcResult.Success.ShouldBeFalse();
        }

        // S02-05: MerchelloStoreSettingsService rejects AllStoresScope mutations across all write methods
        var settingsMonitorMock = new Mock<IOptionsMonitor<MerchelloSettings>>();
        settingsMonitorMock.Setup(m => m.CurrentValue).Returns(host.Settings);
        var checkoutMon = new Mock<IOptionsMonitor<CheckoutSettings>>();
        checkoutMon.Setup(m => m.CurrentValue).Returns(new CheckoutSettings());
        var abMon = new Mock<IOptionsMonitor<AbandonedCheckoutSettings>>();
        abMon.Setup(m => m.CurrentValue).Returns(new AbandonedCheckoutSettings());
        var remMon = new Mock<IOptionsMonitor<Core.Accounting.InvoiceReminderSettings>>();
        remMon.Setup(m => m.CurrentValue).Returns(new Core.Accounting.InvoiceReminderSettings());
        var emailMon = new Mock<IOptionsMonitor<Core.Email.EmailSettings>>();
        emailMon.Setup(m => m.CurrentValue).Returns(new Core.Email.EmailSettings());

        var storeSettingsService = new MerchelloStoreSettingsService(
            host.ScopeProvider,
            Mock.Of<ICacheService>(),
            settingsMonitorMock.Object,
            checkoutMon.Object,
            abMon.Object,
            remMon.Object,
            emailMon.Object,
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<Core.Shared.Services.Interfaces.IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance,
            storeContext: storeContext);

        using (storeContext.BeginAllStoresScope())
        {
            (await storeSettingsService.SaveStoreConfigurationAsync(new StoreConfigurationDto { StoreKey = "default" })).Success.ShouldBeFalse();
            (await storeSettingsService.SwitchStoreModeAsync(StoreMode.Simple)).Success.ShouldBeFalse();
            (await storeSettingsService.MarkSetupSkippedAsync()).Success.ShouldBeFalse();
            (await storeSettingsService.SetGettingStartedDismissedAsync(true)).Success.ShouldBeFalse();
        }

        // S02-06 (1): Mismatched snapshot.StoreKey is rejected without mutating default store
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var mismatchRes = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                Snapshot = new StoreConfigSnapshotDto
                {
                    StoreKey = "uk",
                    StoreSettings = new StoreConfigSettingsSnapshotDto
                    {
                        StoreKey = "uk",
                        DisplayName = "Should Not Overwrite Default",
                        StoreCurrencyCode = "GBP"
                    }
                }
            });
            mismatchRes.Success.ShouldBeFalse();
            mismatchRes.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("does not match active store", StringComparison.OrdinalIgnoreCase));

            // S02-06 (2): New TaxGroup with colliding TaxGroupRate.Id succeeds cleanly with freshly allocated ID
            var collisionRes = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                IncludeStoreSettings = false,
                IncludeTaxGroups = true,
                Snapshot = new StoreConfigSnapshotDto
                {
                    StoreKey = "default",
                    TaxGroups =
                    [
                        new ConfigSyncTaxGroupDto
                        {
                            Id = GuidExtensions.NewSequentialGuid,
                            Name = "UK VAT Imported",
                            TaxPercentage = 20m,
                            Rates =
                            [
                                new ConfigSyncTaxGroupRateDto
                                {
                                    Id = collidingRateId,
                                    CountryCode = "GB",
                                    TaxPercentage = 20m
                                }
                            ]
                        }
                    ]
                }
            });
            collisionRes.Success.ShouldBeTrue(string.Join("; ", collisionRes.Messages.Select(m => m.Message)));
        }

        // S02-06 (3): MerchelloStoreConfigDeployConnector with StoreId = Guid.Empty & StoreKey = "uk"
        // MUST NOT call GetStoreByIdAsync(Guid.Empty) (which resolves Default Store!) and MUST resolve "uk" by key!
        StoreConfigSnapshotDto exportedUkSnapshot;
        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false))
        {
            exportedUkSnapshot = await configSyncService.ExportAsync();
        }
        exportedUkSnapshot.StoreKey.ShouldBe("uk");

        var exportWrapperMock = new Mock<Core.ConfigSync.Services.Interfaces.IStoreConfigSyncService>();
        exportWrapperMock.Setup(s => s.ExportAsync(It.IsAny<CancellationToken>())).ReturnsAsync(exportedUkSnapshot);
        exportWrapperMock
            .Setup(s => s.PreviewDiffAsync(It.IsAny<ConfigSyncImportRequestDto>(), It.IsAny<CancellationToken>()))
            .Returns((ConfigSyncImportRequestDto req, CancellationToken ct) => configSyncService.PreviewDiffAsync(req, ct));
        exportWrapperMock
            .Setup(s => s.ImportAsync(It.IsAny<ConfigSyncImportRequestDto>(), It.IsAny<CancellationToken>()))
            .Returns((ConfigSyncImportRequestDto req, CancellationToken ct) => configSyncService.ImportAsync(req, ct));

        var strictMultiStoreMock = new Mock<IMerchelloMultiStoreService>(MockBehavior.Strict);
        var emptyIdUkStore = new MerchelloStore { Id = Guid.Empty, StoreKey = "uk", DisplayName = "UK Store", IsDefault = false };
        strictMultiStoreMock
            .Setup(m => m.GetStoreByIdAsync(Guid.Empty, It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyIdUkStore);
        strictMultiStoreMock
            .Setup(m => m.GetStoreByKeyAsync("uk", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ukStore);

        var connector = new MerchelloStoreConfigDeployConnector(exportWrapperMock.Object, strictMultiStoreMock.Object, storeContext);
        var udi = new GuidUdi(MerchelloDeployConstants.StoreConfigEntityType, Guid.Empty);
        var emptyIdArtifact = await connector.GetArtifactAsync(udi);
        emptyIdArtifact.ShouldNotBeNull();
        emptyIdArtifact!.StoreId.ShouldBe(Guid.Empty);
        emptyIdArtifact.StoreKey.ShouldBe("uk");

        // Now verify ProcessAsync & ProcessDryRunAsync NEVER invoke GetStoreByIdAsync(Guid.Empty)!
        strictMultiStoreMock.Invocations.Clear();
        strictMultiStoreMock
            .Setup(m => m.GetStoreByIdAsync(Guid.Empty, It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("GetStoreByIdAsync(Guid.Empty) must not be called!"));

        var dryRunDiff = await connector.ProcessDryRunAsync(emptyIdArtifact);
        dryRunDiff.ShouldNotBeNull();
        var processRes = await connector.ProcessAsync(emptyIdArtifact);
        processRes.Success.ShouldBeTrue(string.Join("; ", processRes.Messages.Select(m => m.Message)));

        strictMultiStoreMock.Verify(m => m.GetStoreByKeyAsync("uk", It.IsAny<CancellationToken>()), Times.Exactly(2));
        strictMultiStoreMock.Verify(m => m.GetStoreByIdAsync(Guid.Empty, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S02_08_RuntimePathsNeverInvokeSyncGetRuntimeSettings()
    {
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings { StoreCurrencyCode = "EUR" },
            Checkout = new CheckoutSettings { BillingPhoneRequired = true }
        };

        var strictSettings = new Mock<IMerchelloStoreSettingsService>(MockBehavior.Strict);
        strictSettings.Setup(s => s.GetRuntimeSettings())
            .Throws(new InvalidOperationException("Blocking GetRuntimeSettings() must never be invoked!"));
        strictSettings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtime);
        strictSettings.Setup(s => s.TryGetCachedRuntimeSettings())
            .Returns(runtime);

        var validator = new CheckoutValidator(
            Options.Create(new CheckoutSettings { BillingPhoneRequired = false }),
            strictSettings.Object);

        var asyncErrors = await validator.ValidateAddressRequestAsync(new SaveAddressesRequestDto
        {
            Email = "buyer@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Buyer",
                AddressOne = "1 High St",
                TownCity = "London",
                PostalCode = "SW1A 1AA",
                CountryCode = "GB",
                Phone = null
            },
            ShippingSameAsBilling = true
        });
        asyncErrors.ContainsKey("billing.phone").ShouldBeTrue();

        var syncErrors = validator.ValidateAddress(new AddressDto
        {
            Name = "Buyer",
            AddressOne = "1 High St",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB",
            Phone = null
        }, "billing");
        syncErrors.ContainsKey("billing.phone").ShouldBeTrue();

        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(sp => sp.GetService(typeof(IMerchelloStoreSettingsService))).Returns(strictSettings.Object);
        var httpCtxAccessor = new Mock<IHttpContextAccessor>();
        httpCtxAccessor.Setup(a => a.HttpContext).Returns(new DefaultHttpContext { RequestServices = spMock.Object });
        var resolver = new ShippingCostResolver(
            currencyService: new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" })),
            settings: Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            httpContextAccessor: httpCtxAccessor.Object);

        var cost = resolver.ResolvePriceTierCost(
            [
                new ShippingPriceTier
                {
                    CountryCode = "*",
                    MinOrderTotal = 0m,
                    Rate = 10m,
                    RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal
                }
            ],
            orderSubTotal: 100m,
            orderTax: 0m,
            countryCode: "DE",
            regionCode: null);
        cost.ShouldBe(10m);

        strictSettings.Verify(s => s.GetRuntimeSettings(), Times.Never);
    }

    [Fact]
    public async Task S11_02_MerchelloStoreSettingsService_EmptyAllowedAgents_PersistsAndReturnsDenyAllEmptyList()
    {
        using var host = new InMemoryMerchelloTestHost(storeCurrencyCode: "USD", defaultShippingCountry: "US");
        var storeContext = new StoreContext();
        var defaultStore = new StoreBuilder()
            .WithStoreKey("default")
            .WithDisplayName("Default Store")
            .WithCurrency("USD")
            .WithDefaultCountry("US")
            .AsDefault(true)
            .Build();
        await host.SeedAsync(db =>
        {
            db.MerchelloStores.Add(defaultStore);
            return Task.CompletedTask;
        });

        var settingsMonitorMock = new Mock<IOptionsMonitor<MerchelloSettings>>();
        settingsMonitorMock.Setup(m => m.CurrentValue).Returns(host.Settings);
        var checkoutMon = new Mock<IOptionsMonitor<CheckoutSettings>>();
        checkoutMon.Setup(m => m.CurrentValue).Returns(new CheckoutSettings());
        var abMon = new Mock<IOptionsMonitor<AbandonedCheckoutSettings>>();
        abMon.Setup(m => m.CurrentValue).Returns(new AbandonedCheckoutSettings());
        var remMon = new Mock<IOptionsMonitor<Core.Accounting.InvoiceReminderSettings>>();
        remMon.Setup(m => m.CurrentValue).Returns(new Core.Accounting.InvoiceReminderSettings());
        var emailMon = new Mock<IOptionsMonitor<Core.Email.EmailSettings>>();
        emailMon.Setup(m => m.CurrentValue).Returns(new Core.Email.EmailSettings());
        var protocolMon = new Mock<IOptionsMonitor<ProtocolSettings>>();
        protocolMon.Setup(m => m.CurrentValue).Returns(new ProtocolSettings
        {
            Ucp = new UcpSettings { AllowedAgents = ["*"] }
        });

        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, Func<CancellationToken, Task<MerchelloStore>>, TimeSpan?, IEnumerable<string>?, CancellationToken>(
                (_, factory, _, _, ct) => factory(ct));

        var storeSettingsService = new MerchelloStoreSettingsService(
            host.ScopeProvider,
            cacheMock.Object,
            settingsMonitorMock.Object,
            checkoutMon.Object,
            abMon.Object,
            remMon.Object,
            emailMon.Object,
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<Core.Shared.Services.Interfaces.IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance,
            protocolOptions: protocolMon.Object,
            storeContext: storeContext);

        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var config = await storeSettingsService.GetStoreConfigurationAsync();
            config.Ucp.AllowedAgents = [];
            var saveResult = await storeSettingsService.SaveStoreConfigurationAsync(config);
            saveResult.Success.ShouldBeTrue();

            var reloadedConfig = await storeSettingsService.GetStoreConfigurationAsync();
            reloadedConfig.Ucp.AllowedAgents.ShouldNotBeNull();
            reloadedConfig.Ucp.AllowedAgents.ShouldBeEmpty();

            var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
            runtime.Ucp.AllowedAgents.ShouldNotBeNull();
            runtime.Ucp.AllowedAgents.ShouldBeEmpty();
            runtime.Protocols.Ucp.AllowedAgents.ShouldNotBeNull();
            runtime.Protocols.Ucp.AllowedAgents.ShouldBeEmpty();

            // Simulate transient DB/cache load failure -> GetRuntimeSettingsAsync must fail closed ([])
            cacheMock
                .Setup(c => c.GetOrCreateAsync(
                    It.IsAny<string>(),
                    It.IsAny<Func<CancellationToken, Task<MerchelloStore>>>(),
                    It.IsAny<TimeSpan?>(),
                    It.IsAny<IEnumerable<string>?>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Simulated transient DB failure"));
            MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();

            var fallbackRuntime = await storeSettingsService.GetRuntimeSettingsAsync();
            fallbackRuntime.Ucp.AllowedAgents.ShouldNotBeNull();
            fallbackRuntime.Ucp.AllowedAgents.ShouldBeEmpty();
            fallbackRuntime.Protocols.Ucp.AllowedAgents.ShouldNotBeNull();
            fallbackRuntime.Protocols.Ucp.AllowedAgents.ShouldBeEmpty();
        }
    }

    [Fact]
    public void S11_02_ApplyConfiguredUcpAllowedAgents_EmptyJsonArray_PreservesDenyAllEmptyList()
    {
        static ProtocolSettings Bind(string json)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var config = new ConfigurationBuilder()
                .AddJsonStream(stream)
                .Build();
            var options = new ProtocolSettings();
            config.GetSection("Merchello:Protocols").Bind(options);
            MerchelloBuilderExtensions.ApplyConfiguredUcpAllowedAgents(config, options);
            return options;
        }

        // Explicit empty array -> deny-all (never falls back to ["*"])
        var emptyResult = Bind("""{"Merchello":{"Protocols":{"Ucp":{"AllowedAgents":[]}}}}""");
        emptyResult.Ucp.AllowedAgents.ShouldBeEmpty();

        // Explicit list -> replaces default ["*"] without appending
        var explicitResult = Bind("""{"Merchello":{"Protocols":{"Ucp":{"AllowedAgents":["https://agent.example"]}}}}""");
        explicitResult.Ucp.AllowedAgents.ShouldBe(["https://agent.example"]);

        // Omitted -> preserves default wildcard ["*"]
        var omittedResult = Bind("""{"Merchello":{"Protocols":{"Ucp":{"WebhookTimeoutSeconds":15}}}}""");
        omittedResult.Ucp.AllowedAgents.ShouldBe(["*"]);
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> SentRequests { get; } = [];
        public List<string> SentBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentRequests.Add(request);
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            SentBodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }
}
