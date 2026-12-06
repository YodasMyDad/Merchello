# Package Configuration

Package configuration defines physical box weights and dimensions used by flat-rate weight tiers and dynamic carrier APIs (FedEx, UPS).

## ProductPackage Properties

Each product defines one or more [`ProductPackage`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductPackage.cs) entries (no automatic unit conversion is performed):

| Property | Type | Unit | Notes |
| -------- | ---- | ---- | ----- |
| `Weight` | `decimal` | Kilograms (`kg`) | Required for weight tiers and carrier quotes |
| `LengthCm` | `decimal?` | Centimetres (`cm`) | Optional for flat-rate; required for accurate carrier dimensional weight |
| `WidthCm` | `decimal?` | Centimetres (`cm`) | Optional for flat-rate; required for accurate carrier dimensional weight |
| `HeightCm` | `decimal?` | Centimetres (`cm`) | Optional for flat-rate; required for accurate carrier dimensional weight |

!!! note "Carrier API behavior"
    FedEx and UPS round package dimensions up (`Math.Ceiling`) to whole centimetres. If no packages or positive weights are configured on a request, both built-in providers fall back to a single `0.5 kg` package without dimensions — always set weights and dimensions when using live carrier rates.

## Root vs Variant Inheritance

Packaging uses two-level inheritance:

- **`ProductRoot.DefaultPackageConfigurations`** — default boxes shared by all variants.
- **`Product.PackageConfigurations`** — variant-level override. When non-empty, it **completely replaces** the root defaults; when empty, the variant inherits from `ProductRoot`.

```csharp
var packages = product.PackageConfigurations.Count > 0
    ? product.PackageConfigurations
    : product.ProductRoot?.DefaultPackageConfigurations ?? [];
```

Use root defaults for standard sizing and override on individual variants only when packaging differs (e.g., a small item in a padded envelope vs an extra-large item in a box).

## Multi-Box Products & Add-on Weight

- **Multiple packages per unit:** Add multiple `ProductPackage` entries for items that ship in separate boxes. Merchello emits one `ShipmentPackage` per box per unit (e.g., quantity `3` × `2` boxes = `6` packages sent to the carrier API).
- **Add-on weight merging:** Dependent add-on line items (matched via `ExtendedData["ParentLineItemId"]`, falling back to `DependantLineItemSku` for legacy data) contribute their `ExtendedData["WeightKg"]` value into the **first package** of each parent unit rather than creating synthetic extra boxes. If the parent has no packages configured, a single `ShipmentPackage(addonWeightPerUnit)` is created.
- **Flat-rate weight tiers:** After order grouping, `DefaultOrderGroupingStrategy` sums the weight of all packages in each group and recalculates flat-rate costs so weight tiers apply to the combined group weight.

## International Customs (HS Codes)

Store Harmonized System tariff codes at the variant level on **`Product.HsCode`** (since variants can differ in material or composition). Carrier integrations and fulfilment product sync consume `HsCode` for international customs documentation.

## Related Topics

- [Shipping Overview](shipping-overview.md)
- [Flat Rate Shipping](flat-rate-shipping.md)
- [Dynamic Shipping Providers](dynamic-shipping-providers.md)
- [Products Overview](../products/products-overview.md)
