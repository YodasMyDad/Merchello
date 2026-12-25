using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// What a caller sent when saving a provider, next to what is stored now.
/// </summary>
internal sealed class ProviderConfigurationChangeRequest
{
    /// <summary>The submitted settings, or null when the caller sent none.</summary>
    public IReadOnlyDictionary<string, string>? Submitted { get; init; }

    /// <summary>
    /// True: the store uses the global settings. False: the store uses its own. Null: decide from what was submitted.
    /// Has no meaning outside a store.
    /// </summary>
    public bool? UseGlobalConfiguration { get; init; }

    /// <summary>The row that is in effect now, as loaded by the provider manager.</summary>
    public ProviderConfiguration? Setting { get; init; }

    /// <summary>The readable settings of <see cref="Setting"/>.</summary>
    public IReadOnlyDictionary<string, string>? Stored { get; init; }

    public required IReadOnlyCollection<ProviderConfigurationField> Fields { get; init; }

    public IStoreContext? StoreContext { get; init; }

    /// <summary>True when the caller also switches between test and live mode.</summary>
    public bool IsTestModeChanged { get; init; }

    /// <summary>True when the stored settings could not be decrypted.</summary>
    public bool IsStoredUnreadable { get; init; }
}
