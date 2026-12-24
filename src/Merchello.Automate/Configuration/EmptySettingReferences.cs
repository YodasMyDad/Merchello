using System.Reflection;
using System.Text.Json;

namespace Merchello.Automate.Configuration;

/// <summary>
/// Finds settings that point to a configuration value (<c>$Umbraco:Automate:Variables:Name</c>) which is empty. Umbraco
/// Automate puts the value in place before Merchello sees the setting, so it looks as if the merchant had left the
/// setting blank, and blank often means "everything".
/// </summary>
internal static class EmptySettingReferences
{
    /// <summary>
    /// Returns each text setting that was filled in but became blank, with the text that is stored for it.
    /// </summary>
    internal static IEnumerable<(PropertyInfo Setting, string Stored)> Find(
        object settings,
        IReadOnlyDictionary<string, object?> storedSettings)
    {
        foreach (var setting in settings.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (setting.PropertyType != typeof(string) ||
                !setting.CanWrite ||
                !string.IsNullOrWhiteSpace((string?)setting.GetValue(settings)))
            {
                continue;
            }

            var stored = storedSettings.FirstOrDefault(s => s.Key.Equals(setting.Name, StringComparison.OrdinalIgnoreCase)).Value;
            var text = stored is JsonElement { ValueKind: JsonValueKind.String } json ? json.GetString() : stored as string;
            if (!string.IsNullOrWhiteSpace(text))
            {
                yield return (setting, text);
            }
        }
    }
}
