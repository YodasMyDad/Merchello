namespace Merchello.Core.Shared.Providers;

/// <summary>
/// The one rule for saving provider settings, shared by every provider controller. In a store, the result is either the
/// complete global set or a complete set of the store's own. Global secrets are never merged into a store's settings.
/// </summary>
internal sealed class ProviderConfigurationChange
{
    private ProviderConfigurationChange()
    {
    }

    /// <summary>Why the change is refused, or null.</summary>
    public string? Error { get; private init; }

    /// <summary>The stored settings stay exactly as they are.</summary>
    public bool KeepsStored { get; private init; }

    /// <summary>The store has no settings of its own and uses the global ones.</summary>
    public bool UsesGlobal { get; private init; }

    /// <summary>
    /// Nobody chose other settings than the ones in use, for example because only the name changed. An existing row then
    /// keeps the settings it has, also when somebody else just entered new ones.
    /// </summary>
    public bool KeepsSettingsInUse { get; private init; }

    /// <summary>The settings to store, when neither of the two above applies.</summary>
    public Dictionary<string, string> Values { get; private init; } = [];

    public static ProviderConfigurationChange Resolve(ProviderConfigurationChangeRequest request)
    {
        var fields = request.Fields;
        var isStoredUnreadable = request.IsStoredUnreadable || request.Setting is { HasUnreadableConfiguration: true };
        var isInStore = ProviderStoreScopeHelper.ResolveTargetStoreId(request.StoreContext).HasValue;
        var usesGlobalNow = isInStore && request.Setting is null or { StoreId: null } or { UsesGlobalConfiguration: true };

        if (isInStore && request.UseGlobalConfiguration == true)
        {
            return request.Setting is { StoreId: null } or { HasGlobalConfiguration: true }
                ? new ProviderConfigurationChange { UsesGlobal = true, KeepsSettingsInUse = usesGlobalNow }
                : Refuse("There are no global settings for this provider. Enter this store's own settings.");
        }

        var submitted = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Submitted, fields);
        var isNothingSubmitted = request.Submitted == null || (submitted.Count == 0 && fields.Count > 0);

        if (usesGlobalNow)
        {
            var isOwnSetSubmitted = !isNothingSubmitted && ProviderCredentialResolver.HasOwnValues(submitted, fields);
            return isOwnSetSubmitted || request.UseGlobalConfiguration == false
                ? CreateOwnSet(submitted, fields, request.UseGlobalConfiguration == false)
                : request.IsTestModeChanged
                    ? Refuse("Test mode belongs to the credentials, and this store uses the global ones. Enter this store's own credentials to change it.")
                    : new ProviderConfigurationChange { UsesGlobal = true, KeepsSettingsInUse = true };
        }

        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        var hasSecretToReenter =
            ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(submitted, sensitiveKeys) ||
            ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(submitted, request.Stored, sensitiveKeys);

        if (request.IsTestModeChanged && (hasSecretToReenter || (isStoredUnreadable && isNothingSubmitted)))
        {
            return Refuse("Credentials must be re-entered when switching between Live and Test mode.");
        }

        if (isNothingSubmitted)
        {
            return new ProviderConfigurationChange { KeepsStored = true, KeepsSettingsInUse = !request.IsTestModeChanged };
        }

        if (isStoredUnreadable && !HasReenteredCredentials(submitted, fields, sensitiveKeys))
        {
            return Refuse("Stored provider credentials could not be decrypted. Please re-enter credentials before saving configuration changes.");
        }

        var isTargetChanged = ProviderSettingsMaskingHelper.HasConnectionTargetChanged(submitted, request.Stored, fields);
        if (isTargetChanged && hasSecretToReenter)
        {
            return Refuse("Credentials must be re-entered when changing the provider target host or endpoint URL.");
        }

        var values = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
            submitted,
            isTargetChanged || request.IsTestModeChanged || isStoredUnreadable ? null : request.Stored,
            sensitiveKeys);

        return isInStore
            ? CreateOwnSet(values, fields, isExplicit: false)
            : new ProviderConfigurationChange { Values = values };
    }

    public static string IncompleteMessage(IReadOnlyCollection<string> missingFields) =>
        "A store uses either its own settings or the global ones, never a mix of both. " +
        $"Enter this store's own values for: {string.Join(", ", missingFields)}. Or use the global settings.";

    private static ProviderConfigurationChange CreateOwnSet(
        Dictionary<string, string> values,
        IReadOnlyCollection<ProviderConfigurationField> fields,
        bool isExplicit)
    {
        // A mask stands for a secret this store does not have.
        var maskedLabels = fields
            .Where(f => f.IsSensitive && values.TryGetValue(f.Key, out var value) && ProviderSettingsMaskingHelper.IsMaskedValue(value))
            .Select(f => f.Label);
        var missing = ProviderCredentialResolver.GetMissingRequiredFields(values, fields).Union(maskedLabels).ToList();
        if (missing.Count > 0)
        {
            return Refuse(IncompleteMessage(missing));
        }

        return isExplicit && !ProviderCredentialResolver.HasOwnValues(values, fields)
            ? Refuse("Enter this store's own settings, or use the global settings.")
            : new ProviderConfigurationChange { Values = values };
    }

    private static bool HasReenteredCredentials(
        Dictionary<string, string> submitted,
        IReadOnlyCollection<ProviderConfigurationField> fields,
        HashSet<string> sensitiveKeys)
    {
        bool IsEntered(string key) =>
            submitted.TryGetValue(key, out var value) &&
            !string.IsNullOrWhiteSpace(value) &&
            !ProviderSettingsMaskingHelper.IsMaskedValue(value);

        return !ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(submitted, sensitiveKeys) &&
               fields.Where(f => f.IsRequired && f.IsSensitive).All(f => IsEntered(f.Key)) &&
               (sensitiveKeys.Count == 0 || sensitiveKeys.Any(IsEntered));
    }

    private static ProviderConfigurationChange Refuse(string error) => new() { Error = error };
}
