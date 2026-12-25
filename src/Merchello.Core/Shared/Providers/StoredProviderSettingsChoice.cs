namespace Merchello.Core.Shared.Providers;

/// <summary>What a store row says about the settings it uses.</summary>
internal enum StoredProviderSettingsChoice
{
    /// <summary>No marker: the row holds its own values, or an older version saved it.</summary>
    None,

    /// <summary>The store's own settings, without any value: the provider's defaults.</summary>
    Own,

    /// <summary>The global settings.</summary>
    Global,

    /// <summary>The global settings, for a provider that staff switched on in the store while it was off globally.</summary>
    GlobalSwitchedOnHere
}
