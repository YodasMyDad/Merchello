using System.Text.Json;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// The content of a row's <see cref="ProviderConfiguration.SettingsJson"/>: either setting values, or a marker that says
/// which settings a store uses. A marker is never mixed with values, and the provider managers never hand it out.
/// </summary>
internal sealed class StoredProviderSettings
{
    private const string UseKey = "$use";
    private const string SwitchedOnKey = "$on";

    public StoredProviderSettingsChoice Choice { get; private init; }

    /// <summary>The setting values. Empty for a marker, and when the text cannot be read.</summary>
    public Dictionary<string, string> Values { get; private init; } = [];

    /// <summary>The text cannot be decrypted, or it is no JSON object.</summary>
    public bool IsUnreadable { get; private init; }

    public bool IsUndecryptable { get; private init; }

    public bool HasGlobalMarker => Choice is StoredProviderSettingsChoice.Global or StoredProviderSettingsChoice.GlobalSwitchedOnHere;

    /// <summary>The text to store for a choice.</summary>
    public static string ToJson(StoredProviderSettingsChoice choice) => choice switch
    {
        StoredProviderSettingsChoice.Own => """{"$use":"own"}""",
        StoredProviderSettingsChoice.Global => """{"$use":"global"}""",
        StoredProviderSettingsChoice.GlobalSwitchedOnHere => """{"$use":"global","$on":"store"}""",
        _ => throw new ArgumentOutOfRangeException(nameof(choice), choice, null)
    };

    public static StoredProviderSettings Read(string? settingsJson, Func<string, string>? unprotect = null)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return new StoredProviderSettings();
        }

        string text;
        try
        {
            text = unprotect == null ? settingsJson : unprotect(settingsJson);
        }
        catch (Exception)
        {
            return new StoredProviderSettings { IsUnreadable = true, IsUndecryptable = true };
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            {
                return new StoredProviderSettings { IsUnreadable = true };
            }
        }
        catch (JsonException)
        {
            return new StoredProviderSettings { IsUnreadable = true };
        }

        var values = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(text);
        return values.GetValueOrDefault(UseKey) switch
        {
            "own" => new StoredProviderSettings { Choice = StoredProviderSettingsChoice.Own },
            "global" => new StoredProviderSettings
            {
                Choice = values.ContainsKey(SwitchedOnKey)
                    ? StoredProviderSettingsChoice.GlobalSwitchedOnHere
                    : StoredProviderSettingsChoice.Global
            },
            _ => new StoredProviderSettings { Values = values }
        };
    }
}
