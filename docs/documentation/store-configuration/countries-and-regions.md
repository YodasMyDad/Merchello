---
description: Query Merchello's built-in ISO country and subdivision catalog for checkout addresses, warehouse regions, shipping rates, and tax lookups.
---

# Countries, Regions, and Locality

Merchello provides a built-in locality catalog for checkout addresses, warehouse service regions, shipping rates, and tax lookups.

## Locality Data Source

Static subdivision data in [LocalityData.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Data/LocalityData.cs) is generated from [country-region-data](https://github.com/country-regions/country-region-data):

- **Countries:** built lazily from .NET `CultureInfo` (`RegionInfo`) plus 3 Crown Dependencies in `LocalityData.AdditionalCountries`:

| Code | Name |
| --- | --- |
| `GG` | Guernsey |
| `IM` | Isle of Man |
| `JE` | Jersey |

- **Subdivisions:** ISO 3166-2 suffix codes (e.g. `"CA"`, not `"US-CA"`) for 29 countries (`AE`, `AR`, `AU`, `BR`, `CA`, `CN`, `CO`, `EG`, `ES`, `GT`, `HK`, `ID`, `IE`, `IN`, `IT`, `JP`, `KR`, `MX`, `MY`, `NG`, `NZ`, `PA`, `PE`, `PT`, `RO`, `RU`, `TH`, `US`, `ZA`). Countries without defined subdivisions return an empty collection.

## Models

| Type | Kind | Key Properties |
| --- | --- | --- |
| [Address](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Models/Address.cs) | EF Core `[Owned]` | `Name`, `Company`, `AddressOne`, `AddressTwo`, `TownCity`, `CountyState`, `PostalCode`, `Country`, `CountryCode`, `Email`, `Phone` |
| [Country](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Models/Country.cs) | EF Core `[Owned]` | `Name`, `CountryCode` (ISO 3166-1 alpha-2), `List<CountyState> CountyStates` |
| [CountyState](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Models/CountyState.cs) | EF Core `[Owned]` | `Name`, `RegionCode` (ISO 3166-2 suffix) |
| [CountryInfo](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Models/CountryInfo.cs) | `record` | `CountryInfo(string Code, string Name)` |
| [SubdivisionInfo](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Models/SubdivisionInfo.cs) | `record` | `SubdivisionInfo(string CountryCode, string RegionCode, string Name)` |

> **Canonical address property names:** Across C# DTOs ([AddressDto.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Dtos/AddressDto.cs)) and TypeScript/JSON payloads, Merchello always uses `AddressOne` (not `address1`), `TownCity` (not `city`), `CountyState` (not `state`), and `RegionCode` (not `stateCode`).

## Querying `ILocalityCatalog`

[ILocalityCatalog](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Locality/Services/Interfaces/ILocalityCatalog.cs) (implemented by `DefaultLocalityCatalog`) provides unfiltered ISO country and subdivision lookups:

```csharp
var countries = await localityCatalog.GetCountriesAsync(ct);             // Sorted IReadOnlyCollection<CountryInfo>
var usRegions = await localityCatalog.GetRegionsAsync("US", ct);         // ("US", "CA", "California"), ...
var caRegions = await localityCatalog.GetRegionsAsync("CA", ct);         // ("CA", "ON", "Ontario"), ...
var countryName = await localityCatalog.TryGetCountryNameAsync("GB", ct);      // "United Kingdom"
var regionName = await localityCatalog.TryGetRegionNameAsync("US", "CA", ct);  // "California"
```

- Use `GetStoreCountriesAsync()` for backoffice configuration dropdowns (returns all countries).
- For storefront shipping destination dropdowns limited to countries your warehouses actually serve, use `ILocationsService.GetAvailableCountriesAsync()`.

## Caching

- **Countries:** constructed once lazily in an in-memory dictionary.
- **Regions:** cached via `ICacheService` for **24 hours** under key `merchello:locality:regions:{countryCode}` (`Constants.CacheKeys.LocalityRegionsPrefix`) with cache tag `merchello:locality:` (`Constants.CacheTags.Locality`).

## Where Locality Data Is Used

- **Checkout & entity addresses:** billing/shipping addresses, warehouse origins, and supplier addresses all use the owned `Address` type.
- **Warehouse service regions:** `WarehouseServiceRegion` matches `CountryCode` (ISO alpha-2 or `"*"`), optional `RegionCode` (ISO 3166-2 suffix or custom code), and `IsExcluded` (see [Warehouses](./warehouses.md)).
- **Tax rates:** `ITaxService.GetApplicableRateAsync()` resolves rates by `State → Country → TaxGroup default`.
- **Flat-rate shipping:** `IShippingCostResolver` resolves costs by `State → Country → Universal (*) → FixedCost`.

## Next Steps

- [Warehouses](./warehouses.md) — configuring warehouse service regions
- [Store Settings](./store-settings.md) — setting `DefaultShippingCountry`
- [Suppliers](./suppliers.md) — supplier and vendor management
