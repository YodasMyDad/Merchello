using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.AddressLookup.Providers.BuiltIn;

/// <summary>
/// Built-in global address lookup provider powered by Google Places API (New).
/// Uses X-Goog-Api-Key header authentication, minimal field masks, and sessionToken billing grouping.
/// </summary>
public class GooglePlacesAddressLookupProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<GooglePlacesAddressLookupProvider> logger) : AddressLookupProviderBase
{
    private const string BaseUrl = "https://places.googleapis.com/v1";
    private const string ApiKeyField = "apiKey";
    private const string LanguageField = "language";
    private const string AllowedCountriesField = "allowedCountries";
    private const string RestrictToAddressesField = "restrictToAddresses";
    private const string HttpClientName = "AddressLookup";

    private const string AutocompleteFieldMask =
        "suggestions.placePrediction.placeId,suggestions.placePrediction.text,suggestions.placePrediction.structuredFormat";
    private const string DetailsFieldMaskEssentials =
        "id,formattedAddress,addressComponents,types";
    private const string DetailsFieldMaskWithBusinessName =
        "id,formattedAddress,addressComponents,displayName,types";
    private const string ValidationFieldMask =
        "suggestions.placePrediction.placeId";

    private static readonly List<string> AddressPrimaryTypes =
        ["street_address", "subpremise", "premise", "route", "postal_code"];

    private static readonly HashSet<string> StreetLevelPlaceTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "street_address",
        "subpremise",
        "premise",
        "route",
        "postal_code",
        "intersection"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient = httpClientFactory.CreateClient(HttpClientName);

