using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Testing.Builders;
using Merchello.Tests.ConfigSync;
using Merchello.Tests.TestInfrastructure;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.uSync;

[Collection("Integration Tests")]
public sealed class MerchelloUSyncServiceTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private static readonly UTF8Encoding WithMark = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly UTF8Encoding WithoutMark = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ServiceTestFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"merchello-usync-{Guid.NewGuid():N}");
    private readonly MerchelloUSyncService _service;

    public MerchelloUSyncServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        Directory.CreateDirectory(Folder);

        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(x => x.ContentRootPath).Returns(_root);
        _service = new MerchelloUSyncService(
            new StoreConfigSyncService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IStoreContext>(),
                _fixture.GetService<ICacheService>()),
            _fixture.GetService<IMerchelloMultiStoreService>(),
            _fixture.GetService<IStoreContext>(),
            environment.Object,
            Options.Create(new MerchelloUSyncOptions { FolderPath = "config" }));
    }

    private string Folder => Path.Combine(_root, "config");
    private string UkJson => Path.Combine(Folder, "uk.json");
    private string UkManifest => Path.Combine(Folder, "uk.config");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("windows", null, true)]
    [InlineData("windows", "\n", true)]
    [InlineData("windows", "\n", false)]
    [InlineData("linux", null, true)]
    [InlineData("linux", "\r\n", true)]
    [InlineData("linux", "\r\n", false)]
    public async Task Import_AcceptsFilesOfTheReleasedVersion(string exportedOn, string? newLine, bool hasByteOrderMark)
    {
        await AddStoresAsync();
        CopyReleasedFiles(exportedOn);
        foreach (var file in Directory.GetFiles(Folder))
        {
            var text = await File.ReadAllTextAsync(file);
            await File.WriteAllTextAsync(file, newLine == null ? text : text.ReplaceLineEndings(newLine), hasByteOrderMark ? WithMark : WithoutMark);
        }

        var summary = await _service.ImportFromFolderAsync();

        summary.StoresProcessed.ShouldBe(2);
        summary.Files.ShouldAllBe(x => x.Success);
        await using var db = _fixture.CreateDbContext();
        (await db.Markets.SingleAsync()).PercentageAdjustment.ShouldBe(5.5m);
        (await db.DocumentTemplates.SingleAsync()).TemplateContent.ShouldBe("<p>First line</p>\r\n<p>Second line</p>\n<p>€ 5 – 'quoted'</p>");
        (await db.CustomOrderStatuses.SingleAsync()).StoreId.ShouldBe(ReleasedConfigFiles.DeStoreId);
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("linux")]
    public async Task Import_RefusesAChangedFileOfTheReleasedVersion_AndSaysWhichFile(string exportedOn)
    {
        await AddStoresAsync();
        CopyReleasedFiles(exportedOn);
        await ReplaceAsync(UkJson, "\"taxPercentage\": 20", "\"taxPercentage\": 2");

        var exception = await Should.ThrowAsync<MerchelloUSyncException>(() => _service.ImportFromFolderAsync());

        exception.Message.ShouldContain("uk.json");
        exception.Message.ShouldContain("Export it again");
        await using var db = _fixture.CreateDbContext();
        (await db.DocumentTemplates.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Import_ChecksAnOldHashOnlyByTheOldRule()
    {
        await AddStoresAsync();
        CopyReleasedFiles("windows");
        await File.WriteAllTextAsync(UkJson, JsonNode.Parse(await File.ReadAllTextAsync(UkJson))!.ToJsonString());

        var exception = await Should.ThrowAsync<MerchelloUSyncException>(() => _service.ImportFromFolderAsync());

        exception.Summary.Files.Single(x => !x.Success).FileName.ShouldBe("uk.json");
    }

    [Theory]
    [InlineData("line endings of Windows")]
    [InlineData("line endings of Linux")]
    [InlineData("no byte order mark")]
    [InlineData("no indentation")]
    [InlineData("other property order")]
    [InlineData("property of a newer version without a value")]
    public async Task Import_AcceptsAFileThatIsOnlyWrittenDifferently(string difference)
    {
        await AddStoresAsync();
        await _service.ExportToFolderAsync();
        var json = await File.ReadAllTextAsync(UkJson);
        var content = JsonNode.Parse(json)!.AsObject();
        await File.WriteAllTextAsync(UkJson, difference switch
        {
            "line endings of Windows" => json.ReplaceLineEndings("\r\n"),
            "line endings of Linux" => json.ReplaceLineEndings("\n"),
            "no byte order mark" => json,
            "no indentation" => content.ToJsonString(),
            "other property order" => new JsonObject(content.Reverse().Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone()))).ToJsonString(),
            _ => new JsonObject(content.Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone())).Append(KeyValuePair.Create<string, JsonNode?>("addedLater", null))).ToJsonString()
        }, WithoutMark);

        var summary = await _service.ImportFromFolderAsync();

        summary.Files.Count.ShouldBe(2);
        summary.Files.ShouldAllBe(x => x.Success);
    }

    [Fact]
    public async Task Import_RefusesAChangedNewFile_EvenWhenTheHashForOlderVersionsWasCorrected()
    {
        await AddStoresAsync();
        await _service.ExportToFolderAsync();
        await ReplaceAsync(UkJson, "\"lowStockThreshold\": 5", "\"lowStockThreshold\": 6");
        var manifest = XDocument.Load(UkManifest);
        manifest.Root!.Element("Info")!.Element("Sha256")!.Value = ConfigSyncContentHash.ComputeFromText(await File.ReadAllTextAsync(UkJson));
        manifest.Save(UkManifest);

        var exception = await Should.ThrowAsync<MerchelloUSyncException>(() => _service.ImportFromFolderAsync());

        exception.Summary.Files.Single(x => !x.Success).FileName.ShouldBe("uk.json");
    }

    [Fact]
    public async Task Import_AcceptsAFileOfANewerVersionWithMoreSettings()
    {
        await AddStoresAsync();
        await _service.ExportToFolderAsync();
        var content = JsonNode.Parse(await File.ReadAllTextAsync(UkJson))!.AsObject();
        content["storeSettings"]!["addedLater"] = true;
        await File.WriteAllTextAsync(UkJson, content.ToJsonString());
        var manifest = XDocument.Load(UkManifest);
        manifest.Root!.Element("Info")!.Element("ContentSha256")!.Value = ConfigSyncContentHash.Compute(JsonSerializer.SerializeToElement(content));
        manifest.Save(UkManifest);

        (await _service.ImportFromFolderAsync()).Files.ShouldAllBe(x => x.Success);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public async Task Export_WritesWhatEveryServerAndOlderVersionsCanCheck(string culture)
    {
        await AddStoresAsync();
        await _service.ExportToFolderAsync();
        var expected = ReadHash("ContentSha256");
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            await _service.ExportToFolderAsync();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        var json = await File.ReadAllTextAsync(UkJson);
        json.ShouldNotContain("\r");
        ReadHash("ContentSha256").ShouldBe(expected, "Another export time or culture is not another configuration.");
        ReadHash("Sha256").ShouldBe(ConfigSyncContentHash.ComputeFromText(json), "Versions up to 2.14.2 check this one.");
    }

    [Theory]
    [InlineData("changed", "uk.json", "changed or damaged")]
    [InlineData("merge conflict", "uk.json", "not a valid config file")]
    [InlineData("json null", "uk.json", "changed or damaged")]
    [InlineData("no manifest", "uk.json", "'uk.config' is missing")]
    [InlineData("no json", "uk.json", "is missing")]
    [InlineData("no hash", "uk.json", "has no hash")]
    [InlineData("empty hash", "uk.json", "changed or damaged")]
    [InlineData("manifest of another store", "uk.json", "is for the store 'de'")]
    [InlineData("manifest is not XML", "uk.json", "not valid XML")]
    [InlineData("invalid value", "uk.json", "is not valid for the store 'uk'")]
    [InlineData("unknown store", "uk.json", "does not exist on this site")]
    public async Task Import_OneBadFile_IsReported_AndTheOthersAreStillImported(string problem, string fileName, string reason)
    {
        await AddStoresAsync();
        await _service.ExportToFolderAsync();
        await ReplaceAndSignAsync(Path.Combine(Folder, "de.json"), "\"displayName\": \"Deutschland\"", "\"displayName\": \"Imported\"");
        await BreakUkFileAsync(problem);

        var exception = await Should.ThrowAsync<MerchelloUSyncException>(() => _service.ImportFromFolderAsync());

        var failure = exception.Summary.Files.Single(x => !x.Success);
        failure.FileName.ShouldBe(fileName);
        failure.Error!.ShouldContain(reason);
        exception.Message.ShouldContain(failure.Error!);
        exception.Summary.StoresProcessed.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        (await db.MerchelloStores.SingleAsync(x => x.Id == ReleasedConfigFiles.DeStoreId)).DisplayName.ShouldBe("Imported");
        (await db.MerchelloStores.SingleAsync(x => x.Id == ReleasedConfigFiles.UkStoreId)).DisplayName.ShouldBe("United Kingdom");

        // A report must find the same problem, without changing anything.
        (await Should.ThrowAsync<MerchelloUSyncException>(() => _service.ReportFromFolderAsync()))
            .Summary.Files.Single(x => !x.Success).Error.ShouldBe(failure.Error);
    }

    [Fact]
    public async Task Import_IgnoresConfigFilesOfUSyncItself()
    {
        await AddStoresAsync();
        await _service.ExportToFolderAsync();
        await File.WriteAllTextAsync(Path.Combine(Folder, "usync.config"), "<uSync version=\"17\" />");

        (await _service.ImportFromFolderAsync()).Files.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Import_IntoAnEmptySite_CreatesTheStore()
    {
        CopyReleasedFiles("linux");
        File.Delete(Path.Combine(Folder, "de.json"));
        File.Delete(Path.Combine(Folder, "de.config"));

        (await _service.ImportFromFolderAsync()).StoresProcessed.ShouldBe(1);

        await using var db = _fixture.CreateDbContext();
        var store = await db.MerchelloStores.SingleAsync();
        store.StoreKey.ShouldBe("uk");
        store.DisplayName.ShouldBe("Café & Söhne UK");
    }

    [Fact]
    public async Task ExportAndErrors_HoldNoCredentials()
    {
        await AddStoresAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var store = await db.MerchelloStores.SingleAsync(x => x.Id == ReleasedConfigFiles.UkStoreId);
            store.OrderStatusSigningSecret = "NEVER_EXPORT_SIGNING";
            db.ProviderConfigurations.Add(new PaymentProviderSetting
            {
                Id = Guid.NewGuid(),
                StoreId = store.Id,
                ProviderKey = "stripe",
                DisplayName = "Stripe",
                IsEnabled = true,
                SettingsJson = """{"secretKey":"NEVER_EXPORT_PROVIDER"}"""
            });
            await db.SaveChangesAsync();
        }

        await _service.ExportToFolderAsync();

        foreach (var file in Directory.GetFiles(Folder))
        {
            (await File.ReadAllTextAsync(file)).ShouldNotContain("NEVER_EXPORT");
        }

        // Somebody can put a secret in a file by hand. The message must not repeat what the file says.
        await File.WriteAllTextAsync(UkJson, "{ \"secretKey\": NEVER_EXPORT_TYPED }");
        var exception = await Should.ThrowAsync<MerchelloUSyncException>(() => _service.ImportFromFolderAsync());
        exception.ToString().ShouldNotContain("NEVER_EXPORT");
    }

    private async Task BreakUkFileAsync(string problem)
    {
        switch (problem)
        {
            case "changed":
                await ReplaceAsync(UkJson, "\"displayName\": \"United Kingdom\"", "\"displayName\": \"Changed\"");
                break;
            case "merge conflict":
                await File.WriteAllTextAsync(UkJson, $"<<<<<<< HEAD\n{await File.ReadAllTextAsync(UkJson)}\n=======\n");
                break;
            case "json null":
                await File.WriteAllTextAsync(UkJson, "null");
                break;
            case "no manifest":
                File.Delete(UkManifest);
                break;
            case "no json":
                File.Delete(UkJson);
                break;
            case "no hash":
                ChangeManifest(info => info.Elements().Where(x => x.Name.LocalName.EndsWith("Sha256", StringComparison.Ordinal)).Remove());
                break;
            case "empty hash":
                ChangeManifest(info => info.Element("ContentSha256")!.Value = string.Empty);
                break;
            case "manifest of another store":
                ChangeManifest(info => info.Element("StoreKey")!.Value = "de");
                break;
            case "manifest is not XML":
                await File.WriteAllTextAsync(UkManifest, "<MerchelloStoreConfig>");
                break;
            case "invalid value":
                await ReplaceAndSignAsync(UkJson, "\"taxPercentage\": 20", "\"taxPercentage\": 200");
                break;
            case "unknown store":
                await ReplaceAndSignAsync(UkJson, "\"storeKey\": \"uk\"", "\"storeKey\": \"fr\"");
                ChangeManifest(info => info.Element("StoreKey")!.Value = "fr");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(problem), problem, null);
        }
    }

    private void ChangeManifest(Action<XElement> change)
    {
        var manifest = XDocument.Load(UkManifest);
        change(manifest.Root!.Element("Info")!);
        manifest.Save(UkManifest);
    }

    private string ReadHash(string element) => XDocument.Load(UkManifest).Root!.Element("Info")!.Element(element)!.Value;

    private static async Task ReplaceAsync(string file, string from, string to)
    {
        var text = await File.ReadAllTextAsync(file);
        text.ShouldContain(from);
        await File.WriteAllTextAsync(file, text.Replace(from, to));
    }

    /// <summary>Changes a file and gives it a correct hash, as if another site had exported it.</summary>
    private static async Task ReplaceAndSignAsync(string file, string from, string to)
    {
        await ReplaceAsync(file, from, to);
        var manifestFile = Path.ChangeExtension(file, ".config");
        var manifest = XDocument.Load(manifestFile);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        manifest.Root!.Element("Info")!.Element("ContentSha256")!.Value = ConfigSyncContentHash.Compute(document.RootElement);
        manifest.Save(manifestFile);
    }

    private void CopyReleasedFiles(string exportedOn)
    {
        foreach (var file in Directory.GetFiles(ReleasedConfigFiles.GetFolder(exportedOn)).Where(x => !x.EndsWith("deploy-package.json", StringComparison.Ordinal)))
        {
            File.Copy(file, Path.Combine(Folder, Path.GetFileName(file)));
        }
    }

    private async Task AddStoresAsync()
    {
        await using var db = _fixture.CreateDbContext();
        db.MerchelloStores.AddRange(
            new StoreBuilder().WithId(ReleasedConfigFiles.UkStoreId).WithStoreKey("uk").WithDisplayName("United Kingdom").WithCurrency("GBP").WithDefaultCountry("GB").AsDefault(true).Build(),
            new StoreBuilder().WithId(ReleasedConfigFiles.DeStoreId).WithStoreKey("de").WithDisplayName("Deutschland").WithCurrency("EUR").WithDefaultCountry("DE").AsDefault(false).Build());
        db.TaxGroups.Add(new TaxGroup { Id = Guid.NewGuid(), Name = "Reduced", TaxPercentage = 20m });
        await db.SaveChangesAsync();
    }
}
