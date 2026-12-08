---
description: Configure variant options that generate distinct SKUs versus add-on modifiers with price, cost, and weight adjustments.
---

# Variants, Options, and Add-ons

Merchello's option system handles both **variant generation** (distinct SKUs like `"Red - S"`) and **add-on modifiers** (optional extras like `"Gift Wrap"`), controlled by `ProductOption.IsVariant`.

> **Invariant:** `ProductOption.IsVariant` defaults to `true`. Setting `IsVariant = false` creates an add-on applied to any variant via `PriceAdjustment`, `CostAdjustment`, `SkuSuffix`, and `WeightKg`. Digital products cannot use variant options (`IsVariant = true`), only add-ons.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products/.../variants</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Backoffice Product Variants Matrix](../assets/screenshots/backoffice-product-variants.png){ loading=lazy }

<figcaption><strong>Backoffice Variant Matrix:</strong> Auto-generated Color &times; Size SKUs with default selection, per-SKU prices, stock badges, and batch updates.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/classic-cotton-tee</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Storefront Variant Selector](../assets/screenshots/storefront-product-detail.png){ loading=lazy }

<figcaption><strong>Storefront Experience:</strong> Option selectors resolve matching variants, SKU codes, tax-inclusive prices, and live warehouse stock.</figcaption>
</figure>
</div>

## Variant Options vs Add-on Options

| Aspect | Variant Option (`IsVariant = true`) | Add-on Option (`IsVariant = false`) |
|--------|-------------------------------------|-------------------------------------|
| Generates `Product` SKUs? | Yes (Cartesian product of values) | No |
| Pricing & Inventory | Independent `Price`, `Sku`, and warehouse stock per variant | Modifies base product via `PriceAdjustment`, `CostAdjustment`, `SkuSuffix`, `WeightKg` |
| `IsMultiSelect` / `IsRequired` | Ignored | Controls multi-select and required selection on storefront |
| Allowed on Digital Products | No (rejected by `SaveProductOptions`) | Yes |

## Models

Source: [ProductOption.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductOption.cs) and [ProductOptionValue.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductOptionValue.cs).

```csharp
public class ProductOption
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Name { get; set; }                 // "Colour", "Size", "Gift Wrap"
    public string? Alias { get; set; }                // "colour", "size", "gift-wrap"
    public int SortOrder { get; set; }
    public string? OptionTypeAlias { get; set; }      // Semantic type: "colour", "size", ...
    public string? OptionUiAlias { get; set; }        // UI control: "dropdown", "colour", ...
    public bool IsVariant { get; set; } = true;       // true = variants, false = add-on
    public bool IsMultiSelect { get; set; } = true;   // Add-ons only
    public bool IsRequired { get; set; }              // Add-ons only
    public List<ProductOptionValue> ProductOptionValues { get; set; } = [];
}

public class ProductOptionValue
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Name { get; set; }                 // "Red", "Large", "Gift Wrap"
    public string? FullName { get; set; }             // "Colour: Red"
    public int SortOrder { get; set; }
    public string? HexValue { get; set; }             // "#FF0000" (colour UI)
    public Guid? MediaKey { get; set; }               // Umbraco media key (image UI)

    // Add-on only (ignored when parent IsVariant == true)
    public decimal PriceAdjustment { get; set; }
    public decimal CostAdjustment { get; set; }
    public string? SkuSuffix { get; set; }
    public decimal? WeightKg { get; set; }
}
```

### Option Type vs Option UI

