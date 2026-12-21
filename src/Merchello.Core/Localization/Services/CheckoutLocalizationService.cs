using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Merchello.Core.Localization.Services.Interfaces;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Localization.Services;

public class CheckoutLocalizationService(
    IDictionaryItemService? dictionaryItemService = null) : ICheckoutLocalizationService
{
    private const string ResourcePrefix = "Merchello.Core.Localization.Resources.checkout.";
    private const string ResourceSuffix = ".json";

    private sealed record EmbeddedLocalizationData(
        Dictionary<string, string> EnglishDefaults,
        Dictionary<string, Dictionary<string, string>> BuiltInTranslations,
        Dictionary<string, Dictionary<string, string>> RegionalOverrides);

    private static readonly Lazy<EmbeddedLocalizationData> EmbeddedData = new(LoadEmbeddedBundles);

    private static EmbeddedLocalizationData LoadEmbeddedBundles()
    {
        var assembly = typeof(CheckoutLocalizationService).GetTypeInfo().Assembly;
        var englishDefaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var builtInTranslations = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var regionalOverrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase) ||
                !resourceName.EndsWith(ResourceSuffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cultureCode = resourceName[ResourcePrefix.Length..^ResourceSuffix.Length].ToLowerInvariant();
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                continue;
            }

            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
            if (parsed == null)
            {
                continue;
            }

            var dict = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);

            if (cultureCode == "en")
            {
                englishDefaults = dict;
            }
            else if (cultureCode.Contains('-'))
            {
                regionalOverrides[cultureCode] = dict;
            }
            else
            {
                builtInTranslations[cultureCode] = dict;
            }
        }

        return new EmbeddedLocalizationData(englishDefaults, builtInTranslations, regionalOverrides);
    }

    internal static IReadOnlyDictionary<string, string> BuiltInEnglishDefaults =>
        EmbeddedData.Value.EnglishDefaults;

    internal static IReadOnlyDictionary<string, string>? GetBuiltInLanguageBundle(string languageCode) =>
        EmbeddedData.Value.BuiltInTranslations.TryGetValue(languageCode, out var dict) ? dict : null;

    internal static IReadOnlyDictionary<string, string>? GetRegionalOverrideBundle(string culture) =>
        EmbeddedData.Value.RegionalOverrides.TryGetValue(culture, out var dict) ? dict : null;

    internal static IReadOnlyCollection<string> GetAllSupportedCultures() =>
        ["en", .. EmbeddedData.Value.BuiltInTranslations.Keys.OrderBy(k => k), .. EmbeddedData.Value.RegionalOverrides.Keys.OrderBy(k => k)];

    public bool IsRightToLeft(string? culture = null)
    {
        var effective = string.IsNullOrWhiteSpace(culture)
            ? CultureInfo.CurrentUICulture.Name
            : culture.Trim();
        if (string.IsNullOrWhiteSpace(effective))
        {
            return false;
        }

        try
        {
            return CultureInfo.GetCultureInfo(effective).TextInfo.IsRightToLeft;
        }
        catch (CultureNotFoundException)
        {
            var baseCode = effective.Split(['-', '_'])[0].ToLowerInvariant();
            return baseCode is "ar" or "he" or "iw" or "fa" or "ur" or "ps" or "sd" or "ug" or "yi" or "dv";
        }
    }

    internal static Dictionary<string, string> GetEmbeddedStringsForCulture(string? culture)
    {
        var data = EmbeddedData.Value;
        var rawCulture = string.IsNullOrWhiteSpace(culture)
            ? CultureInfo.CurrentUICulture.Name
            : culture.Trim();
        var effectiveCulture = string.IsNullOrWhiteSpace(rawCulture)
            ? "en"
            : rawCulture.Replace('_', '-');
        var lowerCulture = effectiveCulture.ToLowerInvariant();
        var lang = lowerCulture.Split('-')[0];

        // Map common culture aliases to Umbraco v17 canonical bundle codes
        if (lang == "no")
        {
            lang = "nb";
        }

        // 1. Start with UK English defaults
        var bundle = new Dictionary<string, string>(data.EnglishDefaults, StringComparer.OrdinalIgnoreCase);

        // 2. Layer neutral language bundle (e.g. da, nl, de, fr, es, pt, zh, ar, he, ...)
        if (data.BuiltInTranslations.TryGetValue(lang, out var langDict))
        {
            foreach (var kvp in langDict)
            {
                bundle[kvp.Key] = kvp.Value;
            }
        }

        // 3. Layer regional dialect/script bundle (e.g. en-US over en, pt-BR over pt, zh-TW / zh-Hant over zh)
        var regionalKey = lowerCulture;
        if (!data.RegionalOverrides.ContainsKey(regionalKey) &&
            (lowerCulture.StartsWith("zh-hant", StringComparison.Ordinal) ||
             lowerCulture is "zh-hk" or "zh-mo"))
        {
            regionalKey = "zh-tw";
        }

        if (data.RegionalOverrides.TryGetValue(regionalKey, out var regionalDict))
        {
            foreach (var kvp in regionalDict)
            {
                bundle[kvp.Key] = kvp.Value;
            }
        }

        return bundle;
    }

    public async Task<Dictionary<string, string>> GetLocalizedStringsAsync(
        string? culture = null,
        CancellationToken ct = default)
    {
        var rawCulture = string.IsNullOrWhiteSpace(culture)
            ? CultureInfo.CurrentUICulture.Name
            : culture.Trim();
        var effectiveCulture = string.IsNullOrWhiteSpace(rawCulture)
            ? "en"
            : rawCulture.Replace('_', '-');
        var bundle = GetEmbeddedStringsForCulture(effectiveCulture);
        var lang = effectiveCulture.Split('-')[0].ToLowerInvariant();

        // 4. Overlay any merchant-customized Umbraco Dictionary entries under "Merchello.*"
        if (dictionaryItemService != null)
        {
            try
            {
                var items = await dictionaryItemService.GetAtRootAsync();
                var merchelloRoot = items.FirstOrDefault(i =>
                    string.Equals(i.ItemKey, "Merchello", StringComparison.OrdinalIgnoreCase));
                if (merchelloRoot != null)
                {
                    var descendants = await dictionaryItemService.GetDescendantsAsync(merchelloRoot.Key);
                    foreach (var item in descendants)
                    {
                        var translation = item.Translations.FirstOrDefault(t =>
                                string.Equals(t.LanguageIsoCode, effectiveCulture, StringComparison.OrdinalIgnoreCase))
                            ?? item.Translations.FirstOrDefault(t =>
                                t.LanguageIsoCode.StartsWith(lang + "-", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(t.LanguageIsoCode, lang, StringComparison.OrdinalIgnoreCase));

                        if (translation != null && !string.IsNullOrWhiteSpace(translation.Value))
                        {
                            var normalizedKey = item.ItemKey.StartsWith("Merchello.", StringComparison.OrdinalIgnoreCase)
                                ? item.ItemKey["Merchello.".Length..]
                                : item.ItemKey;
                            bundle[normalizedKey] = translation.Value;
                        }
                    }
                }
            }
            catch
            {
                // Graceful fallback to built-in translations when dictionary lookup is unavailable.
            }
        }

        return bundle;
    }
}
