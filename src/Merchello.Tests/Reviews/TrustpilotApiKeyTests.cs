using Merchello.Core;
using Merchello.Core.Shared.Providers;
using Merchello.Tax.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Reviews;

/// <summary>The Trustpilot API key is a secret, also when an older version saved it as plain text.</summary>
[Collection("Integration Tests")]
public class TrustpilotApiKeyTests : IClassFixture<ServiceTestFixture>
{
    private const string PlainKey = "made-up-trustpilot-key";
    private readonly ServiceTestFixture _fixture;
    private readonly StoreProviderHarness _harness;

    public TrustpilotApiKeyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _harness = new StoreProviderHarness(
            _fixture,
            StoreProviderHarness.Review,
            Constants.ReviewProviders.Aliases.Trustpilot,
            new DataProtectionProviderSettingsProtector(new EphemeralDataProtectionProvider()));
    }

    [Fact]
    public async Task KeySavedAsPlainText_StillWorks_IsMasked_AndIsEncryptedAtTheNextSave()
    {
        var store = await _harness.CreateStoreAsync("uk");
        var id = await _harness.SeedRowAsync(store.Id, values: null);
        await _harness.ChangeRowAsync(id, r => r.SettingsJson = $$"""{"businessUnitId":"unit-1","apiKey":"{{PlainKey}}"}""");

        using var scope = _harness.Enter(store);
        (await _harness.GetInstanceValueAsync("apiKey")).ShouldBe(PlainKey);
        var shown = await _harness.GetDtoAsync();
        shown.GetRawText().ShouldNotContain(PlainKey);
        shown.GetProperty("Configuration").GetProperty("apiKey").GetString().ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);
        shown.GetProperty("Configuration").GetProperty("businessUnitId").GetString().ShouldBe("unit-1");

        // The page sends the masked key back when only another field changed.
        (await _harness.PutAsync(new Dictionary<string, string>
        {
            ["businessUnitId"] = "unit-2",
            ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask
        })).ShouldBeOfType<OkObjectResult>();

        (await _harness.GetInstanceValueAsync("apiKey")).ShouldBe(PlainKey);
        (await _harness.GetInstanceValueAsync("businessUnitId")).ShouldBe("unit-2");
        await using var db = _fixture.CreateDbContext();
        var stored = (await db.ProviderConfigurations.AsNoTracking().SingleAsync(c => c.Id == id)).SettingsJson!;
        stored.ShouldNotContain(PlainKey);
        _harness.Protector.IsProtected(stored).ShouldBeTrue();
    }
}
