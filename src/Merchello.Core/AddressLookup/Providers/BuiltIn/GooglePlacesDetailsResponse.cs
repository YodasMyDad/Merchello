using System.Text.Json.Serialization;

namespace Merchello.Core.AddressLookup.Providers.BuiltIn;

internal sealed record GooglePlacesDetailsResponse(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("formattedAddress")] string? FormattedAddress,
    [property: JsonPropertyName("displayName")] GooglePlacesLocalizedText? DisplayName,
    [property: JsonPropertyName("types")] List<string>? Types,
    [property: JsonPropertyName("addressComponents")] List<GooglePlacesAddressComponent>? AddressComponents);

internal sealed record GooglePlacesAddressComponent(
    [property: JsonPropertyName("longText")] string? LongText,
    [property: JsonPropertyName("shortText")] string? ShortText,
    [property: JsonPropertyName("types")] List<string>? Types);

internal sealed record GooglePlacesErrorEnvelope(
    [property: JsonPropertyName("error")] GooglePlacesErrorDetail? Error);

internal sealed record GooglePlacesErrorDetail(
    [property: JsonPropertyName("code")] int? Code,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("status")] string? Status);
