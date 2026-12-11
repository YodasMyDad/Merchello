using Merchello.Controllers;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Dtos;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax.Providers;

public class TaxProvidersApiControllerSecurityTests
{
    [Fact]
    public async Task GetProviders_MasksSensitiveConfigurationValues()
    {
        var providerMock = CreateProviderMock();
        var existingConfig = new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["licenseKey"] = "super-secret",
            ["accountId"] = "acct-123"
        });

        var managerMock = new Mock<ITaxProviderManager>();
        managerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(
                    providerMock.Object,
                    new TaxProviderSetting { ProviderKey = "avalara", IsEnabled = true },
                    existingConfig)
            ]);

        var controller = new TaxProvidersApiController(managerMock.Object);

        var providers = await controller.GetProviders();

        providers.Count.ShouldBe(1);
        providers[0].Configuration.ShouldNotBeNull();
        providers[0].Configuration!["licenseKey"].ShouldBe("********");
        providers[0].Configuration!["accountId"].ShouldBe("acct-123");
    }

    [Fact]
    public async Task SaveProviderSettings_MaskedSensitiveValue_PreservesExistingSecret()
    {
        var providerMock = CreateProviderMock();
        var existingConfig = new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["licenseKey"] = "existing-secret",
            ["accountId"] = "123456"
        });

        Dictionary<string, string>? capturedSettings = null;
        var managerMock = new Mock<ITaxProviderManager>();
        managerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(
                    providerMock.Object,
                    new TaxProviderSetting { ProviderKey = "avalara", IsEnabled = true },
                    existingConfig)
            ]);
        managerMock
            .Setup(x => x.SaveProviderSettingsAsync("avalara", It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Dictionary<string, string>, CancellationToken>((_, settings, _) =>
            {
                capturedSettings = settings;
            })
            .ReturnsAsync(true);

        var controller = new TaxProvidersApiController(managerMock.Object);

        var result = await controller.SaveProviderSettings(
            "avalara",
            new SaveTaxProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["licenseKey"] = "********",
                    ["accountId"] = "654321"
                }
            });

        result.ShouldBeOfType<OkObjectResult>();
        capturedSettings.ShouldNotBeNull();
        capturedSettings!["licenseKey"].ShouldBe("existing-secret");
        capturedSettings!["accountId"].ShouldBe("654321");
    }

    [Fact]
    public async Task SaveProviderSettings_AvalaraNonNumericAccountId_ReturnsBadRequest()
    {
        var providerMock = CreateProviderMock();
        var managerMock = new Mock<ITaxProviderManager>();
        managerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(
                    providerMock.Object,
                    new TaxProviderSetting { ProviderKey = "avalara", IsEnabled = true },
                    null)
            ]);

        var controller = new TaxProvidersApiController(managerMock.Object);

        var result = await controller.SaveProviderSettings(
            "avalara",
            new SaveTaxProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["licenseKey"] = "secret",
                    ["accountId"] = "acct-not-numeric"
                }
            });

        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task SaveProviderSettings_StripePublishableKey_ReturnsBadRequest()
    {
        var providerMock = CreateProviderMock("stripe-tax", "apiKey");
        var managerMock = new Mock<ITaxProviderManager>();
        managerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(
                    providerMock.Object,
                    new TaxProviderSetting { ProviderKey = "stripe-tax", IsEnabled = true },
                    null)
            ]);

        var controller = new TaxProvidersApiController(managerMock.Object);

        var result = await controller.SaveProviderSettings(
            "stripe-tax",
            new SaveTaxProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiKey"] = "pk_test_wrong_key"
                }
            });

        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task SaveProviderSettings_TaxJarInvalidFromCountry_ReturnsBadRequest()
    {
        var providerMock = CreateProviderMock("taxjar", "apiToken");
        var managerMock = new Mock<ITaxProviderManager>();
        managerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredTaxProvider(
                    providerMock.Object,
                    new TaxProviderSetting { ProviderKey = "taxjar", IsEnabled = true },
                    null)
            ]);

        var controller = new TaxProvidersApiController(managerMock.Object);

        var result = await controller.SaveProviderSettings(
            "taxjar",
            new SaveTaxProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiToken"] = "tj_token",
                    ["fromCountry"] = "USA"
                }
            });

        result.ShouldBeOfType<BadRequestObjectResult>();
    }

    private static Mock<ITaxProvider> CreateProviderMock(string alias = "avalara", string secretKey = "licenseKey")
    {
        var providerMock = new Mock<ITaxProvider>();
        providerMock
            .SetupGet(x => x.Metadata)
            .Returns(new TaxProviderMetadata(
                Alias: alias,
                DisplayName: alias,
                Icon: "icon-cloud",
                Description: "Tax provider",
                SupportsRealTimeCalculation: true,
                RequiresApiCredentials: true));
        providerMock
            .Setup(x => x.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
            [
                new ProviderConfigurationField
                {
                    Key = secretKey,
                    Label = "Secret",
                    FieldType = ConfigurationFieldType.Password,
                    IsSensitive = true
                },
                new ProviderConfigurationField
                {
                    Key = "accountId",
                    Label = "Account ID",
                    FieldType = ConfigurationFieldType.Text,
                    IsSensitive = false
                }
            ]));

        return providerMock;
    }
}
