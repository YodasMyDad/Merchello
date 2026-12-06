---
description: Build a custom checkout address autocomplete provider by extending AddressLookupProviderBase.
---

# Creating Custom Address Lookup Providers

Address lookup providers power checkout address autocomplete and resolution. Merchello ships with a built-in getAddress.io provider (`getaddress`) for UK addresses; implement a custom provider to integrate Google Places, Loqate, SmartyStreets, or regional APIs.

## Implementation Steps

Extend `AddressLookupProviderBase` (implements `IAddressLookupProvider`) and override:

1. `Metadata` — unique immutable `Alias`, display details, `RequiresApiCredentials`, optional `SupportedCountries` (`null`, empty, or `["*"]` = all countries), `SetupInstructions`, and optional `IconSvg`.
2. `GetConfigurationFieldsAsync()` — admin UI settings fields (e.g., API keys).
3. `GetSuggestionsAsync()` — autocomplete lookup as the customer types (`Query`, `CountryCode`, `Limit`, optional `SessionId`).
4. `GetAddressAsync()` — resolves a selected suggestion (`Id`, `CountryCode`, optional `SessionId`) into a normalized `AddressLookupAddress`.
5. `ValidateConfigurationAsync()` *(optional)* — tests saved credentials from the backoffice.

## Full Example

```csharp
using System.Net.Http.Json;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

public class AcmeAddressProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<AcmeAddressProvider> logger) : AddressLookupProviderBase
{
    private readonly HttpClient _httpClient = httpClientFactory.CreateClient();

    public override AddressLookupProviderMetadata Metadata => new(
        Alias: "acme-address",
        DisplayName: "Acme Address Lookup",
        Icon: "icon-map-location",
        Description: "Address autocomplete powered by Acme",
        RequiresApiCredentials: true,
        SupportedCountries: null, // null, empty, or ["*"] = all countries; or ["US", "CA"]
        SetupInstructions: "Enter your Acme API key to enable address lookup.");

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new ProviderConfigurationField
            {
                Key = "apiKey",
                Label = "API Key",
                FieldType = ConfigurationFieldType.Password,
                IsRequired = true,
                IsSensitive = true,
                Placeholder = "your-api-key"
            }
        ]);

    public override async Task<AddressLookupSuggestionsResult> GetSuggestionsAsync(
        AddressLookupSuggestionsRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
            return AddressLookupSuggestionsResult.Fail("Query is required.");

        try
        {
            var apiKey = GetRequiredConfigValue("apiKey");
            var url = $"https://api.acme.com/suggest?q={Uri.EscapeDataString(request.Query)}&key={Uri.EscapeDataString(apiKey)}";
            if (request.Limit.HasValue) url += $"&limit={request.Limit.Value}";
            if (!string.IsNullOrEmpty(request.CountryCode)) url += $"&country={request.CountryCode}";
            if (!string.IsNullOrEmpty(request.SessionId)) url += $"&session={Uri.EscapeDataString(request.SessionId)}";

            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return AddressLookupSuggestionsResult.Fail($"API returned {response.StatusCode}");

            var data = await response.Content.ReadFromJsonAsync<AcmeSuggestResponse>(cancellationToken: cancellationToken);
            var suggestions = (data?.Results ?? [])
                .Select(r => new AddressLookupSuggestion(id: r.PlaceId, label: r.Label, description: r.SecondaryText))
                .ToList();

            return AddressLookupSuggestionsResult.Ok(suggestions);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Address suggestions failed for query {Query}", request.Query);
            return AddressLookupSuggestionsResult.Fail(ex.Message);
        }
    }

    public override async Task<AddressLookupAddressResult> GetAddressAsync(
        AddressLookupResolveRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Id))
            return AddressLookupAddressResult.Fail("Address id is required.");

        try
        {
            var apiKey = GetRequiredConfigValue("apiKey");
            var url = $"https://api.acme.com/resolve/{Uri.EscapeDataString(request.Id)}?key={Uri.EscapeDataString(apiKey)}";

            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return AddressLookupAddressResult.Fail($"API returned {response.StatusCode}");

            var data = await response.Content.ReadFromJsonAsync<AcmeAddressResponse>(cancellationToken: cancellationToken);
            if (data == null)
                return AddressLookupAddressResult.Fail("Invalid response from provider.");

            return AddressLookupAddressResult.Ok(new AddressLookupAddress
            {
                Company = data.Organization,
                AddressOne = data.Line1,
                AddressTwo = data.Line2,
                TownCity = data.City,
                CountyState = data.State,
                RegionCode = data.StateCode,
                PostalCode = data.PostalCode,
                Country = data.CountryName,
                CountryCode = data.CountryCode ?? request.CountryCode
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Address resolve failed for id {Id}", request.Id);
            return AddressLookupAddressResult.Fail(ex.Message);
        }
    }

    public override async Task<AddressLookupProviderValidationResult> ValidateConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var apiKey = GetRequiredConfigValue("apiKey");
            var response = await _httpClient.GetAsync(
                $"https://api.acme.com/suggest?q=test&key={Uri.EscapeDataString(apiKey)}&limit=1",
                cancellationToken);

            return response.IsSuccessStatusCode
                ? AddressLookupProviderValidationResult.Valid()
                : AddressLookupProviderValidationResult.Invalid($"API returned {response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return AddressLookupProviderValidationResult.Invalid(ex.Message);
        }
    }
}
```

