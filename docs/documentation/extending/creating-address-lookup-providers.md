---
description: Build a custom checkout address autocomplete provider by extending AddressLookupProviderBase.
---

# Creating Custom Address Lookup Providers

Address lookup providers power checkout autocomplete and address resolution. Merchello ships **2 built-in providers** out of the box — **`getaddress`** (UK postcode/address lookup) and **`google-places`** (global autocomplete via Google Places API (New) with optional country restrictions and session-token billing grouping); build a custom provider for Loqate, SmartyStreets, Ideal Postcodes, or regional services. Extend [`AddressLookupProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/AddressLookupProviderBase.cs) (`IAddressLookupProvider`) and override `Metadata`, `GetConfigurationFieldsAsync()`, `GetSuggestionsAsync()`, `GetAddressAsync()`, and optionally `ValidateConfigurationAsync()`. Discovery, `pluginAssemblies`, and DI follow [Extension Manager](extension-manager.md).

## Minimal Skeleton

```csharp
using System.Net.Http.Json;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

public class AcmeAddressProvider(IHttpClientFactory httpClientFactory, ILogger<AcmeAddressProvider> logger)
    : AddressLookupProviderBase
{
    public override AddressLookupProviderMetadata Metadata => new(
        Alias: "acme-address", DisplayName: "Acme Address Lookup", Icon: "icon-map-location",
        Description: "Address autocomplete powered by Acme", RequiresApiCredentials: true,
        SupportedCountries: null, // null, empty, or ["*"] = all countries; or ["US", "CA"]
        SetupInstructions: "Enter your Acme API key to enable address lookup.");

    public override ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken ct = default)
        => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }]);

    public override async Task<AddressLookupSuggestionsResult> GetSuggestionsAsync(AddressLookupSuggestionsRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query)) return AddressLookupSuggestionsResult.Fail("Query is required.");
        try
        {
            var url = $"https://api.acme.com/suggest?q={Uri.EscapeDataString(request.Query)}&key={Uri.EscapeDataString(GetRequiredConfigValue("apiKey"))}"
                + (request.Limit is { } l ? $"&limit={l}" : "") + (!string.IsNullOrEmpty(request.CountryCode) ? $"&country={request.CountryCode}" : "")
                + (!string.IsNullOrEmpty(request.SessionId) ? $"&session={Uri.EscapeDataString(request.SessionId)}" : "");
            using var res = await httpClientFactory.CreateClient().GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) return AddressLookupSuggestionsResult.Fail($"API returned {res.StatusCode}");
            var data = await res.Content.ReadFromJsonAsync<AcmeSuggestResponse>(ct);
            return AddressLookupSuggestionsResult.Ok((data?.Results ?? []).Select(r => new AddressLookupSuggestion(r.PlaceId, r.Label, r.SecondaryText)).ToList());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        { logger.LogWarning(ex, "Address suggestions failed"); return AddressLookupSuggestionsResult.Fail(ex.Message); }
    }

    public override async Task<AddressLookupAddressResult> GetAddressAsync(AddressLookupResolveRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Id)) return AddressLookupAddressResult.Fail("Address id is required.");
        try
        {
            using var res = await httpClientFactory.CreateClient().GetAsync(
                $"https://api.acme.com/resolve/{Uri.EscapeDataString(request.Id)}?key={Uri.EscapeDataString(GetRequiredConfigValue("apiKey"))}", ct);
            if (!res.IsSuccessStatusCode) return AddressLookupAddressResult.Fail($"API returned {res.StatusCode}");
            var d = await res.Content.ReadFromJsonAsync<AcmeAddressResponse>(ct);
            return d is null ? AddressLookupAddressResult.Fail("Invalid response.") : AddressLookupAddressResult.Ok(new AddressLookupAddress
            {
                Company = d.Organization, AddressOne = d.Line1, AddressTwo = d.Line2, TownCity = d.City,
                CountyState = d.State, RegionCode = d.StateCode, PostalCode = d.PostalCode,
                Country = d.CountryName, CountryCode = d.CountryCode ?? request.CountryCode
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        { logger.LogWarning(ex, "Address resolve failed"); return AddressLookupAddressResult.Fail(ex.Message); }
    }

    public override async Task<AddressLookupProviderValidationResult> ValidateConfigurationAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await httpClientFactory.CreateClient().GetAsync(
                $"https://api.acme.com/suggest?q=test&key={Uri.EscapeDataString(GetRequiredConfigValue("apiKey"))}&limit=1", ct);
            return res.IsSuccessStatusCode ? AddressLookupProviderValidationResult.Valid() : AddressLookupProviderValidationResult.Invalid($"API returned {res.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        { return AddressLookupProviderValidationResult.Invalid(ex.Message); }
    }
}
```

## Canonical `AddressLookupAddress` Fields, Helpers & Wiring

Always map external responses to Merchello's canonical fields (`IAddressLookupService` fills `CountryCode` from the request and resolves `Country` via `ILocalityCatalog` when omitted):

| Field | Meaning | Do NOT Use |
| --- | --- | --- |
| `Company` | Organization / company | `organization`, `business` |
| `AddressOne` / `AddressTwo` | Street line 1 / secondary line | `address1`/`line1`/`street`, `address2`/`line2` |
| `TownCity` | City or town | `city`, `locality` |
| `CountyState` / `RegionCode` | State/county/province name & ISO code (`CA`) | `state`/`county`/`province`, `stateCode`/`provinceCode` |
| `PostalCode` | Postal / ZIP code | `zip`, `zipCode` |
| `Country` / `CountryCode` | Full country name & ISO 2-letter code | — |

- **Base helpers** (backed by `Configuration` via `ConfigureAsync`): `GetConfigValue(key)`, `GetRequiredConfigValue(key)`, `GetConfigBool(key, false)`, `GetConfigInt(key, 0)`.
- **Automatic controller wiring (no custom controllers needed):**
  - `AddressLookupProvidersApiController` (`/umbraco/api/v1/address-lookup-providers`): list, active provider & fields, single-active toggle, save settings, `POST /{alias}/test`.
  - `CheckoutApiController` (`/api/merchello/checkout/address-lookup`): `GET /config`, `POST /suggestions` (30/min/IP; min query 3; cap 20, default 6), `POST /resolve` (20/min/IP).
- **Reference:** [GetAddressLookupProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/BuiltIn/GetAddressLookupProvider.cs) · [GooglePlacesAddressLookupProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/BuiltIn/GooglePlacesAddressLookupProvider.cs) · [AddressLookupProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/AddressLookupProviderBase.cs) · [IAddressLookupProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/AddressLookup/Providers/Interfaces/IAddressLookupProvider.cs) · [Extension Manager](extension-manager.md)
