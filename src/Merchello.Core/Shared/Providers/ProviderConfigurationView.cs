using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// What a response may show about a provider's settings. Secrets are masked. In a store that uses the global settings,
/// only the names of the filled-in fields are shown, because staff of one store may not see values every store shares.
/// The same goes for the view of all stores when the user has access to only some of them.
/// </summary>
internal sealed class ProviderConfigurationView
{
    public Dictionary<string, string>? Configuration { get; private init; }
    public bool IsStoreOverride { get; private init; }
    public bool InheritsGlobal { get; private init; }
    public bool UsesGlobalConfiguration { get; private init; }
    public bool HasGlobalConfiguration { get; private init; }
    public List<string> GlobalConfigurationKeys { get; private init; } = [];
    public List<string> MissingConfigurationFields { get; private init; } = [];

    /// <summary>The stored settings cannot be read. A provider that needs credentials does not run until they are entered again.</summary>
    public bool HasUnreadableConfiguration { get; private init; }

    /// <summary>The store runs on the provider's defaults while the global settings differ, and nobody has chosen yet.</summary>
    public bool NeedsSettingsChoice { get; private init; }

    /// <summary>The filled-in fields of the settings in use, for "is it configured" checks.</summary>
    public IReadOnlySet<string> FilledInKeys { get; private init; } = new HashSet<string>();

    /// <summary>True when the current view belongs to a store, or to a user of only some stores.</summary>
    public static bool HidesGlobalValues(IStoreContext? storeContext) =>
        ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext).HasValue ||
        storeContext?.GetScopeFilter() is { IsAllStores: true, AllowedStoreIds: not null };

    public static ProviderConfigurationView Create(
        ProviderConfiguration? setting,
        IReadOnlyDictionary<string, string>? values,
        IEnumerable<ProviderConfigurationField>? providerFields,
        IStoreContext? storeContext)
    {
        values ??= new Dictionary<string, string>();
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var isInherited = setting is { StoreId: null } && HidesGlobalValues(storeContext);
        var isOverride = targetStoreId.HasValue && setting != null && setting.StoreId == targetStoreId;
        var usesGlobal = isInherited || (isOverride && setting!.UsesGlobalConfiguration);
        var keysWithValue = values
            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value) && !ProviderSettingsMaskingHelper.IsMaskedValue(kvp.Value))
            .Select(kvp => kvp.Key)
            .ToList();
        List<string> globalKeys = isInherited || isOverride ? [.. setting!.GlobalConfigurationKeys] : [];
        if (isInherited && globalKeys.Count == 0)
        {
            // The row of a manager that does not resolve global settings itself.
            globalKeys = keysWithValue;
        }

        // Mask everything for a provider that is not installed any more: its secret fields are unknown.
        var fields = providerFields?.ToList();
        var sensitiveKeys = fields == null
            ? values.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);

        return new ProviderConfigurationView
        {
            Configuration = usesGlobal || values.Count == 0
                ? null
                : ProviderSettingsMaskingHelper.MaskSensitiveValues(values, sensitiveKeys),
            IsStoreOverride = isOverride,
            InheritsGlobal = isInherited,
            UsesGlobalConfiguration = usesGlobal,
            HasGlobalConfiguration = isInherited || (isOverride && setting!.HasGlobalConfiguration),
            GlobalConfigurationKeys = globalKeys,
            MissingConfigurationFields =
                isOverride && !usesGlobal && fields != null && ProviderCredentialResolver.HasOwnValues(values, fields)
                    ? ProviderCredentialResolver.GetMissingRequiredFields(values, fields)
                    : [],
            HasUnreadableConfiguration = setting?.HasUnreadableConfiguration ?? false,
            NeedsSettingsChoice = isOverride && setting!.NeedsSettingsChoice,
            FilledInKeys = (usesGlobal ? globalKeys : keysWithValue).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
    }
}
