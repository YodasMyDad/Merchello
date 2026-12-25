using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Deploy.Connectors;
using Merchello.Deploy.Models;
using Merchello.Testing.Builders;
using Merchello.Tests.ConfigSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Deploy;

[Collection("Integration Tests")]
public class MerchelloStoreConfigDeployConnectorTests : IClassFixture<ServiceTestFixture>
{
    private static readonly JsonSerializerOptions CamelCase = new(JsonSerializerDefaults.Web);

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStoreConfigDeployConnector _connector;

    public MerchelloStoreConfigDeployConnectorTests(ServiceTestFixture fixture)
    {
        UdiParser.RegisterUdiType(MerchelloDeployConstants.StoreConfigEntityType, UdiType.GuidUdi);
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _connector = new MerchelloStoreConfigDeployConnector(
            new StoreConfigSyncService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IStoreContext>(),
                _fixture.GetService<ICacheService>()),
            _fixture.GetService<IMerchelloMultiStoreService>(),
            _fixture.GetService<IStoreContext>());
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("linux")]
    public async Task Import_AcceptsAPackageOfTheReleasedVersion(string exportedOn)
    {
        await AddStoresAsync();

        var results = await _connector.ImportPackageJsonAsync(ReleasedConfigFiles.ReadDeployPackage(exportedOn));

        results.Count.ShouldBe(2);
        await using var db = _fixture.CreateDbContext();
        (await db.Markets.SingleAsync()).PercentageAdjustment.ShouldBe(5.5m);
        (await db.DocumentTemplates.SingleAsync()).Alias.ShouldBe("packing-slip");
    }

    [Fact]
    public async Task Import_ReturnsAndLogsTheWarnings()
    {
        await AddStoresAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            db.Add(new Core.Markets.Models.Market { StoreId = ReleasedConfigFiles.UkStoreId, Name = "UK", Alias = "uk", CurrencyCode = "GBP", IsDefault = true, IsActive = false });
            await db.SaveChangesAsync();
        }

        var log = new List<string>();
        var logger = new Mock<ILogger<MerchelloStoreConfigDeployConnector>>();
        logger.Setup(x => x.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(i => log.Add($"{i.Arguments[2]}")));
        using var scope = _fixture.CreateScope();
        var connector = ActivatorUtilities.CreateInstance<MerchelloStoreConfigDeployConnector>(
            scope.ServiceProvider,
            ActivatorUtilities.CreateInstance<StoreConfigSyncService>(scope.ServiceProvider),
            logger.Object);
        var package = await connector.ExportPackageJsonAsync();

        (await connector.ImportPackageJsonAsync(package, dryRun: true)).SelectMany(x => x.Warnings).Count().ShouldBe(1);
        log.ShouldBeEmpty();
        (await connector.ImportPackageJsonAsync(package)).SelectMany(x => x.Warnings).Count().ShouldBe(1);
        log.ShouldHaveSingleItem().ShouldContain("'UK' is not active");
    }

    /// <summary>A Deploy integration can store artifacts itself, and give them to the connector one by one.</summary>
    [Theory]
    [InlineData("windows")]
    [InlineData("linux")]
    public async Task Process_AcceptsArtifactsOfTheReleasedVersionThatTheCallerRead(string exportedOn)
    {
        await AddStoresAsync();
        var artifacts = JsonSerializer.Deserialize<List<MerchelloStoreConfigArtifact>>(ReleasedConfigFiles.ReadDeployPackage(exportedOn), CamelCase)!;

        foreach (var artifact in artifacts)
        {
            (await _connector.ProcessAsync(artifact)).Success.ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData("windows", "\n")]
    [InlineData("linux", "\r\n")]
    public async Task Import_AcceptsAReleasedPackageWithOtherLineEndings(string exportedOn, string newLine)
    {
        await AddStoresAsync();

        (await _connector.ImportPackageJsonAsync(ReleasedConfigFiles.ReadDeployPackage(exportedOn).ReplaceLineEndings(newLine))).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("linux")]
    public async Task Import_OneChangedArtifactOfTheReleasedVersion_IsReported_AndTheOtherIsImported(string exportedOn)
    {
        await AddStoresAsync();
        var package = ReleasedConfigFiles.ReadDeployPackage(exportedOn);
        var changed = package.Replace("\"alias\": \"packing-slip\"", "\"alias\": \"changed\"");
        changed.ShouldNotBe(package);

        var exception = await Should.ThrowAsync<MerchelloDeployImportException>(() => _connector.ImportPackageJsonAsync(changed));

        exception.Results.Count.ShouldBe(1);
        exception.Errors.Single().ShouldContain("'uk'");
        exception.Message.ShouldContain("Export it again");
        await using var db = _fixture.CreateDbContext();
        (await db.CustomOrderStatuses.SingleAsync()).StoreId.ShouldBe(ReleasedConfigFiles.DeStoreId);
        (await db.DocumentTemplates.CountAsync()).ShouldBe(0);
    }

    /// <summary>
    /// The settings that a version knows change. The artifact then has more or fewer properties than the DTO here.
    /// </summary>
    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(MerchelloDeployConstants.ContentHashVersion, true)]
    [InlineData(MerchelloDeployConstants.ContentHashVersion, false)]
    public async Task Import_AcceptsAnArtifactOfAVersionWithOtherSettings(int hashVersion, bool hasMoreSettings)
    {
        await AddStoresAsync();
        var artifact = await ExportUkAsync();
        var storeSettings = artifact["snapshot"]!["storeSettings"]!.AsObject();
        if (hasMoreSettings)
        {
            storeSettings["addedLater"] = "value";
        }
        else
        {
            storeSettings.Remove("backInStock").ShouldBeTrue();
        }

        Sign(artifact, hashVersion);

        (await _connector.ImportPackageJsonAsync($"[{artifact.ToJsonString()}]")).Count.ShouldBe(1);
        (await _connector.ProcessAsync(artifact.Deserialize<MerchelloStoreConfigArtifact>(CamelCase)!)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task Export_GivesTheSameHashForTheSameConfiguration()
    {
        await AddStoresAsync();
        var udi = new GuidUdi(MerchelloDeployConstants.StoreConfigEntityType, ReleasedConfigFiles.UkStoreId);
        var first = await _connector.GetArtifactAsync(udi);
        var previous = CultureInfo.CurrentCulture;
        MerchelloStoreConfigArtifact? second;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            second = await _connector.GetArtifactAsync(udi);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        second!.Snapshot.ExportedAtUtc.ShouldNotBe(first!.Snapshot.ExportedAtUtc);
        second.ContentHash.ShouldBe(first.ContentHash);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.MerchelloStores.SingleAsync(x => x.Id == ReleasedConfigFiles.UkStoreId)).LowStockThreshold = 6;
            await db.SaveChangesAsync();
        }

        (await _connector.GetArtifactAsync(udi))!.ContentHash.ShouldNotBe(first.ContentHash);
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("store id")]
    [InlineData("no hash")]
    [InlineData("no version")]
    [InlineData("unknown old version")]
    [InlineData("no snapshot")]
    public async Task Process_RefusesAChangedArtifact(string change)
    {
        await AddStoresAsync();
        var artifact = await ExportUkAsync();
        switch (change)
        {
            case "settings":
                artifact["snapshot"]!["storeSettings"]!["lowStockThreshold"] = 6;
                break;
            case "store id":
                artifact["storeId"] = ReleasedConfigFiles.DeStoreId;
                break;
            case "no hash":
                artifact["contentHash"] = "";
                break;
            case "no version":
                artifact.Remove("contentHashVersion");
                break;
            case "unknown old version":
                artifact["contentHashVersion"] = 1;
                break;
            case "no snapshot":
                artifact["snapshot"] = null;
                break;
        }

        var read = artifact.Deserialize<MerchelloStoreConfigArtifact>(CamelCase)!;

        var result = await _connector.ProcessAsync(read);
        result.Success.ShouldBeFalse();
        result.Messages.Single().Message!.ShouldContain("changed or damaged");
        (await Should.ThrowAsync<InvalidOperationException>(() => _connector.ProcessDryRunAsync(read))).Message.ShouldContain("'uk'");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Process_RefusesASnapshotThatWasChangedAfterReading(bool isReleasedVersion)
    {
        await AddStoresAsync();
        var artifact = isReleasedVersion
            ? JsonSerializer.Deserialize<List<MerchelloStoreConfigArtifact>>(ReleasedConfigFiles.ReadDeployPackage("windows"), CamelCase)!.Single(x => x.StoreKey == "uk")
            : (await ExportUkAsync()).Deserialize<MerchelloStoreConfigArtifact>(CamelCase)!;
        artifact.Snapshot.TaxGroups[0].TaxPercentage = 1m;

        (await _connector.ProcessAsync(artifact)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task Process_ANewerHashVersion_AsksToUpdateMerchello()
    {
        await AddStoresAsync();
        var artifact = await ExportUkAsync();
        artifact["contentHashVersion"] = MerchelloDeployConstants.ContentHashVersion + 1;

        var result = await _connector.ProcessAsync(artifact.Deserialize<MerchelloStoreConfigArtifact>(CamelCase)!);

        result.Messages.Single().Message!.ShouldContain("Update Merchello");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_AnArtifactThatCannotBeRead_DoesNotStopTheOthers(bool dryRun)
    {
        await AddStoresAsync();
        var artifact = await ExportUkAsync();

        var exception = await Should.ThrowAsync<MerchelloDeployImportException>(() =>
            _connector.ImportPackageJsonAsync($$"""[null, {"storeId":"x"}, {{artifact.ToJsonString()}}]""", dryRun));

        exception.Errors.Count.ShouldBe(2);
        exception.Errors[1].ShouldContain("Artifact 2");
        exception.Results.Single().DryRun.ShouldBe(dryRun);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[{]")]
    public async Task Import_APackageThatIsNotJson_SaysSo(string package) =>
        (await Should.ThrowAsync<JsonException>(() => _connector.ImportPackageJsonAsync(package))).Message.ShouldContain("nothing was imported");

    [Fact]
    public async Task DryRun_ReportsASnapshotThatCannotBeImported()
    {
        await AddStoresAsync();
        var artifact = await ExportUkAsync();
        artifact["snapshot"]!["taxGroups"]![0]!["taxPercentage"] = 200;
        Sign(artifact, MerchelloDeployConstants.ContentHashVersion);

        (await Should.ThrowAsync<InvalidOperationException>(() =>
            _connector.ProcessDryRunAsync(artifact.Deserialize<MerchelloStoreConfigArtifact>(CamelCase)!))).Message.ShouldContain("tax percentage");
    }

    [Fact]
    public async Task Export_HoldsNoCredentials()
    {
        await AddStoresAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.MerchelloStores.SingleAsync(x => x.Id == ReleasedConfigFiles.UkStoreId)).OrderStatusSigningSecret = "NEVER_EXPORT";
            db.ProviderConfigurations.Add(new PaymentProviderSetting
            {
                Id = Guid.NewGuid(),
                StoreId = ReleasedConfigFiles.UkStoreId,
                ProviderKey = "stripe",
                IsEnabled = true,
                SettingsJson = """{"secretKey":"NEVER_EXPORT"}"""
            });
            await db.SaveChangesAsync();
        }

        (await _connector.ExportPackageJsonAsync()).ShouldNotContain("NEVER_EXPORT");
    }

    private async Task<JsonObject> ExportUkAsync() =>
        JsonNode.Parse(await _connector.ExportPackageJsonAsync())!.AsArray().Single(x => x!["storeKey"]!.GetValue<string>() == "uk")!.AsObject();

    /// <summary>Gives an artifact the hash that the exporting version would give it. Version 0 is the rule of 2.14.2.</summary>
    private static void Sign(JsonObject artifact, int hashVersion)
    {
        var snapshot = JsonSerializer.SerializeToElement(artifact["snapshot"]);
        var input = new
        {
            udi = artifact["udi"]!.GetValue<string>(),
            storeId = artifact["storeId"]!.GetValue<string>(),
            storeKey = artifact["storeKey"]!.GetValue<string>(),
            snapshot = hashVersion == 0 ? (object)snapshot : ConfigSyncContentHash.Compute(snapshot)
        };
        artifact["contentHash"] = hashVersion == 0
            ? ConfigSyncContentHash.ComputeFromText(JsonSerializer.Serialize(input, new JsonSerializerOptions { WriteIndented = true }))
            : ConfigSyncContentHash.Compute(JsonSerializer.SerializeToElement(input));
        artifact.Remove("contentHashVersion");
        if (hashVersion != 0)
        {
            artifact["contentHashVersion"] = hashVersion;
        }
    }

    private async Task AddStoresAsync()
    {
        await using var db = _fixture.CreateDbContext();
        db.MerchelloStores.AddRange(
            new StoreBuilder().WithId(ReleasedConfigFiles.UkStoreId).WithStoreKey("uk").WithCurrency("GBP").WithDefaultCountry("GB").AsDefault(true).Build(),
            new StoreBuilder().WithId(ReleasedConfigFiles.DeStoreId).WithStoreKey("de").WithCurrency("EUR").WithDefaultCountry("DE").AsDefault(false).Build());
        db.TaxGroups.Add(new TaxGroup { Id = Guid.NewGuid(), Name = "Reduced", TaxPercentage = 5m });
        await db.SaveChangesAsync();
    }
}