    public override AddressLookupProviderMetadata Metadata => new(
        Alias: "google-places",
        DisplayName: "Google Places",
        Icon: "icon-map-location",
        Description: "Global address autocomplete powered by Google Places API (New)",
        RequiresApiCredentials: true,
        SupportedCountries: ParseAllowedCountries(),
        SetupInstructions: "Enable Places API (New) in Google Cloud Console, create an API key restricted to Places API (New), and paste it below.",
        IconSvg: ProviderBrandLogoCatalog.GooglePlaces);

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = ApiKeyField,
                Label = "API Key",
                Description = "Your Google Cloud API key with Places API (New) enabled. Stored encrypted and never inherited automatically into store overrides.",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true,
                Placeholder = "AIzaSy..."
            },
            new ProviderConfigurationField
            {
                Key = LanguageField,
                Label = "Language Code (Optional)",
                Description = "Optional BCP-47 language code for localized address suggestions (e.g. en, en-GB, fr, de, es). Leave blank for Google's default.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "en"
            },
            new ProviderConfigurationField
            {
                Key = AllowedCountriesField,
                Label = "Allowed Countries (Optional)",
                Description = "Optional comma-separated 2-letter ISO 3166-1 alpha-2 country codes (e.g. GB, US, CA — use GB for United Kingdom, not UK). Leave blank for global coverage.",
                FieldType = ConfigurationFieldType.Text,
                IsRequired = false,
                Placeholder = "GB, US, CA"
            },
            new ProviderConfigurationField
            {
                Key = RestrictToAddressesField,
                Label = "Restrict to Street Addresses Only",
                Description = "When enabled, excludes business and landmark names, returns only street addresses and postcodes, and uses Google Places Essentials SKU pricing (omitting displayName).",
                FieldType = ConfigurationFieldType.Checkbox,
                IsRequired = false,
                DefaultValue = "false"
            }
        ]);
    }

    public override async Task<AddressLookupSuggestionsResult> GetSuggestionsAsync(
        AddressLookupSuggestionsRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return AddressLookupSuggestionsResult.Fail("Query is required.");
        }

        string apiKey;
        try
        {
            apiKey = GetRequiredConfigValue(ApiKeyField);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Google Places configuration error during autocomplete.");
            return AddressLookupSuggestionsResult.Fail("Address lookup provider is not configured.");
        }

        try
        {
            var allowedCountries = ParseAllowedCountries();
            if (!string.IsNullOrWhiteSpace(request.CountryCode) && allowedCountries is { Count: > 0 })
            {
                var requested = request.CountryCode.Trim().ToUpperInvariant();
                if (requested.Length == 2 && requested.All(char.IsLetter) &&
                    !allowedCountries.Contains(requested, StringComparer.OrdinalIgnoreCase))
                {
                    return AddressLookupSuggestionsResult.Ok([]);
                }
            }

            var regionCodes = ResolveIncludedRegionCodes(request.CountryCode);
            var language = NormalizeLanguage(GetConfigValue(LanguageField));
            var sessionToken = NormalizeSessionToken(request.SessionId);
            var restrictToAddresses = GetConfigBool(RestrictToAddressesField, defaultValue: false);

            var payload = new GooglePlacesAutocompleteRequest(
                Input: request.Query.Trim(),
                SessionToken: sessionToken,
                LanguageCode: language,
                IncludedRegionCodes: regionCodes,
                IncludedPrimaryTypes: restrictToAddresses ? AddressPrimaryTypes : null);

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/places:autocomplete")
            {
                Content = JsonContent.Create(payload, options: JsonOptions)
            };
            httpRequest.Headers.TryAddWithoutValidation("X-Goog-Api-Key", apiKey);
            httpRequest.Headers.TryAddWithoutValidation("X-Goog-FieldMask", AutocompleteFieldMask);

            using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Google Places autocomplete returned HTTP {StatusCode}.", (int)response.StatusCode);
                return AddressLookupSuggestionsResult.Fail("Address lookup service is currently unavailable.");
            }

            var data = await response.Content.ReadFromJsonAsync<GooglePlacesAutocompleteResponse>(
                JsonOptions, cancellationToken);

            if (data?.Suggestions == null)
            {
                return AddressLookupSuggestionsResult.Ok([]);
            }

            var suggestions = data.Suggestions
                .Select(s => s.PlacePrediction)
                .Where(p => p != null && !string.IsNullOrWhiteSpace(p.PlaceId))
                .Select(p =>
                {
                    var label = p!.StructuredFormat?.MainText?.Text?.Trim();
                    var description = p.StructuredFormat?.SecondaryText?.Text?.Trim();
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        label = p.Text?.Text?.Trim() ?? p.PlaceId!;
                    }

                    return new AddressLookupSuggestion(p.PlaceId!.Trim(), label, string.IsNullOrWhiteSpace(description) ? null : description);
                });

            if (request.Limit.HasValue && request.Limit.Value > 0)
            {
                suggestions = suggestions.Take(request.Limit.Value);
            }

            return AddressLookupSuggestionsResult.Ok(suggestions.ToList());
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Google Places autocomplete timed out ({ExceptionType}).", ex.GetType().Name);
            return AddressLookupSuggestionsResult.Fail("Address lookup request timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Google Places autocomplete failed ({ExceptionType}).", ex.GetType().Name);
            return AddressLookupSuggestionsResult.Fail("Address lookup request failed.");
        }
    }

    public override async Task<AddressLookupAddressResult> GetAddressAsync(
        AddressLookupResolveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Id))
        {
            return AddressLookupAddressResult.Fail("Address id is required.");
        }

        var placeId = request.Id.Trim();
        if (!IsValidPlaceId(placeId))
        {
            return AddressLookupAddressResult.Fail("Invalid address identifier.");
        }

        string apiKey;
        try
        {
            apiKey = GetRequiredConfigValue(ApiKeyField);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Google Places configuration error during address resolve.");
            return AddressLookupAddressResult.Fail("Address lookup provider is not configured.");
        }

        try
        {
            var url = $"{BaseUrl}/places/{Uri.EscapeDataString(placeId)}";
            List<string> queryParts = [];

            var sessionToken = NormalizeSessionToken(request.SessionId);
            if (!string.IsNullOrEmpty(sessionToken))
            {
                queryParts.Add($"sessionToken={Uri.EscapeDataString(sessionToken)}");
            }

            var language = NormalizeLanguage(GetConfigValue(LanguageField));
            if (!string.IsNullOrEmpty(language))
            {
                queryParts.Add($"languageCode={Uri.EscapeDataString(language)}");
            }

            if (queryParts.Count > 0)
            {
                url += "?" + string.Join("&", queryParts);
            }

            var restrictToAddresses = GetConfigBool(RestrictToAddressesField);
            var detailsFieldMask = restrictToAddresses
                ? DetailsFieldMaskEssentials
                : DetailsFieldMaskWithBusinessName;

            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
            httpRequest.Headers.TryAddWithoutValidation("X-Goog-Api-Key", apiKey);
            httpRequest.Headers.TryAddWithoutValidation("X-Goog-FieldMask", detailsFieldMask);

            using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Google Places details returned HTTP {StatusCode}.", (int)response.StatusCode);
                return AddressLookupAddressResult.Fail("Address lookup service is currently unavailable.");
            }

            var data = await response.Content.ReadFromJsonAsync<GooglePlacesDetailsResponse>(
                JsonOptions, cancellationToken);
            if (data == null)
            {
                return AddressLookupAddressResult.Fail("Invalid response from address lookup provider.");
            }

            var address = MapToAddress(data, request.CountryCode);
            var allowedCountries = ParseAllowedCountries();
            if (allowedCountries is { Count: > 0 } &&
                (string.IsNullOrWhiteSpace(address.CountryCode) ||
                 !allowedCountries.Contains(address.CountryCode, StringComparer.OrdinalIgnoreCase)))
            {
                return AddressLookupAddressResult.Fail("Address is outside the allowed countries for this store.");
            }

            return AddressLookupAddressResult.Ok(address);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Google Places details timed out ({ExceptionType}).", ex.GetType().Name);
            return AddressLookupAddressResult.Fail("Address lookup request timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Google Places details failed ({ExceptionType}).", ex.GetType().Name);
            return AddressLookupAddressResult.Fail("Address lookup request failed.");
        }
    }

    public override async Task<AddressLookupProviderValidationResult> ValidateConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        string apiKey;
        try
        {
            apiKey = GetRequiredConfigValue(ApiKeyField);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Google Places validation failed due to missing configuration.");
            return AddressLookupProviderValidationResult.Invalid("API key is required.");
        }

        if (!TryValidateAllowedCountries(GetConfigValue(AllowedCountriesField), out _, out var countryError))
        {
            return AddressLookupProviderValidationResult.Invalid(countryError ?? "Invalid Allowed Countries configuration.");
        }

        try
        {
            var payload = new GooglePlacesAutocompleteRequest(
                Input: "1600 Amphitheatre Parkway",
                IncludedRegionCodes: ["us"]);

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/places:autocomplete")
            {
                Content = JsonContent.Create(payload, options: JsonOptions)
            };
            httpRequest.Headers.TryAddWithoutValidation("X-Goog-Api-Key", apiKey);
            httpRequest.Headers.TryAddWithoutValidation("X-Goog-FieldMask", ValidationFieldMask);

            using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string? apiError = null;
                try
                {
                    var envelope = await response.Content.ReadFromJsonAsync<GooglePlacesErrorEnvelope>(
                        JsonOptions, cancellationToken);
                    apiError = envelope?.Error?.Message;
                }
                catch
                {
                    // Ignore malformed error body
                }

                logger.LogWarning("Google Places validation returned HTTP {StatusCode}.", (int)response.StatusCode);
                var message = !string.IsNullOrWhiteSpace(apiError)
                    ? $"Google Places API error (HTTP {(int)response.StatusCode}): {apiError}"
                    : $"Google Places API returned HTTP {(int)response.StatusCode} ({response.StatusCode}).";
                return AddressLookupProviderValidationResult.Invalid(message);
            }

            var countries = ParseAllowedCountries();
            var details = new Dictionary<string, string>
            {
                ["Provider"] = "Google Places API (New)",
                ["Coverage"] = countries is { Count: > 0 } ? string.Join(", ", countries) : "Global (All countries)"
            };
            var language = NormalizeLanguage(GetConfigValue(LanguageField));
            if (!string.IsNullOrEmpty(language))
            {
                details["Language"] = language;
            }

            return AddressLookupProviderValidationResult.Valid(details);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Google Places validation timed out ({ExceptionType}).", ex.GetType().Name);
            return AddressLookupProviderValidationResult.Invalid("Connection to Google Places API timed out.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Google Places validation failed ({ExceptionType}).", ex.GetType().Name);
            return AddressLookupProviderValidationResult.Invalid("Failed to connect to Google Places API.");
        }
    }

    internal static AddressLookupAddress MapToAddress(GooglePlacesDetailsResponse data, string? fallbackCountryCode)
    {
        var components = data.AddressComponents ?? [];

        var streetNumber = FindComponent(components, "street_number")?.LongText?.Trim();
        var route = FindComponent(components, "route")?.LongText?.Trim();
        var subpremise = FindComponent(components, "subpremise")?.LongText?.Trim();
        var premise = FindComponent(components, "premise")?.LongText?.Trim();
        var floor = FindComponent(components, "floor")?.LongText?.Trim();
        var room = FindComponent(components, "room")?.LongText?.Trim();
        var locality = FindComponent(components, "locality")?.LongText?.Trim();
        var postalTown = FindComponent(components, "postal_town")?.LongText?.Trim();
        var sublocality1 = FindComponent(components, "sublocality_level_1")?.LongText?.Trim();
        var sublocality = FindComponent(components, "sublocality")?.LongText?.Trim();
        var adminArea3 = FindComponent(components, "administrative_area_level_3")?.LongText?.Trim();
        var adminArea2 = FindComponent(components, "administrative_area_level_2");
        var adminArea1 = FindComponent(components, "administrative_area_level_1");
        var postalCode = FindComponent(components, "postal_code")?.LongText?.Trim();
        var postalCodeSuffix = FindComponent(components, "postal_code_suffix")?.LongText?.Trim();
        var country = FindComponent(components, "country");

        var countryCode = !string.IsNullOrWhiteSpace(country?.ShortText)
            ? country.ShortText.Trim().ToUpperInvariant()
            : fallbackCountryCode?.Trim().ToUpperInvariant();
        var countryName = country?.LongText?.Trim();

        // Build primary street line preserving local street/number order when formattedAddress puts route first (e.g. EU)
        string? addressOne = null;
        if (!string.IsNullOrWhiteSpace(streetNumber) && !string.IsNullOrWhiteSpace(route))
        {
            var routeFirst = !string.IsNullOrWhiteSpace(data.FormattedAddress) &&
                             data.FormattedAddress.TrimStart().StartsWith(route, StringComparison.OrdinalIgnoreCase);
            addressOne = routeFirst
                ? $"{route} {streetNumber}"
                : $"{streetNumber} {route}";
        }
        else if (!string.IsNullOrWhiteSpace(route))
        {
            addressOne = route;
        }
        else if (!string.IsNullOrWhiteSpace(premise))
        {
            addressOne = premise;
        }
        else if (!string.IsNullOrWhiteSpace(data.FormattedAddress))
        {
            addressOne = data.FormattedAddress.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim();
        }

        // Build secondary address line (apartment/unit/floor/building)
        List<string> secondaryParts = [];
        if (!string.IsNullOrWhiteSpace(subpremise) &&
            !string.Equals(subpremise, addressOne, StringComparison.OrdinalIgnoreCase))
        {
            secondaryParts.Add(subpremise);
        }

        if (!string.IsNullOrWhiteSpace(floor) &&
            !secondaryParts.Contains(floor, StringComparer.OrdinalIgnoreCase))
        {
            secondaryParts.Add(floor);
        }

        if (!string.IsNullOrWhiteSpace(room) &&
            !secondaryParts.Contains(room, StringComparer.OrdinalIgnoreCase))
        {
            secondaryParts.Add(room);
        }

        if (!string.IsNullOrWhiteSpace(premise) &&
            !string.Equals(premise, addressOne, StringComparison.OrdinalIgnoreCase) &&
            !secondaryParts.Contains(premise, StringComparer.OrdinalIgnoreCase))
        {
            secondaryParts.Add(premise);
        }

        var isGb = string.Equals(countryCode, "GB", StringComparison.OrdinalIgnoreCase);
        var townCity = isGb
            ? FirstNonEmpty(postalTown, locality, sublocality1, sublocality, adminArea3, adminArea2?.LongText?.Trim())
            : FirstNonEmpty(locality, postalTown, sublocality1, sublocality, adminArea3, adminArea2?.LongText?.Trim());

        if (isGb &&
            !string.IsNullOrWhiteSpace(locality) &&
            !string.Equals(locality, townCity, StringComparison.OrdinalIgnoreCase) &&
            !secondaryParts.Contains(locality, StringComparer.OrdinalIgnoreCase))
        {
            secondaryParts.Add(locality);
        }

        if (secondaryParts.Count == 0 &&
            !string.IsNullOrWhiteSpace(sublocality1) &&
            !string.Equals(sublocality1, townCity, StringComparison.OrdinalIgnoreCase))
        {
            secondaryParts.Add(sublocality1);
        }

        var addressTwo = secondaryParts.Count > 0 ? string.Join(", ", secondaryParts) : null;

        // Region / County mapping (GB uses adminArea2 for county; US/CA/AU etc. use adminArea1 shortText for RegionCode)
        string? countyState;
        string? regionCode = null;
        if (string.Equals(countryCode, "GB", StringComparison.OrdinalIgnoreCase))
        {
            countyState = FirstNonEmpty(adminArea2?.LongText?.Trim(), adminArea1?.LongText?.Trim());
        }
        else
        {
            countyState = FirstNonEmpty(adminArea1?.LongText?.Trim(), adminArea2?.LongText?.Trim());
            var shortCode = adminArea1?.ShortText?.Trim();
            if (!string.IsNullOrWhiteSpace(shortCode) && shortCode.Length <= 10)
            {
                regionCode = shortCode;
            }
        }

        var fullPostalCode = !string.IsNullOrWhiteSpace(postalCode) && !string.IsNullOrWhiteSpace(postalCodeSuffix)
            ? $"{postalCode}-{postalCodeSuffix}"
            : postalCode;

        // Populate Company for business/establishment predictions when displayName is distinct from the street line
        string? company = null;
        var displayName = data.DisplayName?.Text?.Trim();
        var isPureStreetAddress = data.Types?.Any(t => StreetLevelPlaceTypes.Contains(t)) == true &&
                                  data.Types.All(t => StreetLevelPlaceTypes.Contains(t) ||
                                                      string.Equals(t, "geocode", StringComparison.OrdinalIgnoreCase));
        if (!isPureStreetAddress &&
            !string.IsNullOrWhiteSpace(displayName) &&
            !string.Equals(displayName, addressOne, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(displayName, townCity, StringComparison.OrdinalIgnoreCase))
        {
            company = displayName;
        }

        return new AddressLookupAddress
        {
            Company = company,
            AddressOne = addressOne,
            AddressTwo = addressTwo,
            TownCity = townCity,
            CountyState = countyState,
            RegionCode = regionCode,
            PostalCode = fullPostalCode,
            Country = countryName,
            CountryCode = countryCode
        };
    }

    /// <summary>
    /// Validates and normalizes comma/semicolon/whitespace-separated ISO 3166-1 alpha-2 country codes.
    /// Rejects non-standard aliases such as <c>"UK"</c> with an actionable hint (<c>"GB"</c>).
    /// </summary>
    public static bool TryValidateAllowedCountries(
        string? rawValue,
        out string? normalized,
        out string? errorMessage)
    {
        normalized = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return true;
        }

        var tokens = rawValue.Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return true;
        }

        List<string> validCodes = [];
        List<string> invalidCodes = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawToken in tokens)
        {
            var code = rawToken.Trim().ToUpperInvariant();
            if (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Invalid ISO-2 country code 'UK'. Use 'GB' for United Kingdom (ISO 3166-1 alpha-2).";
                return false;
            }

            if (string.Equals(code, "EL", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Invalid ISO-2 country code 'EL'. Use 'GR' for Greece (ISO 3166-1 alpha-2).";
                return false;
            }

            if (code.Length != 2 || !code.All(char.IsAsciiLetter))
            {
                invalidCodes.Add(rawToken.Trim());
                continue;
            }

            if (seen.Add(code))
            {
                validCodes.Add(code);
            }
        }

        if (invalidCodes.Count > 0)
        {
            errorMessage =
                $"Invalid ISO-2 country code(s): {string.Join(", ", invalidCodes)}. Enter comma-separated 2-letter ISO 3166-1 alpha-2 codes (e.g. GB, US, CA).";
            return false;
        }

        normalized = validCodes.Count > 0 ? string.Join(", ", validCodes) : null;
        return true;
    }

    private IReadOnlyCollection<string>? ParseAllowedCountries()
    {
        var raw = GetConfigValue(AllowedCountriesField);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var codes = raw
            .Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c => c.Length == 2 && c.All(char.IsLetter))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return codes.Length == 0 ? null : codes;
    }

    private List<string>? ResolveIncludedRegionCodes(string? requestCountryCode)
    {
        var allowed = ParseAllowedCountries();

        if (!string.IsNullOrWhiteSpace(requestCountryCode))
        {
            var normalized = requestCountryCode.Trim().ToUpperInvariant();
            if (normalized.Length == 2 && normalized.All(char.IsLetter))
            {
                if (allowed == null || allowed.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    return [normalized.ToLowerInvariant()];
                }

                // Request country is outside configured AllowedCountries — constrain to allowed list (never bypass).
                return allowed.Take(15).Select(c => c.ToLowerInvariant()).ToList();
            }
        }

        if (allowed is { Count: > 0 })
        {
            // Google Places API (New) supports up to 15 includedRegionCodes per request.
            return allowed.Take(15).Select(c => c.ToLowerInvariant()).ToList();
        }

        return null;
    }

    private static string? NormalizeLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 20 ? trimmed : trimmed[..20];
    }

    private static string? NormalizeSessionToken(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        // Google Places API (New) enforces a strict 36-character maximum on sessionToken (UUID v4 length).
        var trimmed = sessionId.Trim();
        return trimmed.Length <= 36 ? trimmed : trimmed[..36];
    }

    private static bool IsValidPlaceId(string placeId)
    {
        if (string.IsNullOrEmpty(placeId) || placeId.Length > 512)
        {
            return false;
        }

        // Strict safe character allowlist matching Google Places IDs (alphanumeric, '-', '_', '+', '=');
        // rejects '.', '..', '/', '\', '?', '#', whitespace, and control characters to prevent URI path normalization issues.
        foreach (var ch in placeId)
        {
            var allowed = (ch is >= 'A' and <= 'Z') ||
                          (ch is >= 'a' and <= 'z') ||
                          (ch is >= '0' and <= '9') ||
                          ch is '-' or '_' or '+' or '=';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    private static GooglePlacesAddressComponent? FindComponent(
        List<GooglePlacesAddressComponent> components,
        string type)
    {
        return components.FirstOrDefault(c =>
            c.Types?.Any(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase)) == true);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