## Canonical `AddressLookupAddress` Fields

Map external API responses to Merchello's canonical field names to avoid backend/frontend contract mismatches (`IAddressLookupService` fills `CountryCode` from the request and resolves `Country` via `ILocalityCatalog` when omitted):

| Field | Meaning | Do NOT Use |
|---|---|---|
| `Company` | Organization / company name | `organization`, `business` |
| `AddressOne` | Street address line 1 | `address1`, `line1`, `street` |
| `AddressTwo` | Apt, suite, secondary lines | `address2`, `line2` |
| `TownCity` | City or town | `city`, `locality` |
| `CountyState` | State, county, or province name | `state`, `county`, `province` |
| `RegionCode` | ISO region/state code (e.g., `CA`) | `stateCode`, `provinceCode` |
| `PostalCode` | Postal / ZIP code | `zip`, `zipCode` |
| `Country` | Full country name | — |
| `CountryCode` | ISO 2-letter country code | — |

## Base Class Helpers

`AddressLookupProviderBase` exposes typed configuration readers backed by `Configuration` (set via `ConfigureAsync`):

| Helper | Behavior |
|---|---|
| `GetConfigValue(key)` | Returns `string?` (`null` if missing) |
| `GetRequiredConfigValue(key)` | Returns `string`; throws `InvalidOperationException` if null/whitespace |
| `GetConfigBool(key, defaultValue = false)` | Parses `bool` with fallback |
| `GetConfigInt(key, defaultValue = 0)` | Parses `int` with fallback |

## API Endpoints & Runtime Behavior

You do not need to add controllers; Merchello wires your provider into two controllers automatically:

| Controller | Route Base | Responsibility |
|---|---|---|
| `AddressLookupProvidersApiController` | `/umbraco/api/v1/address-lookup-providers` | Backoffice management: list providers, fetch active provider & fields, activate/deactivate (only one provider active at a time), save settings, and test credentials (`POST /{alias}/test`). |
| `CheckoutApiController` | `/api/merchello/checkout/address-lookup` | Storefront endpoints (`GET /config`, `POST /suggestions`, `POST /resolve`) routed through `IAddressLookupService`. Rate-limited per IP (30 suggestions/min, 20 resolves/min); enforces minimum query length of 3 and caps suggestions at 20 (default 6). |

> **Warning:** Use **constructor injection only**. `ExtensionManager` activates providers via `ActivatorUtilities.CreateInstance`; setter injection and post-construction hooks are not supported. See [Extension Manager](extension-manager.md).

## Reference

- Built-in provider: [GetAddressLookupProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/BuiltIn/GetAddressLookupProvider.cs) (UK getAddress.io)
- Base class & interface: [AddressLookupProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/AddressLookupProviderBase.cs), [IAddressLookupProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/Interfaces/IAddressLookupProvider.cs)
