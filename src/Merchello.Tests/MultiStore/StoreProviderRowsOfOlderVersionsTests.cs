using Merchello.Core.Data;
using Merchello.Core.HealthChecks.BuiltIn;
using Merchello.Core.HealthChecks;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Handlers;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Tax.Services;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// What an upgrade does to the store rows that older versions saved. A store that works keeps its result until somebody
/// saves something; only a row that could not work before may change.
/// </summary>
[Collection("Integration Tests")]
public class StoreProviderRowsOfOlderVersionsTests : IClassFixture<ServiceTestFixture>
{
    private const string Global = "global";
    private const string Own = "own";
    private const string Defaults = "defaults";
    private const string Nothing = "nothing";
    private const string Notice = "notice";
    private const string Unreadable = "unreadable";

    private readonly ServiceTestFixture _fixture;

    public StoreProviderRowsOfOlderVersionsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    // Columns: stored settings | needs credentials | global row || before: on, settings in use || after: on, settings in use, message
    // "Before" is the released version: the store row alone decided. A provider that needs credentials cannot work with
    // "nothing" or with a part of them, whatever its switch says.
    [Theory]
    [InlineData("null", true, "on", true, Nothing, true, Global, null)]
    [InlineData("null", true, "off", true, Nothing, false, Global, null)]
    [InlineData("null", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("empty text", true, "on", true, Nothing, true, Global, null)]
    [InlineData("empty text", true, "off", true, Nothing, false, Global, null)]
    [InlineData("empty text", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("{}", true, "on", true, Nothing, true, Global, null)]
    [InlineData("{}", true, "off", true, Nothing, false, Global, null)]
    [InlineData("{}", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("json null", true, "on", true, Nothing, true, Global, null)]
    [InlineData("json null", true, "off", true, Nothing, false, Global, null)]
    [InlineData("json null", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("blank values", true, "on", true, Nothing, true, Global, null)]
    [InlineData("blank values", true, "off", true, Nothing, false, Global, null)]
    [InlineData("blank values", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("masked", true, "on", true, Nothing, true, Global, null)]
    [InlineData("masked", true, "off", true, Nothing, false, Global, null)]
    [InlineData("masked", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("defaults only", true, "on", true, Nothing, true, Global, null)]
    [InlineData("defaults only", true, "off", true, Nothing, false, Global, null)]
    [InlineData("defaults only", true, "absent", true, Nothing, false, Nothing, null)]
    [InlineData("partial", true, "on", true, Own, true, Own, null)]
    [InlineData("partial", true, "off", true, Own, true, Own, null)]
    [InlineData("partial", true, "absent", true, Own, true, Own, null)]
    [InlineData("complete", true, "on", true, Own, true, Own, null)]
    [InlineData("complete", true, "off", true, Own, true, Own, null)]
    [InlineData("complete", true, "absent", true, Own, true, Own, null)]
    [InlineData("broken text", true, "on", true, Nothing, false, Nothing, Unreadable)]
    [InlineData("broken text", true, "off", true, Nothing, false, Nothing, Unreadable)]
    [InlineData("broken text", true, "absent", true, Nothing, false, Nothing, Unreadable)]
    [InlineData("other key", true, "on", false, Nothing, false, Nothing, Unreadable)]
    [InlineData("other key", true, "off", false, Nothing, false, Nothing, Unreadable)]
    [InlineData("other key", true, "absent", false, Nothing, false, Nothing, Unreadable)]
    [InlineData("null", false, "on", true, Defaults, true, Defaults, Notice)]
    [InlineData("null", false, "off", true, Defaults, true, Defaults, Notice)]
    [InlineData("null", false, "absent", true, Defaults, true, Defaults, null)]
    [InlineData("empty text", false, "on", true, Defaults, true, Defaults, Notice)]
    [InlineData("empty text", false, "off", true, Defaults, true, Defaults, Notice)]
    [InlineData("empty text", false, "absent", true, Defaults, true, Defaults, null)]
    [InlineData("{}", false, "on", true, Defaults, true, Defaults, Notice)]
    [InlineData("{}", false, "off", true, Defaults, true, Defaults, Notice)]
    [InlineData("{}", false, "absent", true, Defaults, true, Defaults, null)]
    [InlineData("json null", false, "on", true, Defaults, true, Defaults, Notice)]
    [InlineData("json null", false, "off", true, Defaults, true, Defaults, Notice)]
    [InlineData("json null", false, "absent", true, Defaults, true, Defaults, null)]
    [InlineData("blank values", false, "on", true, Own, true, Own, null)]
    [InlineData("blank values", false, "off", true, Own, true, Own, null)]
    [InlineData("blank values", false, "absent", true, Own, true, Own, null)]
    [InlineData("masked", false, "on", true, Own, true, Own, null)]
    [InlineData("masked", false, "off", true, Own, true, Own, null)]
    [InlineData("masked", false, "absent", true, Own, true, Own, null)]
    [InlineData("defaults only", false, "on", true, Own, true, Own, null)]
    [InlineData("defaults only", false, "off", true, Own, true, Own, null)]
    [InlineData("defaults only", false, "absent", true, Own, true, Own, null)]
    [InlineData("partial", false, "on", true, Own, true, Own, null)]
    [InlineData("partial", false, "off", true, Own, true, Own, null)]
    [InlineData("partial", false, "absent", true, Own, true, Own, null)]
    [InlineData("complete", false, "on", true, Own, true, Own, null)]
    [InlineData("complete", false, "off", true, Own, true, Own, null)]
    [InlineData("complete", false, "absent", true, Own, true, Own, null)]
    [InlineData("broken text", false, "on", true, Defaults, true, Defaults, Unreadable)]
    [InlineData("broken text", false, "off", true, Defaults, true, Defaults, Unreadable)]
    [InlineData("broken text", false, "absent", true, Defaults, true, Defaults, Unreadable)]
    [InlineData("other key", false, "on", false, Nothing, false, Nothing, Unreadable)]
    [InlineData("other key", false, "off", false, Nothing, false, Nothing, Unreadable)]
    [InlineData("other key", false, "absent", false, Nothing, false, Nothing, Unreadable)]
    public async Task OldRow_BeforeAndAfterTheUpgrade(
        string stored,
        bool needsCredentials,
        string global,
        bool wasOn,
        string usedBefore,
        bool isOn,
        string used,
        string? message)
    {
        var storeId = Guid.NewGuid();
        List<ProviderConfigurationField> fields =
        [
            new() { Key = "account", Label = "Account", FieldType = ConfigurationFieldType.Text, IsRequired = needsCredentials },
            new() { Key = "secret", Label = "Secret", FieldType = ConfigurationFieldType.Password, IsRequired = needsCredentials, IsSensitive = true },
            new() { Key = "region", Label = "Region", FieldType = ConfigurationFieldType.Text, DefaultValue = "eu" },
            new() { Key = "taxable", Label = "Taxable", FieldType = ConfigurationFieldType.Checkbox }
        ];
        var text = stored switch
        {
            "null" => null,
            "empty text" => " ",
            "json null" => "null",
            "blank values" => """{"account":"","secret":""}""",
            "masked" => """{"secret":"********"}""",
            "defaults only" => """{"region":"eu","taxable":"false"}""",
            "partial" => """{"account":"UK"}""",
            "complete" => """{"account":"UK","secret":"UK-secret"}""",
            "broken text" => "{broken",
            "other key" => "ENC:lost",
            _ => stored
        };

        foreach (var hasSwitch in new[] { true, false })
        {
            foreach (var isRowEnabled in new[] { true, false })
            {
                var row = CreateRow(storeId, text, isRowEnabled);
                List<PaymentProviderSetting> rows = [row];
                if (global != "absent")
                {
                    rows.Add(CreateRow(null, """{"account":"GLOBAL","secret":"GLOBAL-secret","region":"us"}""", global == "on"));
                }

                var (setting, source) = await ProviderCredentialResolver.ResolveAsync(
                    rows,
                    "example",
                    storeId,
                    _ => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(fields),
                    json => json.StartsWith("ENC:", StringComparison.Ordinal) ? throw new InvalidOperationException("no key") : json,
                    followsGlobalSwitch: hasSwitch,
                    CancellationToken.None,
                    isBuiltIn: true);

                setting.ShouldBe(row);
                var usedNow = setting!.UsesGlobalConfiguration
                    ? source == null ? Nothing : Global
                    : setting.CannotRun || (setting.HasUnreadableConfiguration && !setting.IsEnabled && needsCredentials)
                        ? Nothing
                        : ProviderSettingsMaskingHelper.ParseSettingsAsStrings(source!.SettingsJson).Count > 0 ? Own : Defaults;
                var runs = setting.IsEnabled && !setting.CannotRun;

                // A kind with one active provider ignores the global switch: "off" there means that another one is active.
                var onlyWaitsForTheGlobalRow = needsCredentials && message == null && used is Global or Nothing;
                var isExpectedOn = isOn || (!hasSwitch && onlyWaitsForTheGlobalRow && message == null);
                runs.ShouldBe(isRowEnabled && isExpectedOn, $"switch per provider: {hasSwitch}, row enabled: {isRowEnabled}");
                setting.HasUnreadableConfiguration.ShouldBe(message == Unreadable);
                setting.NeedsSettingsChoice.ShouldBe(message == Notice);
                if (isRowEnabled)
                {
                    usedNow.ShouldBe(used);
                }

                if (setting.UsesGlobalConfiguration || setting.HasUnreadableConfiguration)
                {
                    setting.SettingsJson.ShouldBeNull();
                }

                // The rule behind the table.
                var couldWorkBefore = wasOn && isRowEnabled &&
                    (!needsCredentials || stored == "complete");
                if (couldWorkBefore)
                {
                    runs.ShouldBeTrue("a store that worked keeps the provider");
                    usedNow.ShouldBe(usedBefore, "and keeps its settings");
                }

                if (!isRowEnabled)
                {
                    runs.ShouldBeFalse("a provider that was switched off in the store stays off");
                }
            }
        }

        static PaymentProviderSetting CreateRow(Guid? storeId, string? settingsJson, bool isEnabled) =>
            new() { StoreId = storeId, ProviderKey = "example", SettingsJson = settingsJson, IsEnabled = isEnabled };
    }

    // A field is required unless its provider says otherwise, so a provider of another package can work without a field that
    // it calls required. Nobody can tell from here, so nothing changes and staff are asked.
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"note\":\"\"}")]
    public async Task OldRowOfAnotherPackagesProvider_StaysAsItWas_WithANotice(string? stored)
    {
        foreach (var isSecret in new[] { true, false })
        {
            foreach (var hasSwitch in new[] { true, false })
            {
                foreach (var global in new[] { "on", "off", "absent" })
                {
                    var storeId = Guid.NewGuid();
                    List<ProviderConfigurationField> fields =
                        [new() { Key = "note", Label = "Note", FieldType = ConfigurationFieldType.Text, IsSensitive = isSecret }];
                    var row = new PaymentProviderSetting { StoreId = storeId, ProviderKey = "x", IsEnabled = true, SettingsJson = stored };
                    List<PaymentProviderSetting> rows = [row];
                    if (global != "absent")
                    {
                        rows.Add(new() { ProviderKey = "x", IsEnabled = global == "on", SettingsJson = "{\"note\":\"Pay the head office\"}" });
                    }

                    var (setting, source) = await ProviderCredentialResolver.ResolveAsync(
                        rows, "x", storeId, _ => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(fields), json => json, hasSwitch, CancellationToken.None);

                    var situation = $"secret: {isSecret}, switch per provider: {hasSwitch}, global: {global}";
                    setting!.IsEnabled.ShouldBeTrue(situation);
                    source.ShouldBe(row, situation);
                    setting.UsesGlobalConfiguration.ShouldBeFalse(situation);
                    setting.NeedsSettingsChoice.ShouldBe(global != "absent", situation);
                }
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherPackagesProvider_ShowsTheNoticeEverywhere_UntilStaffChoose(bool isGlobalOn)
    {
        using var package = new OtherPackage(typeof(OtherPackagePaymentProvider));
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Payment, OtherPackagePaymentProvider.Alias);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isEnabled: isGlobalOn);
        await harness.SeedRowAsync(store.Id, values: null);

        using var scope = harness.Enter(store);
        await ShouldAskAsync();

        // Neither the switch nor the name says whose settings the store wants.
        await harness.SwitchAsync(false);
        await harness.SwitchAsync(true);
        (await harness.PutAsync(displayName: "Renamed")).ShouldBeOfType<OkObjectResult>();
        await ShouldAskAsync();

        (await harness.PutAsync(useGlobal: true)).ShouldBeOfType<OkObjectResult>();
        (await harness.GetInstanceValueAsync("note")).ShouldBe("GLOBAL-note");
        (await harness.GetDtoAsync()).GetProperty("NeedsSettingsChoice").GetBoolean().ShouldBeFalse();
        (await ReportedAsync(harness)).ShouldNotContain(i => i.Id == "store-provider-settings-unclear");
        (await WarnedAtStartUpAsync(harness)).ShouldBeEmpty();

        async Task ShouldAskAsync()
        {
            (await harness.IsOnAsync()).ShouldBeTrue("the store offered it before the upgrade");
            (await harness.GetInstanceValueAsync("note")).ShouldBeNull();
            (await harness.GetDtoAsync()).GetProperty("NeedsSettingsChoice").GetBoolean().ShouldBeTrue();
            (await ReportedAsync(harness)).ShouldContain(i => i.Id == "store-provider-settings-unclear" && i.Description!.Contains("(uk)"));
            (await WarnedAtStartUpAsync(harness)).ShouldHaveSingleItem().ShouldContain("(uk)");
        }
    }

    // The released version stored "switched on in this store" as an enabled row without settings.
    [Theory]
    [InlineData(StoreProviderHarness.Payment, "manual")]
    [InlineData(StoreProviderHarness.Payment, "gift-card")]
    [InlineData(StoreProviderHarness.Shipping, "flat-rate")]
    [InlineData(StoreProviderHarness.Fulfilment, "supplier-direct")]
    public async Task ProviderWithoutCredentials_SwitchedOnInAStore_StaysOn_WhateverTheGlobalSwitchSays(string kind, string alias)
    {
        var harness = new StoreProviderHarness(_fixture, kind, alias);
        var store = await harness.CreateStoreAsync("uk");
        (await harness.GetFieldsAsync()).Any(f => f.IsRequired || f.IsSensitive).ShouldBeFalse();
        var globalId = await harness.SeedRowAsync(null, values: null, isEnabled: false);
        await harness.SeedRowAsync(store.Id, values: null);

        using var scope = harness.Enter(store);
        (await harness.IsOnAsync()).ShouldBeTrue("this store offered it before the upgrade, and nobody switched it off");

        await harness.SwitchAsync(false);
        (await harness.IsOnAsync()).ShouldBeFalse();
        await harness.SwitchAsync(true);
        (await harness.IsOnAsync()).ShouldBeTrue();
        await harness.ChangeRowAsync(globalId, r => r.IsEnabled = true);
        (await harness.IsOnAsync()).ShouldBeTrue();
        await harness.ChangeRowAsync(globalId, r => r.IsEnabled = false);
        (await harness.IsOnAsync()).ShouldBeTrue();
    }

    // A row that the software creates for another reason must not switch such a provider on or off.
    [Theory]
    [InlineData(StoreProviderHarness.Payment, "manual", true)]
    [InlineData(StoreProviderHarness.Payment, "manual", false)]
    [InlineData(StoreProviderHarness.Shipping, "flat-rate", true)]
    [InlineData(StoreProviderHarness.Shipping, "flat-rate", false)]
    [InlineData(StoreProviderHarness.Fulfilment, "supplier-direct", true)]
    [InlineData(StoreProviderHarness.Fulfilment, "supplier-direct", false)]
    public async Task ProviderWithoutCredentials_ReorderedOrRenamedInAStore_StaysAsItIs(string kind, string alias, bool isGlobalOn)
    {
        var harness = new StoreProviderHarness(_fixture, kind, alias);
        var reordered = await harness.CreateStoreAsync("uk");
        var renamed = await harness.CreateStoreAsync("fr");
        var globalId = await harness.SeedRowAsync(null, values: null, isEnabled: isGlobalOn);

        using (harness.Enter(reordered))
        {
            await harness.ReorderAsync(globalId);
            (await harness.GetRowAsync())!.StoreId.ShouldBe(reordered.Id);
            (await harness.IsOnAsync()).ShouldBe(isGlobalOn);
        }

        using (harness.Enter(renamed))
        {
            (await harness.PutAsync(displayName: "Renamed")).ShouldBeOfType<OkObjectResult>();
            (await harness.GetRowAsync())!.StoreId.ShouldBe(renamed.Id);
            (await harness.IsOnAsync()).ShouldBe(isGlobalOn);
        }
    }

    // "{}" was also what an older version stored when a form was saved empty.
    [Theory]
    [InlineData(StoreProviderHarness.Payment)]
    [InlineData(StoreProviderHarness.Shipping)]
    [InlineData(StoreProviderHarness.Fulfilment)]
    public async Task EmptyObject_DoesNotStartAProviderThatIsOffGlobally(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind);
        var store = await harness.CreateStoreAsync("uk");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"), isEnabled: false);
        await harness.SeedRowAsync(store.Id, values: []);

        using var scope = harness.Enter(store);
        (await harness.IsOnAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task StoreOnManualTaxWithoutSettings_KeepsItsShippingTax_UntilStaffChoose()
    {
        const string key = "isShippingTaxable";
        var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Tax, "manual");
        var asks = await harness.CreateStoreAsync("uk");
        var keeps = await harness.CreateStoreAsync("fr");
        var switches = await harness.CreateStoreAsync("de");
        await harness.SeedRowAsync(null, new Dictionary<string, string> { [key] = "true" });
        foreach (var store in new[] { asks, keeps, switches })
        {
            await harness.SeedRowAsync(store.Id, values: null);
        }

        using (harness.Enter(asks))
        {
            (await harness.GetInstanceValueAsync(key)).ShouldBeNull();
            (await harness.GetDtoAsync()).GetProperty("NeedsSettingsChoice").GetBoolean().ShouldBeTrue();
            (await ReportedAsync(harness)).ShouldContain(i => i.Id == "store-provider-settings-unclear" && i.Description!.Contains("(uk)"));

            (await harness.PutAsync(useGlobal: true)).ShouldBeOfType<OkObjectResult>();
            (await harness.GetInstanceValueAsync(key)).ShouldBe("true");
            await AssertChosenAsync("global");
        }

        using (harness.Enter(keeps))
        {
            (await harness.PutAsync(new() { [key] = "false" }, useGlobal: false)).ShouldBeOfType<OkObjectResult>();
            (await harness.GetInstanceValueAsync(key)).ShouldBe("false");
            await AssertChosenAsync(key);
        }

        using (harness.Enter(switches))
        {
            await harness.SwitchAsync(true);
            (await harness.GetInstanceValueAsync(key)).ShouldBeNull("activating it again is no choice for the global settings");
            await AssertChosenAsync("own");
        }

        async Task AssertChosenAsync(string stored)
        {
            var row = (await harness.GetRowAsync())!;
            (await harness.GetDtoAsync()).GetProperty("NeedsSettingsChoice").GetBoolean().ShouldBeFalse();
            (await harness.ReadStoredTextAsync(row.StoreId!.Value))!.ShouldContain($"\"{stored}\"");
            (await ReportedAsync(harness)).ShouldNotContain(i => i.Id == "store-provider-settings-unclear");
        }
    }

    // After a new switch or edit, the row says which settings it uses, and later global changes cannot alter its meaning.
    [Theory]
    [InlineData(StoreProviderHarness.Payment)]
    [InlineData(StoreProviderHarness.Shipping)]
    [InlineData(StoreProviderHarness.Fulfilment)]
    [InlineData(StoreProviderHarness.Tax)]
    [InlineData(StoreProviderHarness.AddressLookup)]
    [InlineData(StoreProviderHarness.Review)]
    public async Task SwitchedInAStore_TheRowRecordsThatItUsesTheGlobalSettings(string kind)
    {
        var harness = new StoreProviderHarness(_fixture, kind, protector: CreateProtector());
        var created = await harness.CreateStoreAsync("uk");
        var old = await harness.CreateStoreAsync("fr");
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        await harness.SeedRowAsync(old.Id, values: null);

        foreach (var store in new[] { created, old })
        {
            using var scope = harness.Enter(store);
            await harness.SwitchAsync(false);
            await harness.SwitchAsync(true);
            (await harness.ReadStoredTextAsync(store.Id)).ShouldBe("""{"$use":"global"}""");
            (await harness.GetRowAsync())!.SettingsJson.ShouldBeNull("only the resolver sees the marker");
            (await harness.GetDtoAsync()).ToString().ShouldNotContain("$use");
        }
    }

    [Theory]
    [InlineData(StoreProviderHarness.Payment, "{broken")]
    [InlineData(StoreProviderHarness.Shipping, "{broken")]
    [InlineData(StoreProviderHarness.Fulfilment, "{broken")]
    [InlineData(StoreProviderHarness.Tax, "{broken")]
    [InlineData(StoreProviderHarness.AddressLookup, "{broken")]
    [InlineData(StoreProviderHarness.Review, "{broken")]
    [InlineData(StoreProviderHarness.Payment, null)]
    [InlineData(StoreProviderHarness.Shipping, null)]
    [InlineData(StoreProviderHarness.Fulfilment, null)]
    [InlineData(StoreProviderHarness.Tax, null)]
    [InlineData(StoreProviderHarness.AddressLookup, null)]
    [InlineData(StoreProviderHarness.Review, null)]
    public async Task StoreSettingsThatCannotBeRead_StayTheStoresOwn_AndTheProviderDoesNotRun(string kind, string? text)
    {
        var harness = new StoreProviderHarness(_fixture, kind, protector: CreateProtector());
        var store = await harness.CreateStoreAsync("uk");
        var secret = await harness.GetSecretKeyAsync();
        await harness.SeedRowAsync(null, await harness.CreateValuesAsync("GLOBAL"));
        var rowId = await harness.SeedRowAsync(store.Id, values: null);
        // Null: encrypted with a key that is gone.
        var stored = text ?? CreateProtector().Protect("""{"secret":"UK"}""");
        await harness.ChangeRowAsync(rowId, r => r.SettingsJson = stored);

        using var scope = harness.Enter(store);
        (await harness.IsOnAsync()).ShouldBeFalse();
        (await harness.GetInstanceValueAsync(secret)).ShouldBeNull("the global account must not take over");
        var dto = await harness.GetDtoAsync();
        dto.GetProperty("HasUnreadableConfiguration").GetBoolean().ShouldBeTrue();
        dto.GetProperty("UsesGlobalConfiguration").GetBoolean().ShouldBeFalse();
        (await ReportedAsync(harness)).ShouldContain(i => i.Id == "store-provider-settings-unreadable" && i.Description!.Contains("(uk)"));

        // A change of the name keeps the unreadable text: a restored key brings the credentials back.
        if (harness.HasSwitchPerProvider)
        {
            (await harness.PutAsync(displayName: "Renamed")).ShouldBeOfType<OkObjectResult>();
        }

        await using (var db = _fixture.CreateDbContext())
        {
            db.ProviderConfigurations.Single(c => c.Id == rowId).SettingsJson.ShouldBe(stored);
        }

        (await harness.PutAsync(await harness.CreateValuesAsync("UK"), useGlobal: false)).ShouldBeOfType<OkObjectResult>();
        await harness.SwitchAsync(true);
        (await harness.IsOnAsync()).ShouldBeTrue();
        (await harness.GetInstanceValueAsync(secret)).ShouldBe($"UK-{secret}");
        (await ReportedAsync(harness)).ShouldNotContain(i => i.Id == "store-provider-settings-unreadable");
    }

    private static IProviderSettingsProtector CreateProtector() =>
        new DataProtectionProviderSettingsProtector(new EphemeralDataProtectionProvider());

    /// <summary>What a site logs when it starts. Umbraco can announce the start more than once.</summary>
    private Task<List<string>> WarnedAtStartUpAsync(StoreProviderHarness harness) => harness.UseServicesAsync(
        async services =>
        {
            List<string> warnings = [];
            var logger = new Mock<ILogger<LogStoreConfigurationDiagnosticsHandler>>();
            logger
                .Setup(l => l.Log(It.Is<LogLevel>(level => level >= LogLevel.Warning), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
                .Callback(new InvocationAction(call => warnings.Add(call.Arguments[2]!.ToString()!)));
            var handler = new LogStoreConfigurationDiagnosticsHandler(
                Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run),
                services.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                services.GetRequiredService<IOptions<MerchelloSettings>>(),
                new ConfigurationBuilder().Build(),
                Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development),
                logger.Object,
                new MerchelloStartupState(),
                services.GetRequiredService<IServiceScopeFactory>());
            await handler.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);
            await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
            await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
            return warnings;
        },
        services => services
            .AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>())
            .AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>())
            .AddSingleton(Options.Create(new MerchelloSettings())));

    private Task<List<HealthCheckDetailItem>> ReportedAsync(StoreProviderHarness harness) => harness.UseServicesAsync(async services =>
    {
        var check = ActivatorUtilities.CreateInstance<StoreConfigurationHealthCheck>(
            services,
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Merchello.Core.Data.MerchelloDbContext>>(),
            Options.Create(new MerchelloSettings()),
            _fixture.GetService<IMerchelloMultiStoreService>());
        return (await check.GetDetailPageAsync(1, 50)).Items.ToList();
    });
}
