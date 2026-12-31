using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Providers;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shared.Providers;

public class ProviderConfigurationChangeTests
{
    private static readonly List<ProviderConfigurationField> Fields =
    [
        new() { Key = "clientId", Label = "Client ID", FieldType = ConfigurationFieldType.Text, IsRequired = true },
        new() { Key = "clientSecret", Label = "Client Secret", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
        new() { Key = "apiUrl", Label = "API URL", FieldType = ConfigurationFieldType.Url }
    ];

    private static readonly Dictionary<string, string> Stored = new()
    {
        ["clientId"] = "id",
        ["clientSecret"] = "secret",
        ["apiUrl"] = "https://api.example.com"
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingSubmitted_KeepsTheStoredSettings(bool isEmptyObject)
    {
        Resolve(isEmptyObject ? [] : null).KeepsStored.ShouldBeTrue();
        Resolve(isEmptyObject ? new() { ["unknown"] = "x" } : null).KeepsStored.ShouldBeTrue();
    }

    [Fact]
    public void BlankAndMaskedSecrets_KeepTheStoredSecret()
    {
        foreach (var unchanged in new[] { "", ProviderSettingsMaskingHelper.SensitiveMask })
        {
            var change = Resolve(new() { ["clientId"] = "new", ["clientSecret"] = unchanged });

            change.Error.ShouldBeNull();
            change.Values["clientId"].ShouldBe("new");
            change.Values["clientSecret"].ShouldBe("secret");
        }
    }

    [Fact]
    public void SecretIsAskedForAgain_WhenTheAddressOrTheModeChanges()
    {
        Resolve(new() { ["clientSecret"] = "", ["apiUrl"] = "https://other.example.com" }).Error.ShouldNotBeNull();
        Resolve(new() { ["clientId"] = "id", ["clientSecret"] = "" }, isTestModeChanged: true).Error.ShouldNotBeNull();
        Resolve(null, isTestModeChanged: true).Error.ShouldNotBeNull();
        Resolve(new() { ["clientId"] = "id", ["clientSecret"] = "new" }, isTestModeChanged: true)
            .Values["clientSecret"].ShouldBe("new");
    }

    [Fact]
    public void UnreadableStoredSecret_MustBeEnteredAgain_ButOtherChangesAreAllowed()
    {
        Resolve(null, isStoredUnreadable: true).KeepsStored.ShouldBeTrue();
        Resolve(new() { ["clientId"] = "id", ["clientSecret"] = "" }, isStoredUnreadable: true).Error.ShouldNotBeNull();
        Resolve(new() { ["clientId"] = "id", ["clientSecret"] = "new" }, isStoredUnreadable: true)
            .Values["clientSecret"].ShouldBe("new");
    }

    [Fact]
    public void StoreWithItsOwnSettings_CannotDropARequiredField()
    {
        var storeContext = new StoreContext();
        var storeId = Guid.NewGuid();
        storeContext.SetStore(storeId, "uk", isDefaultStore: false, isMultiStoreActive: true);

        var change = ProviderConfigurationChange.Resolve(new ProviderConfigurationChangeRequest
        {
            Submitted = new Dictionary<string, string> { ["clientId"] = "", ["clientSecret"] = "" },
            Setting = new PaymentProviderSetting { StoreId = storeId },
            Stored = Stored,
            Fields = Fields,
            StoreContext = storeContext
        });

        change.Error!.ShouldContain("Client ID");
        change.Error!.ShouldNotContain("Client Secret");
    }

    private static ProviderConfigurationChange Resolve(
        Dictionary<string, string>? submitted,
        bool isTestModeChanged = false,
        bool isStoredUnreadable = false) =>
        ProviderConfigurationChange.Resolve(new ProviderConfigurationChangeRequest
        {
            Submitted = submitted,
            Setting = new PaymentProviderSetting(),
            Stored = isStoredUnreadable ? null : Stored,
            Fields = Fields,
            IsTestModeChanged = isTestModeChanged,
            IsStoredUnreadable = isStoredUnreadable
        });
}
