using System.Text.Json.Serialization;

namespace Merchello.Core.AddressLookup.Providers.BuiltIn;

internal sealed record GooglePlacesAutocompleteRequest(
    [property: JsonPropertyName("input")] string Input,
    [property: JsonPropertyName("sessionToken")] string? SessionToken = null,
    [property: JsonPropertyName("languageCode")] string? LanguageCode = null,
    [property: JsonPropertyName("includedRegionCodes")] List<string>? IncludedRegionCodes = null,
    [property: JsonPropertyName("includedPrimaryTypes")] List<string>? IncludedPrimaryTypes = null);
