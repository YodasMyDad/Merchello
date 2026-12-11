using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="StageProviderHandoffTool"/>.
/// </summary>
public sealed record StageProviderHandoffArgs(
    [property: Description("Provider category: 'payment', 'shipping', 'tax', 'fulfilment', 'exchange-rate', or 'address-lookup'.")]
    string Category,
    [property: Description("Provider alias or key (e.g. 'stripe', 'paypal', 'braintree', 'manual', 'fedex').")]
    string Alias,
    [property: Description("Optional display name for the configured provider.")]
    string? DisplayName = null,
    [property: Description("Whether to run in Test Mode (payment providers only; forced true on initial creation).")]
    bool? IsTestMode = true,
    [property: Description("Whether to enable the provider once the merchant saves secret credentials in Backoffice. Defaults to true.")]
    bool EnableAfterSave = true,
    [property: Description("Non-sensitive provider configuration fields ONLY. NEVER pass API keys, passwords, or webhook secrets.")]
    Dictionary<string, string>? Configuration = null,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
