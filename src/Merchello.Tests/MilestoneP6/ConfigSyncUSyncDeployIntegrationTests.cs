using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.Email.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Deploy.Connectors;
using Merchello.Deploy.Models;
using Merchello.Testing.Builders;
using Merchello.Testing.Host;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Xunit;

namespace Merchello.Tests.MilestoneP6;

public class ConfigSyncUSyncDeployIntegrationTests
{
    private static MerchelloMultiStoreService CreateMultiStoreService(InMemoryMerchelloTestHost host)
    {
        var cacheMock = new Mock<ICacheService>();
        cacheMock.Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<Core.Settings.Models.MerchelloStore>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<Core.Settings.Models.MerchelloStore>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));

        var monitorMock = new Mock<IOptionsMonitor<MerchelloSettings>>();
        monitorMock.Setup(m => m.CurrentValue).Returns(host.Settings);

        return new MerchelloMultiStoreService(
            host.ScopeProvider,
            new MerchelloStoreFactory(),
            cacheMock.Object,
            monitorMock.Object,
            NullLogger<MerchelloMultiStoreService>.Instance);
    }

    [Fact]
    public async Task CoreConfigSync_ExportPreviewImport_IsDeterministicIdempotentAndZeroSecretZeroPii()
    {
        using var sourceHost = new InMemoryMerchelloTestHost(storeCurrencyCode: "GBP", defaultShippingCountry: "GB");
        using var targetHost = new InMemoryMerchelloTestHost(storeCurrencyCode: "USD", defaultShippingCountry: "US");

        var store = new StoreBuilder()
            .WithStoreKey("uk-flagship")
            .WithDisplayName("UK Flagship")
            .WithCurrency("GBP")
            .WithDefaultCountry("GB")
            .WithPricesIncludeTax(true, shippingPricesIncludeTax: true, homeTaxCountryCode: "GB")
            .WithInvoicePrefix("UK-", "UK-{YYYY}-{SEQ:0000}")
            .AsDefault(true)
            .Build();

        var customer = new CustomerBuilder()
            .WithEmail("private-pii-buyer@example.com")
            .WithName("Confidential", "Buyer")
            .Build();

        var invoice = new InvoiceBuilder()
            .WithStoreId(store.Id)
            .WithCustomer(customer)
            .WithInvoiceNumber("UK-2026-0001")
            .WithCurrency("GBP", "£")
            .AddLineItem("Heritage Coat", 120m, 1, "COAT-1", 20m)
            .Build();

        var taxGroupId = GuidExtensions.NewSequentialGuid;
        var marketId = GuidExtensions.NewSequentialGuid;

        await sourceHost.SeedAsync(db =>
        {
            db.MerchelloStores.Add(store);
            db.Customers.Add(customer);
            db.Invoices.Add(invoice);
            db.TaxGroups.Add(new TaxGroup
            {
                Id = taxGroupId,
                Name = "UK Standard VAT",
                TaxPercentage = 20m,
                Rates =
                [
                    new TaxGroupRate { Id = GuidExtensions.NewSequentialGuid, TaxGroupId = taxGroupId, CountryCode = "GB", TaxPercentage = 20m }
                ]
            });
            db.Markets.Add(new Market
            {
                Id = marketId,
                StoreId = store.Id,
                Alias = "eu-eur",
                Name = "European Union",
                CurrencyCode = "EUR",
                DefaultCulture = "de-DE",
                PercentageAdjustment = 5m,
                RoundingRule = MarketRoundingRule.Dot99,
                PricesIncludeTax = true,
                Countries =
                [
                    new MarketCountry { MarketId = marketId, CountryCode = "DE" },
                    new MarketCountry { MarketId = marketId, CountryCode = "FR" }
                ]
            });
            db.CustomOrderStatuses.Add(new CustomOrderStatus
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = store.Id,
                Alias = "awaiting-engraving",
                Name = "Awaiting Engraving",
                ColorHex = "#0ea5e9",
                MappedOrderStatus = OrderStatus.Processing,
                IsActive = true
            });
            db.DocumentTemplates.Add(new DocumentTemplate
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = store.Id,
                Alias = "uk-vat-invoice",
                Name = "UK VAT Invoice",
                TemplateType = DocumentTemplateType.Print,
                EntityType = DocumentEntityType.Invoice,
                OutputFormat = DocumentOutputFormat.Pdf,
                TemplateContent = "<h1>VAT Invoice</h1>",
                IsEnabled = true
            });
            db.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = store.Id,
                Name = "Order Confirmation",
                Topic = "order.created",
                Enabled = true,
                TemplatePath = "OrderConfirmation.cshtml",
                ToExpression = "{{order.customerEmail}}",
                SubjectExpression = "Order #{{order.orderNumber}} Confirmed"
            });
            // Provider setting containing sensitive secret JSON that MUST NEVER be exported
            db.ProviderConfigurations.Add(new PaymentProviderSetting
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = store.Id,
                ProviderKey = "stripe",
                DisplayName = "Stripe Live",
                IsEnabled = true,
                SettingsJson = """{"secretKey":"sk_live_NEVER_EXPORT_99999","webhookSecret":"whsec_NEVER_EXPORT"}"""
            });
            return Task.CompletedTask;
        });

        // Target starts with a default store row ready to receive config
        await targetHost.SeedAsync(db =>
        {
            db.MerchelloStores.Add(new StoreBuilder().WithStoreKey("uk-flagship").WithCurrency("USD").AsDefault(true).Build());
            return Task.CompletedTask;
        });

        // 1. Export from source and audit zero-secret & zero-PII
        var snapshot = await sourceHost.StoreConfigSyncService.ExportAsync();
        var serialized = JsonSerializer.Serialize(snapshot);

        serialized.ShouldNotContain("sk_live_NEVER_EXPORT_99999");
        serialized.ShouldNotContain("whsec_NEVER_EXPORT");
        serialized.ShouldNotContain("private-pii-buyer@example.com");
        serialized.ShouldNotContain("UK-2026-0001");

        snapshot.StoreKey.ShouldBe("uk-flagship");
        snapshot.StoreSettings.ShouldNotBeNull();
        snapshot.StoreSettings.StoreCurrencyCode.ShouldBe("GBP");
        snapshot.StoreSettings.PricesIncludeTax.ShouldBeTrue();
        snapshot.TaxGroups.Count.ShouldBe(1);
        snapshot.Markets.Count.ShouldBe(1);
        snapshot.Markets[0].CountryCodes.ShouldBe(["DE", "FR"]);
        snapshot.CustomOrderStatuses.Count.ShouldBe(1);
        snapshot.DocumentTemplates.Count.ShouldBe(1);
        snapshot.EmailTemplates.Count.ShouldBe(1);
        snapshot.ProviderMetadata.Count.ShouldBe(1);
        snapshot.ProviderMetadata[0].ProviderKey.ShouldBe("stripe");

        // 2. Dry-run preview on target must NOT write anything
        var preview = await targetHost.StoreConfigSyncService.PreviewDiffAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = snapshot,
            DryRun = true
        });
        preview.DryRun.ShouldBeTrue();
        preview.CreateCount.ShouldBe(5); // TaxGroup, Market, CustomOrderStatus, DocumentTemplate, EmailTemplate
        preview.UpdateCount.ShouldBe(1); // StoreSettings

        await using (var verifyNoWrite = targetHost.CreateDbContext())
        {
            (await verifyNoWrite.Markets.CountAsync()).ShouldBe(0);
            (await verifyNoWrite.TaxGroups.CountAsync()).ShouldBe(0);
        }

        // 3. Apply live import
        var importResult = await targetHost.StoreConfigSyncService.ImportAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = snapshot,
            DryRun = false
        });
        importResult.Success.ShouldBeTrue();
        importResult.ResultObject.ShouldNotBeNull();
        importResult.ResultObject.DryRun.ShouldBeFalse();
        importResult.ResultObject.CreateCount.ShouldBe(5);
        importResult.ResultObject.UpdateCount.ShouldBe(1);

        // 4. Second dry-run preview MUST be 100% idempotent (0 creates, 0 updates)
        var secondPreview = await targetHost.StoreConfigSyncService.PreviewDiffAsync(new ConfigSyncImportRequestDto
        {
            Snapshot = snapshot,
            DryRun = true
        });
        secondPreview.CreateCount.ShouldBe(0);
        secondPreview.UpdateCount.ShouldBe(0);
        secondPreview.UnchangedCount.ShouldBe(6);

        await using (var verifyTarget = targetHost.CreateDbContext())
        {
            var importedMarket = await verifyTarget.Markets.Include(m => m.Countries).SingleAsync();
            importedMarket.Alias.ShouldBe("eu-eur");
            importedMarket.Countries.Select(c => c.CountryCode).OrderBy(c => c).ShouldBe(["DE", "FR"]);
            importedMarket.PercentageAdjustment.ShouldBe(5m);

            var importedStore = await verifyTarget.MerchelloStores.SingleAsync();
            importedStore.StoreCurrencyCode.ShouldBe("GBP");
            importedStore.PricesIncludeTax.ShouldBeTrue();
            importedStore.InvoiceNumberTemplate.ShouldBe("UK-{YYYY}-{SEQ:0000}");
        }
    }

    [Fact]
    public async Task MerchelloUSyncService_ExportsJsonAndXmlManifest_AndImportsIntoTargetEnvironment()
    {
        using var sourceHost = new InMemoryMerchelloTestHost("EUR", "DE");
        using var targetHost = new InMemoryMerchelloTestHost("USD", "US");

        var store = new StoreBuilder()
            .WithStoreKey("dach")
            .WithDisplayName("DACH Store")
            .WithCurrency("EUR")
            .WithDefaultCountry("DE")
            .AsDefault(true)
            .Build();

        await sourceHost.SeedAsync(db =>
        {
            db.MerchelloStores.Add(store);
            db.CustomOrderStatuses.Add(new CustomOrderStatus
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = store.Id,
                Alias = "customs-cleared",
                Name = "Customs Cleared",
                ColorHex = "#10b981",
                MappedOrderStatus = OrderStatus.Shipped,
                IsActive = true
            });
            return Task.CompletedTask;
        });

        await targetHost.SeedAsync(db =>
        {
            db.MerchelloStores.Add(new StoreBuilder().WithId(store.Id).WithStoreKey("dach").WithCurrency("USD").AsDefault(true).Build());
            return Task.CompletedTask;
        });

        var tempFolder = Path.Combine(Path.GetTempPath(), $"merchello-usync-test-{Guid.NewGuid():N}");
        try
        {
            var envMock = new Mock<IWebHostEnvironment>();
            envMock.Setup(e => e.ContentRootPath).Returns(tempFolder);

            var sourceMultiStore = CreateMultiStoreService(sourceHost);
            var targetMultiStore = CreateMultiStoreService(targetHost);

            var sourceUSync = new MerchelloUSyncService(
                sourceHost.StoreConfigSyncService,
                sourceMultiStore,
                sourceHost.StoreContext,
                envMock.Object,
                Options.Create(new MerchelloUSyncOptions()));

            var targetUSync = new MerchelloUSyncService(
                targetHost.StoreConfigSyncService,
                targetMultiStore,
                targetHost.StoreContext,
                envMock.Object,
                Options.Create(new MerchelloUSyncOptions()));

            var exportSummary = await sourceUSync.ExportToFolderAsync();
            exportSummary.StoresProcessed.ShouldBe(1);
            exportSummary.WrittenFiles.Count.ShouldBe(2);
            exportSummary.WrittenFiles.ShouldContain(f => f.EndsWith("dach.json", StringComparison.OrdinalIgnoreCase));
            exportSummary.WrittenFiles.ShouldContain(f => f.EndsWith("dach.config", StringComparison.OrdinalIgnoreCase));

            var reportSummary = await targetUSync.ReportFromFolderAsync();
            reportSummary.StoreDiffs.Sum(d => d.CreateCount).ShouldBe(1);
            reportSummary.StoreDiffs.Sum(d => d.UpdateCount).ShouldBe(1);

            var importSummary = await targetUSync.ImportFromFolderAsync();
            importSummary.StoresProcessed.ShouldBe(1);
            importSummary.StoreDiffs.Sum(d => d.CreateCount).ShouldBe(1);
            importSummary.StoreDiffs.Sum(d => d.UpdateCount).ShouldBe(1);

            var secondReport = await targetUSync.ReportFromFolderAsync();
            secondReport.StoreDiffs.Sum(d => d.CreateCount).ShouldBe(0);
            secondReport.StoreDiffs.Sum(d => d.UpdateCount).ShouldBe(0);
        }
        finally
        {
            if (Directory.Exists(tempFolder))
            {
                Directory.Delete(tempFolder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MerchelloDeployConnector_RegistersUdiAndTransfersPackageAcrossEnvironments()
    {
        UdiParser.RegisterUdiType(MerchelloDeployConstants.StoreConfigEntityType, UdiType.GuidUdi);

        using var sourceHost = new InMemoryMerchelloTestHost("GBP", "GB");
        using var targetHost = new InMemoryMerchelloTestHost("USD", "US");

        var store = new StoreBuilder()
            .WithStoreKey("cloud-store")
            .WithDisplayName("Cloud Store")
            .WithCurrency("GBP")
            .WithDefaultCountry("GB")
            .AsDefault(true)
            .Build();

        await sourceHost.SeedAsync(db =>
        {
            db.MerchelloStores.Add(store);
            db.DocumentTemplates.Add(new DocumentTemplate
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = store.Id,
                Alias = "packing-slip-eu",
                Name = "EU Packing Slip",
                TemplateType = DocumentTemplateType.Print,
                EntityType = DocumentEntityType.Order,
                OutputFormat = DocumentOutputFormat.Pdf,
                TemplateContent = "<p>Packing Slip</p>",
                IsEnabled = true
            });
            return Task.CompletedTask;
        });

        await targetHost.SeedAsync(db =>
        {
            db.MerchelloStores.Add(new StoreBuilder().WithId(store.Id).WithStoreKey("cloud-store").WithCurrency("USD").AsDefault(true).Build());
            return Task.CompletedTask;
        });

        var sourceConnector = new MerchelloStoreConfigDeployConnector(
            sourceHost.StoreConfigSyncService,
            CreateMultiStoreService(sourceHost),
            sourceHost.StoreContext);

        var targetConnector = new MerchelloStoreConfigDeployConnector(
            targetHost.StoreConfigSyncService,
            CreateMultiStoreService(targetHost),
            targetHost.StoreContext);

        var udis = await sourceConnector.ListArtifactUdisAsync();
        udis.Count.ShouldBe(1);
        udis[0].EntityType.ShouldBe(MerchelloDeployConstants.StoreConfigEntityType);
        udis[0].Guid.ShouldBe(store.Id);

        var artifact = await sourceConnector.GetArtifactAsync(udis[0]);
        artifact.ShouldNotBeNull();
        artifact.Udi.ShouldBe($"umb://merchello-store-config/{store.Id:N}");
        artifact.ContentHash.Length.ShouldBe(64); // SHA-256 hex

        var packageJson = await sourceConnector.ExportPackageJsonAsync();
        packageJson.ShouldContain("cloud-store");
        packageJson.ShouldContain("packing-slip-eu");

        var dryRunResults = await targetConnector.ImportPackageJsonAsync(packageJson, dryRun: true);
        dryRunResults.Count.ShouldBe(1);
        dryRunResults[0].CreateCount.ShouldBe(1);
        dryRunResults[0].UpdateCount.ShouldBe(1);

        var liveResults = await targetConnector.ImportPackageJsonAsync(packageJson, dryRun: false);
        liveResults.Count.ShouldBe(1);
        liveResults[0].DryRun.ShouldBeFalse();
        liveResults[0].CreateCount.ShouldBe(1);

        await using var verifyTarget = targetHost.CreateDbContext();
        (await verifyTarget.DocumentTemplates.AnyAsync(d => d.Alias == "packing-slip-eu")).ShouldBeTrue();
    }
}
