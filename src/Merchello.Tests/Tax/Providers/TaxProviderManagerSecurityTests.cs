using System.Text;
using Merchello.Core.Tax.Providers.Interfaces;
using Moq;
using Shouldly;
using Merchello.Tests.TestInfrastructure;
using Xunit;

namespace Merchello.Tests.Tax.Providers;

[Collection("Integration Tests")]
public class TaxProviderManagerSecurityTests : IClassFixture<RealTaxProviderManagerFixture>
{
    private readonly RealTaxProviderManagerFixture _fixture;

    public TaxProviderManagerSecurityTests(RealTaxProviderManagerFixture fixture)
    {
        _fixture = fixture;
        _fixture.Services.ResetDatabase();
        _fixture.Services.ResetMocks();
    }

    [Fact]
    public async Task SaveProviderSettingsAsync_EncryptsAtRest_AndDecryptsOnRead()
    {
        var protectorMock = new Mock<IProviderSettingsProtector>();
        protectorMock
            .Setup(x => x.Protect(It.IsAny<string>()))
            .Returns((string plaintext) => "enc::" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext)));
        protectorMock
            .Setup(x => x.IsProtected(It.IsAny<string>()))
            .Returns((string payload) => payload.StartsWith("enc::", StringComparison.Ordinal));
        protectorMock
            .Setup(x => x.Unprotect(It.IsAny<string>()))
            .Returns((string payload) =>
            {
                var encoded = payload["enc::".Length..];
                return Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            });

        using var manager = _fixture.CreateTaxProviderManager(protectorMock.Object);

        var secret = "secret-license-key-123";
        var saveResult = await manager.SaveProviderSettingsAsync(
            "deterministic-external",
            new Dictionary<string, string>
            {
                ["licenseKey"] = secret,
                ["accountId"] = "acct-1"
            });
        saveResult.ShouldBeTrue();

        await using var db = _fixture.Services.CreateDbContext();
        var persisted = db.ProviderConfigurations
            .OfType<Merchello.Core.Tax.Models.TaxProviderSetting>()
            .FirstOrDefault(x => x.ProviderKey == "deterministic-external");
        persisted.ShouldNotBeNull();
        persisted.SettingsJson.ShouldStartWith("enc::");
        persisted.SettingsJson.ShouldNotContain(secret);

        var providers = await manager.GetProvidersAsync();
        var deterministic = providers.FirstOrDefault(x =>
            string.Equals(x.Metadata.Alias, "deterministic-external", StringComparison.OrdinalIgnoreCase));
        deterministic.ShouldNotBeNull();
        deterministic.Configuration.ShouldNotBeNull();
        deterministic.Configuration!.GetValue("licenseKey").ShouldBe(secret);
    }

    [Fact]
    public async Task GetActiveProviderAsync_WhenActiveManualProviderFailsDecryption_DoesNotAutoActivateThirdPartyProvider()
    {
        // Seed an enabled 'manual' tax provider row with an encrypted payload whose DataProtection key is unavailable.
        await using (var setupDb = _fixture.Services.CreateDbContext())
        {
            setupDb.ProviderConfigurations.Add(new Merchello.Core.Tax.Models.TaxProviderSetting
            {
                Id = Guid.NewGuid(),
                ProviderKey = "manual",
                DisplayName = "Manual Tax",
                IsEnabled = true,
                SettingsJson = "enc::stale-unreadable-key-payload",
                CreateDate = DateTime.UtcNow,
                UpdateDate = DateTime.UtcNow
            });
            await setupDb.SaveChangesAsync();
        }

        var failingProtector = new Mock<IProviderSettingsProtector>();
        failingProtector
            .Setup(x => x.IsProtected(It.IsAny<string>()))
            .Returns((string payload) => payload.StartsWith("enc::", StringComparison.Ordinal));
        failingProtector
            .Setup(x => x.Unprotect(It.IsAny<string>()))
            .Throws(new System.Security.Cryptography.CryptographicException("The key was not found in the key ring."));

        using var manager = _fixture.CreateTaxProviderManager(failingProtector.Object);

        var active = await manager.GetActiveProviderAsync();

        active.ShouldBeNull();

        await using var verifyDb = _fixture.Services.CreateDbContext();
        var persisted = verifyDb.ProviderConfigurations
            .OfType<Merchello.Core.Tax.Models.TaxProviderSetting>()
            .ToList();

        var manualSetting = persisted.FirstOrDefault(s => s.ProviderKey == "manual");
        manualSetting.ShouldNotBeNull();
        manualSetting.IsEnabled.ShouldBeTrue();

        persisted.Any(s => !string.Equals(s.ProviderKey, "manual", StringComparison.OrdinalIgnoreCase) && s.IsEnabled)
            .ShouldBeFalse();
    }

    [Fact]
    public async Task S03_02_WhenActiveExternalProviderFailsDecryption_TaxOrchestrationFailsClosedAndEstimatesForBasket()
    {
        await using (var setupDb = _fixture.Services.CreateDbContext())
        {
            setupDb.ProviderConfigurations.Add(new Merchello.Core.Tax.Models.TaxProviderSetting
            {
                Id = Guid.NewGuid(),
                ProviderKey = "deterministic-external",
                DisplayName = "Deterministic External",
                IsEnabled = true,
                SettingsJson = "enc::unreadable-key-ring-payload",
                CreateDate = DateTime.UtcNow,
                UpdateDate = DateTime.UtcNow
            });
            await setupDb.SaveChangesAsync();
        }

        var failingProtector = new Mock<IProviderSettingsProtector>();
        failingProtector
            .Setup(x => x.IsProtected(It.IsAny<string>()))
            .Returns((string payload) => payload.StartsWith("enc::", StringComparison.Ordinal));
        failingProtector
            .Setup(x => x.Unprotect(It.IsAny<string>()))
            .Throws(new System.Security.Cryptography.CryptographicException("The key was not found in the key ring."));

        using var manager = _fixture.CreateTaxProviderManager(failingProtector.Object);

        (await manager.GetActiveProviderAsync()).ShouldBeNull();
        (await manager.HasFailedActiveProviderAsync()).ShouldBeTrue();

        var orchestration = new Merchello.Core.Tax.Services.TaxOrchestrationService(
            manager,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Merchello.Core.Tax.Services.TaxOrchestrationService>.Instance);

        var authoritative = await orchestration.CalculateAsync(new Merchello.Core.Tax.Services.Models.TaxOrchestrationRequest
        {
            ShippingAddress = new Merchello.Core.Locality.Models.Address { CountryCode = "US" },
            CurrencyCode = "USD",
            LineItems = [],
            ShippingAmount = 10m,
            AllowEstimate = false
        });

        authoritative.Success.ShouldBeFalse();
        authoritative.UseCentralizedCalculation.ShouldBeFalse();
        authoritative.ErrorMessage.ShouldNotBeNullOrWhiteSpace();

        var estimate = await orchestration.CalculateAsync(new Merchello.Core.Tax.Services.Models.TaxOrchestrationRequest
        {
            ShippingAddress = new Merchello.Core.Locality.Models.Address { CountryCode = "US" },
            CurrencyCode = "USD",
            LineItems = [],
            ShippingAmount = 10m,
            AllowEstimate = true
        });

        estimate.Success.ShouldBeTrue();
        estimate.UseCentralizedCalculation.ShouldBeTrue();
        estimate.IsEstimated.ShouldBeTrue();
        estimate.EstimationReason.ShouldBe("ProviderUnavailable");
    }
}
