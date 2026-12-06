---
description: Configure product package weights, box dimensions, variant overrides, multi-box items, add-on weights, and customs HS codes for shipping rates.
---

# Package Configuration

Package configuration defines the physical box weights and dimensions used by **flat-rate weight tiers** and all five built-in **dynamic carrier providers** (**FedEx**, **UPS**, **DHL Express**, **EasyPost**, and **Shipmondo**).

## ProductPackage Properties

Configure packages in the backoffice under **Merchello > Products > [Product]** (root defaults or per-variant overrides). Each [`ProductPackage`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductPackage.cs) entry is stored in metric units (Merchello converts automatically for imperial APIs like EasyPost):

| Property | Type | Unit | Notes |
| -------- | ---- | ---- | ----- |
| `Weight` | `decimal` | Kilograms (`kg`) | Required for weight tiers and accurate carrier quotes |
| `LengthCm` | `decimal?` | Centimetres (`cm`) | Optional for flat-rate; strongly recommended for live carrier dimensional weight |
| `WidthCm` | `decimal?` | Centimetres (`cm`) | Optional for flat-rate; strongly recommended for live carrier dimensional weight |
| `HeightCm` | `decimal?` | Centimetres (`cm`) | Optional for flat-rate; strongly recommended for live carrier dimensional weight |

!!! note "How built-in dynamic carriers handle units and missing packages"
    Always configure accurate weights and dimensions when using live carrier rates to avoid under-quoting dimensional weight:

    - **Missing package fallback (all 5 providers):** If a shipping group has no packages or positive weights configured, FedEx, UPS, DHL Express, EasyPost, and Shipmondo each fall back to a single `0.5 kg` package.
    - **FedEx & UPS:** Send weights in `kg` and round package dimensions up (`Math.Ceiling`) to whole centimetres (`cm`).
    - **DHL Express:** Sends weights in `kg` (minimum `0.1 kg`) and dimensions in `cm`; packages without dimensions default to `10 × 10 × 10 cm`.
    - **EasyPost:** Automatically converts `kg` to ounces (`oz`, minimum `0.1 oz`) and `cm` to inches (`in`).
    - **Shipmondo:** Automatically converts `kg` to integer grams (`g`, rounded up) and rounds dimensions up (`Math.Ceiling`) to whole centimetres (`cm`).

## Root vs Variant Inheritance

Packaging uses two-level inheritance:

- **`ProductRoot.DefaultPackageConfigurations`** — default boxes shared by all variants.
- **`Product.PackageConfigurations`** — variant-level override. When non-empty, it **completely replaces** the root defaults; when empty, the variant inherits from `ProductRoot`.

```csharp
var packages = product.PackageConfigurations.Count > 0
    ? product.PackageConfigurations
    : product.ProductRoot?.DefaultPackageConfigurations ?? [];
```

Use root defaults for standard sizing and override on individual variants only when packaging differs (for example, a small item in a padded mailer versus an extra-large item in a rigid carton).

## Multi-Box Products & Add-on Weight

- **Multiple packages per unit:** Add multiple `ProductPackage` entries for items that ship in separate boxes (such as a furniture frame + tabletop). Merchello emits one `ShipmentPackage` per box per unit (e.g., quantity `3` × `2` boxes = `6` packages sent to the carrier API).
- **Add-on weight merging:** Dependent add-on line items (matched via `ExtendedData["ParentLineItemId"]`, falling back to `DependantLineItemSku` for legacy data) contribute their `ExtendedData["WeightKg"]` value into the **first package** of each parent unit rather than creating synthetic extra boxes. If the parent has no packages configured, a single `ShipmentPackage(addonWeightPerUnit)` is created.
- **Flat-rate weight tiers:** After order grouping, `DefaultOrderGroupingStrategy` sums the weight of all packages in each group and recalculates flat-rate costs so weight tiers apply to the combined group weight.

## International Customs (HS Codes)

Store Harmonized System tariff codes at the variant level on **`Product.HsCode`** (since variants can differ in material or composition). Carrier integrations and fulfilment product sync consume `HsCode` for international customs documentation.

## Next Steps

- [Dynamic Shipping Providers](dynamic-shipping-providers.md) — FedEx, UPS, DHL Express, EasyPost, and Shipmondo setup
- [Flat Rate Shipping](flat-rate-shipping.md) — weight-tier surcharge rules
- [Shipping Overview](shipping-overview.md) — warehouse allocation and checkout flow
- [Products Overview](../products/products-overview.md) — product roots, variants, and add-ons
