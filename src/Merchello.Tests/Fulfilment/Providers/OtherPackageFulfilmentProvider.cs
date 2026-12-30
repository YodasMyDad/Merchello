using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Providers;

namespace Merchello.Tests.Fulfilment.Providers;

/// <summary>A 3PL whose answer depends on the account that an order is sent to.</summary>
internal class OtherPackageFulfilmentProvider : FulfilmentProviderBase
{
    public const string Alias = "other-package-3pl";

    /// <summary>Gives the answer for the API key of an account.</summary>
    public static Func<string, FulfilmentOrderResult> Answer { get; set; } = FulfilmentOrderResult.Succeeded;

    public override FulfilmentProviderMetadata Metadata => new()
    {
        Key = Alias,
        DisplayName = "Other package 3PL",
        SupportsOrderSubmission = true
    };

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
            [new() { Key = "apiKey", Label = "API key", FieldType = ConfigurationFieldType.Password, IsSensitive = true }]);

    public override Task<FulfilmentOrderResult> SubmitOrderAsync(FulfilmentOrderRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(Answer(ProviderSettingsMaskingHelper.ParseSettingsAsStrings(Configuration?.SettingsJson).GetValueOrDefault("apiKey") ?? ""));
}
