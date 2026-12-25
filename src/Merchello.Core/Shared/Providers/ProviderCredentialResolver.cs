namespace Merchello.Core.Shared.Providers;

/// <summary>
/// The one rule that decides whose settings a provider uses inside a store. Every *ProviderManager calls it.
/// <para>
/// Name, order, on/off and payment method choices belong to the store override row. The settings (credentials, endpoint
/// and test mode) are one set that is never mixed: a store uses either its own complete set or the complete global one.
/// A global secret is handed to the store's own provider instance and is never written to, or returned on, the override
/// row.
/// </para>
/// <para>
/// A store row says which set it uses: it holds its own values, or a marker (<see cref="StoredProviderSettings"/>). Rows
/// of versions that had no markers are read so that a store which worked keeps its result: a provider that cannot work
/// without credentials uses the global set when the row has none, and a provider that needs none keeps running on its own
/// defaults. Only for Merchello's own providers is it known that a required field is really needed. A provider of another
/// package keeps what it had, and staff are asked to choose.
/// </para>
/// </summary>
internal static class ProviderCredentialResolver
{
    /// <summary>
    /// Selects the row to show for a provider, and the row whose settings configure it.
    /// </summary>
    /// <param name="followsGlobalSwitch">
    /// True for kinds with an on/off switch per provider. False for kinds with one active provider, where "off" globally
    /// only means that another provider is active.
    /// </param>
    /// <param name="runsWithoutReadableSettings">
    /// True for payment providers: one that needs no credentials keeps working when its settings cannot be decrypted.
    /// </param>
    /// <param name="isBuiltIn">See <see cref="IsBuiltIn"/>.</param>
    public static async Task<(T? Setting, T? SettingsSource)> ResolveAsync<T>(
        IReadOnlyCollection<T> settings,
        string providerKey,
        Guid cacheKey,
        Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>> getFields,
        Func<string, string> unprotect,
        bool followsGlobalSwitch,
        CancellationToken cancellationToken,
        bool runsWithoutReadableSettings = false,
        bool isBuiltIn = false) where T : ProviderConfiguration
    {
        var setting = ProviderStoreScopeHelper.SelectEffectiveSetting(settings, providerKey, cacheKey);
        if (setting == null || cacheKey == Guid.Empty)
        {
            return (setting, setting);
        }

        var global = ProviderStoreScopeHelper.SelectEffectiveSetting(settings, providerKey, Guid.Empty);
        var globalValues = StoredProviderSettings.Read(global?.SettingsJson, unprotect).Values;
        setting.HasGlobalConfiguration = global != null;
        setting.GlobalConfigurationKeys = globalValues
            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value))
            .Select(kvp => kvp.Key)
            .ToList();

        if (!setting.StoreId.HasValue)
        {
            setting.UsesGlobalConfiguration = true;
            return (setting, setting);
        }

        var stored = StoredProviderSettings.Read(setting.SettingsJson, unprotect);
        var fields = await TryGetFieldsAsync(getFields, cancellationToken);
        var needsCredentials = fields == null ? (bool?)null : NeedsCredentials(fields);

        if (stored.IsUnreadable)
        {
            // Settings that cannot be read are still the store's own: never replace them with the global ones.
            setting.HasUnreadableConfiguration = true;
            setting.SettingsJson = null;
            if (needsCredentials != false || (stored.IsUndecryptable && !runsWithoutReadableSettings))
            {
                setting.CannotRun = setting.IsEnabled;
                setting.IsEnabled = setting.IsEnabled && !followsGlobalSwitch;
            }

            return (setting, setting);
        }

        if (UsesGlobal(stored, fields, isBuiltIn))
        {
            setting.UsesGlobalConfiguration = true;
            setting.SettingsJson = null;
            if (followsGlobalSwitch && needsCredentials != false)
            {
                setting.IsEnabled = setting.IsEnabled &&
                    global != null &&
                    (global.IsEnabled || stored.Choice == StoredProviderSettingsChoice.GlobalSwitchedOnHere);
            }

            return (setting, global);
        }

        if (stored.Choice == StoredProviderSettingsChoice.Own)
        {
            setting.SettingsJson = null;
        }
        else if (fields != null && (stored.Values.Count == 0 || (needsCredentials == true && !HasOwnValues(stored.Values, fields))))
        {
            setting.NeedsSettingsChoice = fields.Any(f =>
                globalValues.TryGetValue(f.Key, out var globalValue) &&
                !string.IsNullOrWhiteSpace(globalValue) &&
                !IsDefaultValue(f, globalValue));
        }

        return (setting, setting);
    }

    /// <summary>
    /// True for a provider that ships with Merchello. A field is required unless its provider says otherwise, so another
    /// package can leave a field "required" that its provider works without.
    /// </summary>
    public static bool IsBuiltIn(object? provider) =>
        provider?.GetType().Assembly == typeof(ProviderCredentialResolver).Assembly;

    /// <summary>True when somebody must fill in a required field, as far as the provider says.</summary>
    public static bool NeedsCredentials(IEnumerable<ProviderConfigurationField> fields) => fields.Any(IsRequiredWithoutDefault);

    /// <summary>
    /// True when <paramref name="values"/> hold anything a store entered itself. For a provider that needs credentials,
    /// values that only repeat a field's default do not count. For any other provider, saving the form at all counts.
    /// </summary>
    public static bool HasOwnValues(
        IReadOnlyDictionary<string, string> values,
        IEnumerable<ProviderConfigurationField> fields)
    {
        var declared = fields.ToList();
        if (!NeedsCredentials(declared))
        {
            return values.Count > 0;
        }

        return values.Any(kvp =>
            !string.IsNullOrWhiteSpace(kvp.Value) &&
            !ProviderSettingsMaskingHelper.IsMaskedValue(kvp.Value) &&
            !IsDefaultValue(declared.FirstOrDefault(f => string.Equals(f.Key, kvp.Key, StringComparison.OrdinalIgnoreCase)), kvp.Value));
    }

    /// <summary>
    /// Labels of the required fields that a store's own set does not fill in.
    /// </summary>
    public static List<string> GetMissingRequiredFields(
        IReadOnlyDictionary<string, string> values,
        IEnumerable<ProviderConfigurationField> fields)
    {
        return fields
            .Where(IsRequiredWithoutDefault)
            .Where(f => !values.TryGetValue(f.Key, out var value) ||
                        string.IsNullOrWhiteSpace(value) ||
                        ProviderSettingsMaskingHelper.IsMaskedValue(value))
            .Select(f => f.Label)
            .ToList();
    }

    /// <summary>
    /// The global settings a store may merge into its own when it saves: all values except the secrets.
    /// </summary>
    public static async Task<Dictionary<string, string>> WithoutSecretsAsync(
        IReadOnlyDictionary<string, string> values,
        Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>> getFields,
        CancellationToken cancellationToken)
    {
        var fields = await TryGetFieldsAsync(getFields, cancellationToken);
        if (fields == null)
        {
            return [];
        }

        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        return values
            .Where(kvp => !sensitiveKeys.Contains(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<List<ProviderConfigurationField>?> TryGetFieldsAsync(
        Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>> getFields,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await getFields(cancellationToken))?.ToList() ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A provider that cannot describe its fields must not stop the other providers from loading.
            return null;
        }
    }

    /// <summary>A field is required unless its provider says otherwise. An unticked checkbox is an answer too.</summary>
    private static bool IsRequiredWithoutDefault(ProviderConfigurationField field) =>
        field.IsRequired &&
        field.FieldType != ConfigurationFieldType.Checkbox &&
        !string.IsNullOrWhiteSpace(field.Key) && string.IsNullOrWhiteSpace(field.DefaultValue);

    private static bool IsDefaultValue(ProviderConfigurationField? field, string value)
    {
        if (field == null)
        {
            return false;
        }

        var defaultValue = field.DefaultValue ??
            (field.FieldType == ConfigurationFieldType.Checkbox ? "false" : null);
        return string.Equals(defaultValue?.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a store row uses the global settings. A row without a marker comes from an older version: it uses them only
    /// when the provider could certainly not work without credentials and the row holds none.
    /// </summary>
    public static bool UsesGlobal(
        StoredProviderSettings stored,
        IReadOnlyCollection<ProviderConfigurationField>? fields,
        bool isBuiltIn) =>
        stored.HasGlobalMarker ||
        (stored.Choice == StoredProviderSettingsChoice.None &&
         isBuiltIn &&
         fields != null &&
         NeedsCredentials(fields) &&
         !HasOwnValues(stored.Values, fields));
}
