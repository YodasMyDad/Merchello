using System.Text.Json;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// People who save settings at the same time keep their work, or are told that somebody else changed the same setting.
/// </summary>
[Collection("Integration Tests")]
public class StoreSettingsConcurrentSaveTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly string _storeKey = $"store-{Guid.NewGuid():N}";
    private readonly StoreSettingsTestServer _server;

    public StoreSettingsConcurrentSaveTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _server = new StoreSettingsTestServer(fixture, _storeKey);
        _fixture.DbContext.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = _storeKey,
            DisplayName = "UK",
            StoreName = "UK",
            StoreCurrencyCode = "GBP",
            SetupCompleted = true,
            Checkout = new MerchelloStoreCheckoutSettings { PrimaryColor = "#111111" }
        });
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task DifferentSettings_BothStay()
    {
        await ShouldSaveAsync(Change("store.pricesIncludeTax", true, false));
        await ShouldSaveAsync(Change("email.defaultFromName", "Shop", null), Change("checkout.accentColor", "#222222", "#0066FF"));

        var saved = await LoadAsync();
        saved.Store.PricesIncludeTax.ShouldBeTrue();
        saved.Email.DefaultFromName.ShouldBe("Shop");
        saved.Checkout.AccentColor.ShouldBe("#222222");
        saved.Checkout.PrimaryColor.ShouldBe("#111111");
        saved.Store.Name.ShouldBe("UK");
    }

    [Fact]
    public async Task DifferentSettingsSavedAtTheSameTime_AllStay()
    {
        StoreSettingChangeDto[] changes =
        [
            Change("store.pricesIncludeTax", true, false),
            Change("store.lowStockThreshold", 9, 5),
            Change("store.phone", "123", null),
            Change("checkout.showOrderNotes", true, false),
            Change("checkout.orderTerms.showCheckbox", true, false),
            Change("email.theme.primaryColor", "#333333", "#007bff"),
            Change("reviews.maxPhotosPerReview", 2, (await LoadAsync()).Reviews.MaxPhotosPerReview),
            Change("returns.returnWindowDays", 77, (await LoadAsync()).Returns.ReturnWindowDays)
        ];

        // A busy page may be told to try again, as a person would
        await Task.WhenAll(changes.Select(change => Task.Run(async () =>
        {
            CrudResult<StoreConfigurationChangeResult> result;
            var tries = 0;
            do
            {
                result = await SaveAsync(change);
                result.Messages.OfType<StoreSettingConflictMessage>().ShouldBeEmpty();
            }
            while (!result.Success && ++tries < 5);

            result.Success.ShouldBeTrue(Errors(result));
        })));

        var saved = await LoadAsync();
        saved.Store.PricesIncludeTax.ShouldBeTrue();
        saved.Store.LowStockThreshold.ShouldBe(9);
        saved.Store.Phone.ShouldBe("123");
        saved.Checkout.ShowOrderNotes.ShouldBeTrue();
        saved.Checkout.OrderTerms.ShowCheckbox.ShouldBeTrue();
        saved.Email.Theme.PrimaryColor.ShouldBe("#333333");
        saved.Reviews.MaxPhotosPerReview.ShouldBe(2);
        saved.Returns.ReturnWindowDays.ShouldBe(77);
    }

    [Fact]
    public async Task SameSetting_SecondSaveIsRefusedWithTheCurrentValueAndSavesNothing()
    {
        await ShouldSaveAsync(Change("store.name", "Anna's name", "UK"));

        var result = await SaveAsync(Change("store.name", "Ben's name", "UK"), Change("store.phone", "123", null));

        result.Success.ShouldBeFalse();
        var conflict = result.Messages.OfType<StoreSettingConflictMessage>().Single().Conflict;
        conflict.Field.ShouldBe("store.name");
        conflict.CurrentValue.GetString().ShouldBe("Anna's name");
        var saved = await LoadAsync();
        saved.Store.Name.ShouldBe("Anna's name");
        saved.Store.Phone.ShouldBeNull();

        await ShouldSaveAsync(new StoreSettingChangeDto
        {
            Field = conflict.Field,
            Value = JsonSerializer.SerializeToElement("Ben's name"),
            ExpectedValue = conflict.CurrentValue
        });
        (await LoadAsync()).Store.Name.ShouldBe("Ben's name");
    }

    [Fact]
    public async Task SameSettingSavedAtTheSameTime_OneIsRefused()
    {
        var results = await Task.WhenAll(new[] { "A", "B" }.Select(name =>
            Task.Run(() => SaveAsync(Change("store.name", name, "UK")))));

        var winner = results.Single(x => x.Success).ResultObject!.Current.Store.Name;
        results.Single(x => !x.Success).Messages.OfType<StoreSettingConflictMessage>().Single()
            .Conflict.CurrentValue.GetString().ShouldBe(winner);
        (await LoadAsync()).Store.Name.ShouldBe(winner);
    }

    [Fact]
    public async Task SameSettingToTheSameValue_IsNoConflict()
    {
        await ShouldSaveAsync(Change("store.name", "New", "UK"));
        await ShouldSaveAsync(Change("store.name", "New", "UK"));
    }

    [Fact]
    public async Task ListChangedBySomebodyElse_IsRefused()
    {
        var link = new { platform = "x", label = (string?)null, url = "https://x.example" };
        await ShouldSaveAsync(Change("email.socialLinks", new[] { link }, Array.Empty<object>()));

        var result = await SaveAsync(Change("email.socialLinks", new[] { link with { platform = "facebook" } }, Array.Empty<object>()));

        result.Messages.OfType<StoreSettingConflictMessage>().Count().ShouldBe(1);
        (await LoadAsync()).Email.SocialLinks.Single().Platform.ShouldBe("x");
    }

    [Theory]
    [InlineData("store.isCurrencyLocked", "true")]
    [InlineData("store.storeMode", "\"advanced\"")]
    [InlineData("store", "{}")]
    [InlineData("store.unknown", "1")]
    [InlineData("version", "\"1\"")]
    [InlineData("store.lowStockThreshold", "\"many\"")]
    [InlineData("", "1")]
    public async Task SettingThatCannotBeChanged_IsRefused(string field, string value)
    {
        var result = await SaveAsync(new StoreSettingChangeDto { Field = field, Value = JsonDocument.Parse(value).RootElement });

        result.Success.ShouldBeFalse();
        result.Messages.OfType<StoreSettingConflictMessage>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("checkout.customScriptUrl", "\"/script.js\"")]
    [InlineData("mcp.enabled", "true")]
    public async Task AdministratorSettings_NeedAnAdministrator(string field, string value)
    {
        var change = new StoreSettingChangeDto { Field = field, Value = JsonDocument.Parse(value).RootElement };

        var refused = await SaveAsync(false, change);
        refused.Messages.OfType<AdministratorRequiredMessage>().Count().ShouldBe(1);
        (await LoadAsync()).Mcp.Enabled.ShouldBeFalse();
        (await SaveAsync(true, change)).Success.ShouldBeTrue();
        (await SaveAsync(false, Change("store.phone", "1", null))).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task AllSettingsFromAnOldPage_AreRefusedAndUndoNothing()
    {
        var oldPage = await LoadAsync();
        await ShouldSaveAsync(Change("store.pricesIncludeTax", true, false));

        oldPage.Email.DefaultFromName = "Shop";
        var result = await _server.Service.SaveStoreConfigurationAsync(oldPage);

        result.Success.ShouldBeFalse();
        result.Messages.Single().Message!.ShouldContain("Store configuration conflict");
        var saved = await LoadAsync();
        saved.Store.PricesIncludeTax.ShouldBeTrue();
        saved.Email.DefaultFromName.ShouldBeNull();
    }

    [Fact]
    public async Task AllSettingsWithoutAVersion_ReplaceEverything()
    {
        var full = await LoadAsync();
        await ShouldSaveAsync(Change("store.pricesIncludeTax", true, false));

        full.Version = null;
        full.Email.DefaultFromName = "Shop";
        (await _server.Service.SaveStoreConfigurationAsync(full)).Success.ShouldBeTrue();

        var saved = await LoadAsync();
        saved.Store.PricesIncludeTax.ShouldBeFalse();
        saved.Email.DefaultFromName.ShouldBe("Shop");
    }

    [Fact]
    public async Task SameObjectSavedTwiceInCode_IsNotRefused()
    {
        var full = await LoadAsync();
        full.Store.Phone = "1";
        (await _server.Service.SaveStoreConfigurationAsync(full)).Success.ShouldBeTrue();
        full.Store.Phone = "2";
        (await _server.Service.SaveStoreConfigurationAsync(full)).Success.ShouldBeTrue();

        (await LoadAsync()).Store.Phone.ShouldBe("2");
    }

    [Fact]
    public async Task SettingsOfOtherStoreInTheRequest_AreRefused()
    {
        var result = await _server.Service.ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            StoreKey = "another-store",
            Changes = [Change("store.name", "X", null)]
        });

        result.Success.ShouldBeFalse();
        (await LoadAsync()).Store.Name.ShouldBe("UK");
    }

    [Fact]
    public async Task NewSite_FirstSaveKeepsTheDefaultsFromAppSettings()
    {
        var server = new StoreSettingsTestServer(_fixture, $"new-{Guid.NewGuid():N}");

        var result = await server.Service.ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            Changes = [Change("store.name", "First", "")]
        });

        result.Success.ShouldBeTrue(Errors(result));
        var saved = await server.Service.GetStoreConfigurationAsync();
        saved.Store.Name.ShouldBe("First");
        saved.Store.StoreCurrencyCode.ShouldBe("USD");
    }

    private Task<StoreConfigurationDto> LoadAsync() => _server.Service.GetStoreConfigurationAsync();

    private Task<CrudResult<StoreConfigurationChangeResult>> SaveAsync(params StoreSettingChangeDto[] changes) =>
        SaveAsync(true, changes);

    private Task<CrudResult<StoreConfigurationChangeResult>> SaveAsync(bool isAdministrator, params StoreSettingChangeDto[] changes) =>
        _server.Service.ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            StoreKey = _storeKey,
            Changes = changes,
            CanChangeAdministratorSettings = isAdministrator
        });

    private async Task ShouldSaveAsync(params StoreSettingChangeDto[] changes)
    {
        var result = await SaveAsync(changes);
        result.Success.ShouldBeTrue(Errors(result));
    }

    private static StoreSettingChangeDto Change(string field, object? value, object? expected) => new()
    {
        Field = field,
        Value = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web),
        ExpectedValue = JsonSerializer.SerializeToElement(expected, JsonSerializerOptions.Web)
    };

    private static string Errors<T>(CrudResult<T> result) => string.Join("; ", result.Messages.Select(x => x.Message));
}
