using System.Data.Common;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Deploy.Connectors;
using Merchello.Deploy.Models;
using Merchello.Testing.Builders;
using Merchello.Tests.TestInfrastructure;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ConfigSync;

/// <summary>Edge cases of importing uSync files and Deploy packages: odd JSON, unreadable files, database errors and concurrency.</summary>
[Collection("Integration Tests")]
public sealed class ConfigFileImportEdgeCaseTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"merchello-config-{Guid.NewGuid():N}");
    private readonly MerchelloUSyncService _uSync;
    private readonly MerchelloStoreConfigDeployConnector _deploy;
    private readonly IWebHostEnvironment _env;

    public ConfigFileImportEdgeCaseTests(ServiceTestFixture fixture)
    {
        UdiParser.RegisterUdiType(MerchelloDeployConstants.StoreConfigEntityType, UdiType.GuidUdi);
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        Directory.CreateDirectory(Folder);
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(x => x.ContentRootPath).Returns(_root);
        _env = env.Object;
        _uSync = Create(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        _deploy = new MerchelloStoreConfigDeployConnector(Sync(), Stores, Ctx);
    }

    private IOptions<MerchelloUSyncOptions> Opt => Options.Create(new MerchelloUSyncOptions { FolderPath = "config" });
    private IMerchelloMultiStoreService Stores => _fixture.GetService<IMerchelloMultiStoreService>();
    private IStoreContext Ctx => _fixture.GetService<IStoreContext>();
    private StoreConfigSyncService Sync(IEFCoreScopeProvider<MerchelloDbContext>? p = null) => new(p ?? _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), Ctx, _fixture.GetService<ICacheService>());
    private MerchelloUSyncService Create(IEFCoreScopeProvider<MerchelloDbContext> p) => new(Sync(p), Stores, Ctx, _env, Opt);
    private string Folder => Path.Combine(_root, "config");
    private string Json(string k) => Path.Combine(Folder, k + ".json");
    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>The hash ignores a null property, but the reader takes the last of two properties with the same name.</summary>
    [Theory]
    [InlineData("\"displayName\": \"United Kingdom\"", "\"displayName\": null")]
    [InlineData("\"storeMode\": \"Simple\"", "\"storeMode\": null")]
    [InlineData("\"invoiceNumberPrefix\": \"INV-\"", "\"invoiceNumberPrefix\": null")]
    public async Task USync_ASecondPropertyWithNull_IsRefused_AndChangesNothing(string original, string added)
    {
        await AddStoresAsync();
        await _uSync.ExportToFolderAsync();
        var text = await File.ReadAllTextAsync(Json("uk"));
        text.ShouldContain(original);
        await File.WriteAllTextAsync(Json("uk"), text.Replace(original, original + ",\n    " + added));

        var ex = await Record.ExceptionAsync(() => _uSync.ImportFromFolderAsync());

        await using var db = _fixture.CreateDbContext();
        var s = await db.MerchelloStores.SingleAsync(x => x.Id == ReleasedConfigFiles.UkStoreId);
        $"{s.DisplayName}|{s.StoreMode}|{s.InvoiceNumberPrefix}".ShouldBe("United Kingdom|Simple|INV-");
        ex.ShouldBeOfType<MerchelloUSyncException>();
    }

    [Theory]
    [InlineData("""{"a":1.0}""", """{"a":1}""", true)]
    [InlineData("""{"a":1e0}""", """{"a":1}""", false)]
    [InlineData("""{"a":10}""", """{"a":1}""", false)]
    [InlineData("""{"a":100.0}""", """{"a":100}""", true)]
    [InlineData("""{"a":-0.0}""", """{"a":0}""", true)]
    [InlineData("""{"a":12345678901234567890.1234567891}""", """{"a":12345678901234567890.1234567892}""", false)]
    [InlineData("""{"a":79228162514264337593543950335}""", """{"a":79228162514264337593543950334}""", false)]
    [InlineData("""{"a":""}""", """{"a":null}""", false)]
    [InlineData("""{"a":[]}""", """{}""", false)]
    [InlineData("""{"a":{}}""", """{}""", false)]
    [InlineData("""{"a":{"b":null}}""", """{"a":{}}""", true)]
    [InlineData("""{"A":1}""", """{"a":1}""", false)]
    [InlineData("""{"a":1,"a":2}""", """{"a":2}""", false)]
    [InlineData("""{"a":1,"a":2}""", """{"a":2,"a":1}""", false)]
    [InlineData("""{"a":"\u00e9"}""", """{"a":"e\u0301"}""", false)]
    [InlineData("""{"a":"\/"}""", """{"a":"/"}""", true)]
    [InlineData("""{"a":"{\"b\":1}"}""", """{"a":"{\"b\": 1}"}""", false)]
    [InlineData("""{"a":[1,[2]]}""", """{"a":[[1],2]}""", false)]
    [InlineData("""{"a":[null]}""", """{"a":[]}""", false)]
    [InlineData("""{"a":"1"}""", """{"a":1}""", false)]
    [InlineData("""{"a,b":1}""", """{"a":1,"b":1}""", false)]
    [InlineData("""{"a":"2026-01-01T00:00:00Z"}""", """{"a":"2026-01-01T01:00:00+01:00"}""", false)]
    public void Hash_Pairs(string x, string y, bool same) => (H(x) == H(y)).ShouldBe(same);

    private static string H(string j) { using var d = JsonDocument.Parse(j); return ConfigSyncContentHash.Compute(d.RootElement); }

    [Theory]
    [InlineData("""{"a":1,"b":[{"c":1}]}""", false)]
    [InlineData("""{"a":{"x":1},"b":{"x":1}}""", false)]
    [InlineData("""[{"x":1},{"x":1}]""", false)]
    [InlineData("""{"a":1,"a":null}""", true)]
    [InlineData("""{"a":1,"A":null}""", true)]
    [InlineData("""{"a":[{"b":{"c":1,"c":1}}]}""", true)]
    public void HasDuplicateProperties_LooksAtEveryLevel(string json, bool expected)
    {
        using var document = JsonDocument.Parse(json);
        ConfigSyncContentHash.HasDuplicateProperties(document.RootElement).ShouldBe(expected);
    }

    /// <summary>The caller read the package itself, with a reader that ignores case.</summary>
    [Fact]
    public async Task Deploy_ASecondPropertyThatDiffersInCase_IsRefused_AlsoWhenTheCallerReadIt()
    {
        await AddStoresAsync();
        var package = (await _deploy.ExportPackageJsonAsync()).Replace("\"storeMode\": \"Simple\"", "\"storeMode\": \"Simple\", \"STOREMODE\": null");
        var artifacts = JsonSerializer.Deserialize<List<MerchelloStoreConfigArtifact>>(package, JsonSerializerOptions.Web)!;

        foreach (var artifact in artifacts)
        {
            (await _deploy.ProcessAsync(artifact)).Success.ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("upper", true)]
    [InlineData("missing new only", false)]
    [InlineData("both missing", false)]
    [InlineData("empty new", false)]
    [InlineData("new element without ours, old correct", true)]
    public async Task USync_HashForms(string form, bool ok)
    {
        await AddStoresAsync();
        await _uSync.ExportToFolderAsync();
        if (form == "missing new only") await ReplaceAsync("uk", "\"lowStockThreshold\": 5", "\"lowStockThreshold\": 6");
        ChangeManifest("uk", i =>
        {
            var c = i.Element("ContentSha256")!;
            if (form == "upper") c.Value = c.Value.ToUpperInvariant();
            if (form is "missing new only" or "both missing" or "new element without ours, old correct") c.Remove();
            if (form == "both missing") i.Element("Sha256")!.Remove();
            if (form == "empty new") c.Value = "";
        });
        ((await Record.ExceptionAsync(() => _uSync.ImportFromFolderAsync())) == null).ShouldBe(ok);
    }

    [Fact]
    public async Task USync_ImportedReleasedFiles_DoNotDifferAfterwards()
    {
        await AddStoresAsync();
        foreach (var f in Directory.GetFiles(ReleasedConfigFiles.GetFolder("windows")).Where(x => !x.EndsWith("deploy-package.json"))) File.Copy(f, Path.Combine(Folder, Path.GetFileName(f)));
        await _uSync.ImportFromFolderAsync();
        (await _uSync.ReportFromFolderAsync()).Files.ShouldAllBe(x => !x.HasChanges);
        await _uSync.ExportToFolderAsync();
        (await _uSync.ReportFromFolderAsync()).Files.ShouldAllBe(x => !x.HasChanges);
    }

    [Fact]
    public async Task Deploy_APackageWithAByteOrderMark_IsAccepted()
    {
        await AddStoresAsync();
        (await _deploy.ImportPackageJsonAsync("\uFEFF" + await _deploy.ExportPackageJsonAsync())).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Deploy_ASecondPropertyWithNull_IsRefused()
    {
        await AddStoresAsync();
        var p = await _deploy.ExportPackageJsonAsync();
        var changed = p.Replace("\"storeMode\": \"Simple\"", "\"storeMode\": \"Simple\", \"checkout\": null, \"displayName\": null");
        changed.ShouldNotBe(p);
        await Should.ThrowAsync<MerchelloDeployImportException>(() => _deploy.ImportPackageJsonAsync(changed));
    }

    [Fact]
    public async Task USync_AnUnreadableManifestWithoutJson_DoesNotStopTheOthers()
    {
        await AddStoresAsync();
        await _uSync.ExportToFolderAsync();
        var orphan = Path.Combine(Folder, "fr.config");
        await File.WriteAllTextAsync(orphan, "<MerchelloStoreConfig />");
        await using var locked = new FileStream(orphan, FileMode.Open, FileAccess.Read, FileShare.None);
        var ex = await Record.ExceptionAsync(() => _uSync.ImportFromFolderAsync());
        ex.ShouldBeOfType<MerchelloUSyncException>().Summary.StoresProcessed.ShouldBe(2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task USync_ADatabaseErrorInOneFile_RollsItBack_AndTheOtherIsImported(int failingSave)
    {
        await AddStoresAsync();
        foreach (var f in Directory.GetFiles(ReleasedConfigFiles.GetFolder("windows")).Where(x => !x.EndsWith("deploy-package.json"))) File.Copy(f, Path.Combine(Folder, Path.GetFileName(f)));
        var interceptor = new FailingSave(failingSave);
        var service = Create(InterceptedScopeProviderFactory.Create(_fixture, interceptor));

        var ex = await Should.ThrowAsync<MerchelloUSyncException>(() => service.ImportFromFolderAsync());

        ex.Summary.Files.Count.ShouldBe(2);
        ex.Summary.Files.Count(x => x.Success).ShouldBe(1);
        ex.ToString().ShouldNotContain("SECRET-IN-SQL");
        await using var db = _fixture.CreateDbContext();
        (await db.CustomOrderStatuses.CountAsync()).ShouldBe(failingSave == 1 ? 0 : 1);   // de.json
        (await db.DocumentTemplates.CountAsync()).ShouldBe(failingSave == 2 ? 0 : 1);     // uk.json
        // and trying again works
        (await _uSync.ImportFromFolderAsync()).Files.ShouldAllBe(x => x.Success);
    }

    [Fact]
    public async Task USync_TwoSitesImportAtOnce_IntoAnEmptyDatabase()
    {
        foreach (var f in Directory.GetFiles(ReleasedConfigFiles.GetFolder("windows"), "uk.*")) File.Copy(f, Path.Combine(Folder, Path.GetFileName(f)));
        var errors = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using var scope = _fixture.CreateScope();
            var sp = scope.ServiceProvider;
            var s = new MerchelloUSyncService(new StoreConfigSyncService((IEFCoreScopeProvider<MerchelloDbContext>)sp.GetService(typeof(IEFCoreScopeProvider<MerchelloDbContext>))!, (IStoreContext)sp.GetService(typeof(IStoreContext))!, (ICacheService)sp.GetService(typeof(ICacheService))!),
                (IMerchelloMultiStoreService)sp.GetService(typeof(IMerchelloMultiStoreService))!, (IStoreContext)sp.GetService(typeof(IStoreContext))!, _env, Opt);
            return await Record.ExceptionAsync(() => s.ImportFromFolderAsync());
        })));
        await using var db = _fixture.CreateDbContext();
        (await db.MerchelloStores.CountAsync()).ShouldBe(1);
        (await db.TaxGroups.GroupBy(x => x.Name).CountAsync()).ShouldBe(await db.TaxGroups.CountAsync());
        errors.Count(x => x == null).ShouldBeGreaterThan(0);
    }

    /// <summary>The first file (de) becomes the default store, uk is refused.</summary>
    [Fact]
    public async Task FirstBoot_WithTwoStores_WhatIsWritten()
    {
        foreach (var f in Directory.GetFiles(ReleasedConfigFiles.GetFolder("windows")).Where(x => !x.EndsWith("deploy-package.json"))) File.Copy(f, Path.Combine(Folder, Path.GetFileName(f)));
        var ex = await Should.ThrowAsync<MerchelloUSyncException>(() => _uSync.ImportFromFolderAsync());
        ex.Summary.Files.Single(x => !x.Success).FileName.ShouldBe("uk.json");
        await using var db = _fixture.CreateDbContext();
        var store = await db.MerchelloStores.SingleAsync();
        (store.StoreKey, store.IsDefault).ShouldBe(("de", true));
    }

    /// <summary>A click on Import while uSync's background start-up runs: Merchello imports nothing. The result list must say so.</summary>
    [Fact]
    public async Task HandImport_WhileTheBackgroundStartRuns_SaysSo_AndAsksToTryAgain()
    {
        var service = new Mock<IMerchelloUSyncService>();
        service.Setup(x => x.ReportFromFolderAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloUSyncRunSummary { Files = [new() { FileName = "uk.json", Diff = new() { UpdateCount = 1 } }] });
        var operations = new Mock<Umbraco.Cms.Core.Services.ILongRunningOperationService>();
        operations.Setup(x => x.GetByTypeAsync("uSync:Startup", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<Umbraco.Cms.Core.Models.LongRunningOperationStatus[]>()))
            .ReturnsAsync(new Umbraco.Cms.Core.Models.PagedModel<Umbraco.Cms.Core.Models.LongRunningOperation> { Total = 1 });
        var config = new Mock<global::uSync.BackOffice.Configuration.ISyncConfigService>();
        config.SetupGet(x => x.Settings).Returns(new global::uSync.BackOffice.Configuration.uSyncSettings { BackgroundStartup = true });
        await using var sp = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddScoped(_ => service.Object).AddSingleton(operations.Object).AddSingleton(config.Object).BuildServiceProvider();
        var handler = new Merchello.uSync.Handlers.MerchelloUSyncLifecycleHandler(sp.GetRequiredService<IServiceScopeFactory>(), Opt,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Merchello.uSync.Handlers.MerchelloUSyncLifecycleHandler>.Instance);
        var actions = new List<global::uSync.BackOffice.uSyncAction>();
        await handler.HandleAsync(new global::uSync.BackOffice.uSyncImportCompletedNotification(actions, "All"), CancellationToken.None);
        service.Verify(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>()), Times.Never());
        actions.Single().Success.ShouldBeFalse();
        actions.Single().Message!.ShouldContain("Try again");
    }

    [Fact]
    public async Task Detector_WorksOnThisDatabase()
    {
        var d = new MerchelloUSyncSetupDetector(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
        (await d.IsSetUpAsync()).ShouldBeFalse();
        await using (var db = _fixture.CreateDbContext())
        {
            db.ReturnReasons.AddRange(new Merchello.Core.Returns.Factories.ReturnFactory().CreateDefaultReturnReasons());
            await db.SaveChangesAsync();
            if (Environment.GetEnvironmentVariable("MERCHELLO_TEST_DATABASE") == "sqlserver") db.Database.IsSqlite().ShouldBeFalse();
        }
        (await d.IsSetUpAsync()).ShouldBeFalse();
    }

    private sealed class FailingSave(int failing) : SaveChangesInterceptor
    {
        private int _n;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> r, CancellationToken ct = default) =>
            Interlocked.Increment(ref _n) == failing ? throw new DbUpdateException("database is locked SECRET-IN-SQL") : base.SavingChangesAsync(e, r, ct);
    }

    private void ChangeManifest(string key, Action<XElement> change)
    {
        var f = Path.Combine(Folder, key + ".config");
        var m = XDocument.Load(f);
        change(m.Root!.Element("Info")!);
        m.Save(f);
    }

    private async Task ReplaceAsync(string key, string a, string b)
    {
        var t = await File.ReadAllTextAsync(Json(key));
        t.ShouldContain(a);
        await File.WriteAllTextAsync(Json(key), t.Replace(a, b));
    }

    private async Task AddStoresAsync()
    {
        await using var db = _fixture.CreateDbContext();
        db.MerchelloStores.AddRange(
            new StoreBuilder().WithId(ReleasedConfigFiles.UkStoreId).WithStoreKey("uk").WithDisplayName("United Kingdom").WithCurrency("GBP").WithDefaultCountry("GB").AsDefault(true).Build(),
            new StoreBuilder().WithId(ReleasedConfigFiles.DeStoreId).WithStoreKey("de").WithDisplayName("Deutschland").WithCurrency("EUR").WithDefaultCountry("DE").AsDefault(false).Build());
        db.TaxGroups.Add(new TaxGroup { Id = Guid.NewGuid(), Name = "Reduced", TaxPercentage = 5m });
        await db.SaveChangesAsync();
    }
}
