using System.Text.Json.Serialization;

namespace Merchello.Core.AddressLookup.Providers.BuiltIn;

internal sealed record GooglePlacesAutocompleteResponse(
    [property: JsonPropertyName("suggestions")] List<GooglePlacesSuggestionItem>? Suggestions);

internal sealed record GooglePlacesSuggestionItem(
    [property: JsonPropertyName("placePrediction")] GooglePlacesPrediction? PlacePrediction);

internal sealed record GooglePlacesPrediction(
    [property: JsonPropertyName("placeId")] string? PlaceId,
    [property: JsonPropertyName("text")] GooglePlacesLocalizedText? Text,
    [property: JsonPropertyName("structuredFormat")] GooglePlacesStructuredFormat? StructuredFormat);

internal sealed record GooglePlacesStructuredFormat(
    [property: JsonPropertyName("mainText")] GooglePlacesLocalizedText? MainText,
    [property: JsonPropertyName("secondaryText")] GooglePlacesLocalizedText? SecondaryText);

internal sealed record GooglePlacesLocalizedText(
    [property: JsonPropertyName("text")] string? Text);