- **`OptionTypeAlias`:** semantic attribute metadata. `MerchelloSettings` defaults to `["colour", "size", "material", "pattern"]` (customizable in `appsettings.json`; configuring `OptionTypeAliases` or `OptionUiAliases` cleanly replaces the C# default array rather than appending to it).
- **`OptionUiAlias`** (storefront rendering mode):

| UI Alias | Display |
|----------|---------|
| `dropdown` | Standard select dropdown |
| `colour` | Colour swatches using `HexValue` |
| `image` | Thumbnails using `MediaKey` |
| `checkbox` | Multi-select checkboxes |
| `radiobutton` | Single-select radio buttons |

```json
{
  "Merchello": {
    "OptionTypeAliases": ["colour", "size", "material", "pattern", "misc"],
    "OptionUiAliases": ["dropdown", "colour", "image", "checkbox", "radiobutton"],
    "MaxProductOptions": 5,
    "MaxOptionValuesPerOption": 20
  }
}
```

## Variant Generation and Limits

Saving options via `IProductService.SaveProductOptions()` computes the Cartesian product of all `IsVariant = true` options (ordered by `SortOrder`, then `Id`):

- Example: Colour (Red, Blue, Green) x Size (S, M, L, XL) produces 12 `Product` variants.
- Each variant gets a comma-separated `VariantOptionsKey` of its option value GUIDs, an auto-generated `Name` formatted with `" - "` (e.g., `"Red - S"`), and a slugified `Url` (e.g., `"red-s"`).
- Adding or removing values on existing options updates variants surgically (preserving surviving variants); adding or removing entire variant options regenerates the variant set.
- `MaxProductOptions` (default `5`) and `MaxOptionValuesPerOption` (default `20`) are exposed to the backoffice UI via settings to guard against exponential variant growth.

## Rendering Options in Views

`MerchelloProductViewModel` separates options into two read-only lists:

```csharp
viewModel.VariantOptions // ProductOptions where IsVariant == true
viewModel.AddOnOptions   // ProductOptions where IsVariant == false
```

The starter site's [Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml) serializes both lists to JSON for client-side selection ([variantOptions](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L127)):

```csharp
variantOptions = viewModel.VariantOptions
    .OrderBy(o => o.SortOrder)
    .Select(o => new
    {
        id = o.Id.ToString(),
        name = o.Name,
        alias = o.Alias ?? o.Id.ToString(),
        uiType = o.OptionUiAlias ?? "dropdown",
        values = o.ProductOptionValues.Select(v => new
        {
            id = v.Id.ToString(),
            name = v.Name,
            hexValue = v.HexValue,
            mediaUrl = v.MediaKey.HasValue
                ? MediaCache.GetById(v.MediaKey.Value)?.GetCropUrl(width: 800)
                : null
        }).ToList()
    }).ToList(),

addonOptions = viewModel.AddOnOptions
    .OrderBy(o => o.SortOrder)
    .Select(o => new
    {
        id = o.Id.ToString(),
        name = o.Name,
        uiType = o.OptionUiAlias ?? "checkbox",
        isMultiSelect = o.IsMultiSelect,
        isRequired = o.IsRequired,
        values = o.ProductOptionValues.Select(v => new
        {
            id = v.Id.ToString(),
            name = v.Name,
            priceAdjustment = v.PriceAdjustment
        }).ToList()
    }).ToList()
```

### Pre-Selecting the Active Variant

On load, `/mesh-office-chair` selects the default variant and `/mesh-office-chair/blue-large` matches `Product.Url`. Parse `SelectedVariant.VariantOptionsKey` to initialize selected option values ([Default.cshtml#L51](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L51)):

```csharp
var selectedOptions = new Dictionary<string, string>();
if (!string.IsNullOrEmpty(viewModel.SelectedVariant.VariantOptionsKey))
{
    var selectedValueIds = viewModel.SelectedVariant.VariantOptionsKey
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    foreach (var option in viewModel.VariantOptions)
    {
        var match = option.ProductOptionValues
            .FirstOrDefault(v => selectedValueIds.Contains(v.Id.ToString()));
        if (match != null)
        {
            selectedOptions[option.Alias ?? option.Id.ToString()] = match.Id.ToString();
        }
    }
}
```

## Custom Personalization Inputs &amp; File Uploads

Non-variant options (`IsVariant = false`) also support freeform shopper inputs configured in the Backoffice Option Editor via `OptionInputType`:

| `OptionInputType` | Integer | Input Behavior |
| --- | ---: | --- |
| `PredefinedValues` | `0` | Standard selectable `ProductOptionValue` choices |
| `Text` | `10` | Single-line text input (`MaxLength`, optional `ValidationRegex`) |
| `TextArea` | `20` | Multi-line text input (`MaxLength`, optional `ValidationRegex`) |
| `Date` | `30` | Date picker value |
| `Number` | `40` | Numeric input |
| `FileUpload` | `50` | Customer file upload (`AllowedFileExtensions`, `MaxFileSizeBytes`) |

- **Distinct Line Items (`CustomPropertiesHash`):** Adding the same SKU twice with different custom inputs keeps them as separate basket line items rather than merging quantities.
- **Secure File Storage (`ICustomLineItemFileService`):** Uploads enforce allowlisted extensions (`.png`, `.jpg`, `.jpeg`, `.webp`, `.pdf`, `.txt`), strict byte ceilings (5 MB default / 25 MB hard cap), magic-byte MIME validation, and randomized opaque tokens stored outside `wwwroot` under `App_Data/Merchello/CustomUploads`. Unreferenced uploads are purged automatically by `CustomUploadCleanupJob`.

## Design Guidelines

- Use **variant options** for attributes needing separate SKU, price, or inventory (colour, size, material).
- Use **add-on options** for modifiers that apply across variants (gift wrap, engraving, warranty).
- Keep variant option matrices small (typically 2–3 options with 5–10 values each).
- Use `colour` swatches or `image` thumbnails instead of dropdowns for visual attributes.

## Next Steps

- [Products Overview](./products-overview.md) -- product root and variant data model
- [Building Product Views](./product-views.md) -- rendering prices, images, and availability
- [Product Page Routing](./product-routing.md) -- variant URL resolution
