using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="StageProviderHandoffTool"/>.
/// </summary>
/// <remarks>
/// A value that is left out must not become a change, but the properties cannot say that something was left out. So
/// <see cref="IsTestMode"/> and <see cref="EnableAfterSave"/> are also kept as they were given: in the arguments of the
/// assistant, or with an object initializer. A value of the constructor counts as given when it is not the default.
/// </remarks>
public sealed record StageProviderHandoffArgs(
    string Category,
    string Alias,
    string? DisplayName = null,
    bool? IsTestMode = true,
    bool EnableAfterSave = true,
    Dictionary<string, string>? Configuration = null,
    string? StoreKey = null)
{
    private readonly bool? _isTestMode = IsTestMode;
    private readonly bool _isTestModeGiven = IsTestMode != true;
    private readonly bool? _enableAfterSave = EnableAfterSave ? null : false;

    // Used for the arguments of the assistant: only the values it gave are set
    [JsonConstructor]
    private StageProviderHandoffArgs(string category, string alias)
        : this(category, alias, DisplayName: null)
    {
    }

    [Description("Provider category: 'payment', 'shipping', 'tax', 'fulfilment', 'exchange-rate', or 'address-lookup'.")]
    public string Category { get; init; } = Category;

    [Description("Provider alias or key (e.g. 'stripe', 'paypal', 'braintree', 'manual', 'fedex').")]
    public string Alias { get; init; } = Alias;

    [Description("Optional display name for the configured provider.")]
    public string? DisplayName { get; init; } = DisplayName;

    [Description("Whether to run in Test Mode (payment providers only; a new provider always starts in Test Mode). Leave out to keep the current mode.")]
    public bool? IsTestMode
    {
        get => _isTestMode;
        init
        {
            _isTestMode = value;
            _isTestModeGiven = true;
        }
    }

    [Description("Whether to enable the provider once the merchant saves secret credentials in Backoffice. Defaults to true for a new provider; leave out to keep the current state of an existing one.")]
    public bool EnableAfterSave { get => _enableAfterSave ?? true; init => _enableAfterSave = value; }

    [Description("Non-sensitive provider configuration fields ONLY. NEVER pass API keys, passwords, or webhook secrets.")]
    public Dictionary<string, string>? Configuration { get; init; } = Configuration;

    [Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    public string? StoreKey { get; init; } = StoreKey;

    /// <summary>
    /// The values that were given, without the store key. Null stands for a value that was left out.
    /// </summary>
    internal object GetGivenValues() => new
    {
        Category,
        Alias,
        DisplayName,
        IsTestMode = _isTestModeGiven ? _isTestMode : null,
        EnableAfterSave = _enableAfterSave,
        Configuration
    };
}
