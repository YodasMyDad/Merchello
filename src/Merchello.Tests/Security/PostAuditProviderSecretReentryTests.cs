using Merchello.Controllers;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Providers;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// The backoffice submits unchanged secrets as blank (not masked). When the connection target changes, stored
/// credentials may not follow the configuration, so a blank secret must be rejected with "re-enter credentials"
/// rather than silently dropping the stored credential and saving a provider that can no longer authenticate.
/// </summary>
public class PostAuditProviderSecretReentryTests
{
    private const string StoredSecret = "stored-credential-S";

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData(null, true)]
    [InlineData(ProviderSettingsMaskingHelper.SensitiveMask, true)]
    [InlineData("new-credential", false)]
    public void HasStoredSensitiveValuesNotReentered_DetectsBlankMaskedOrAbsentStoredSecrets(string? submittedSecret, bool expected)
    {
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["apiKey"] = StoredSecret,
            ["apiBaseUrl"] = "https://api.vendor.example"
        };
        var submitted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["apiBaseUrl"] = "https://eu.api.vendor.example" };
        if (submittedSecret != null)
        {
            submitted["apiKey"] = submittedSecret;
        }

        ProviderSettingsMaskingHelper
            .HasStoredSensitiveValuesNotReentered(submitted, existing, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "apiKey" })
            .ShouldBe(expected);
    }

    [Fact]
    public void HasStoredSensitiveValuesNotReentered_IgnoresSecretsThatWereNeverStored()
    {
        var existing = new Dictionary<string, string> { ["apiKey"] = "" };
        var submitted = new Dictionary<string, string> { ["apiKey"] = "" };

        ProviderSettingsMaskingHelper
            .HasStoredSensitiveValuesNotReentered(submitted, existing, new HashSet<string> { "apiKey" })
            .ShouldBeFalse();
    }

    [Fact]
    public async Task FulfilmentController_TargetChangedWithBlankSecret_IsRejected_AndStoredCredentialIsKept()
    {
        var (controller, configuration, saved) = CreateFulfilmentController();

        var result = await controller.UpdateProviderConfiguration(
            configuration.Id,
            new UpdateFulfilmentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiBaseUrl"] = "https://eu.api.vendor.example",
                    ["apiKey"] = "",
                    ["channelId"] = "1"
                }
            });

        result.ShouldBeOfType<BadRequestObjectResult>();
        saved.ShouldBeEmpty();
        configuration.SettingsJson!.ShouldContain(StoredSecret);
    }

    [Fact]
    public async Task FulfilmentController_TargetChangedWithReenteredSecret_IsSaved()
    {
        var (controller, configuration, saved) = CreateFulfilmentController();

        var result = await controller.UpdateProviderConfiguration(
            configuration.Id,
            new UpdateFulfilmentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiBaseUrl"] = "https://eu.api.vendor.example",
                    ["apiKey"] = "eu-credential",
                    ["channelId"] = "1"
                }
            });

        result.ShouldNotBeOfType<BadRequestObjectResult>();
        saved.Count.ShouldBe(1);
        saved[0].SettingsJson.ShouldNotBeNull();
        saved[0].SettingsJson!.ShouldContain("eu-credential");
        saved[0].SettingsJson!.ShouldNotContain(StoredSecret);
    }

    [Fact]
    public async Task FulfilmentController_UnchangedTargetWithBlankSecret_KeepsStoredCredential()
    {
        var (controller, configuration, saved) = CreateFulfilmentController();

        var result = await controller.UpdateProviderConfiguration(
            configuration.Id,
            new UpdateFulfilmentProviderDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiBaseUrl"] = "https://api.vendor.example",
                    ["apiKey"] = "",
                    ["channelId"] = "2"
                }
            });

        result.ShouldNotBeOfType<BadRequestObjectResult>();
        saved.Count.ShouldBe(1);
        saved[0].SettingsJson!.ShouldContain(StoredSecret);
    }

    private static (FulfilmentProvidersApiController Controller, FulfilmentProviderConfiguration Configuration, List<FulfilmentProviderConfiguration> Saved)
        CreateFulfilmentController()
    {
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "acme-3pl", DisplayName = "Acme 3PL" });
        provider.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProviderConfigurationField { Key = "apiBaseUrl", Label = "API Base URL", FieldType = ConfigurationFieldType.Url },
            new ProviderConfigurationField { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true },
            new ProviderConfigurationField { Key = "channelId", Label = "Channel", FieldType = ConfigurationFieldType.Text }
        ]);

        var configuration = new FulfilmentProviderConfiguration
        {
            Id = Guid.NewGuid(),
            ProviderKey = "acme-3pl",
            DisplayName = "Acme 3PL",
            IsEnabled = true,
            SettingsJson = $$"""{"apiBaseUrl":"https://api.vendor.example","apiKey":"{{StoredSecret}}","channelId":"1"}"""
        };
        var registered = new RegisteredFulfilmentProvider(provider.Object, configuration);

        var manager = new Mock<IFulfilmentProviderManager>();
        manager.Setup(m => m.GetConfiguredProviderAsync(configuration.Id, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        manager.Setup(m => m.GetProviderAsync("acme-3pl", false, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        var saved = new List<FulfilmentProviderConfiguration>();
        manager.Setup(m => m.SaveConfigurationAsync(It.IsAny<FulfilmentProviderConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<FulfilmentProviderConfiguration, CancellationToken>((c, _) => saved.Add(c))
            .ReturnsAsync((FulfilmentProviderConfiguration c, CancellationToken _) => c);

        // Single-store / Global context: the crossing guard does not apply, only the target-change guard.
        var adminUser = Mock.Of<IUser>();
        var backOfficeSecurity = new Mock<IBackOfficeSecurity>();
        backOfficeSecurity.SetupGet(s => s.CurrentUser).Returns(adminUser);
        var securityAccessor = new Mock<IBackOfficeSecurityAccessor>();
        securityAccessor.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurity.Object);
        var permissionEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        permissionEvaluator.Setup(p => p.IsAdministrator(adminUser)).Returns(true);

        var controller = new FulfilmentProvidersApiController(
            manager.Object,
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>(),
            new StoreContext(),
            permissionEvaluator: permissionEvaluator.Object,
            backOfficeSecurityAccessor: securityAccessor.Object);

        return (controller, configuration, saved);
    }
}
