---
description: Configure variant options that generate distinct SKUs versus add-on modifiers with price, cost, weight adjustments, and custom personalization inputs.
---

# Variants, Options, and Add-ons

Merchello's option system handles both **variant generation** (distinct SKUs like `"Red - S"`) and **add-on modifiers** (optional extras like `"Gift Wrap"`), controlled by `ProductOption.IsVariant` (defaults to `true`). Setting `IsVariant = false` creates an add-on via `PriceAdjustment`, `CostAdjustment`, `SkuSuffix`, and `WeightKg`. Digital products reject `IsVariant = true` and allow add-ons only.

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
| --- | --- | --- |
| Generates `Product` SKUs? | Yes (Cartesian product of values) | No |
| Pricing & Inventory | Independent `Price`, `Sku`, and warehouse stock per variant | Modifies base product via `PriceAdjustment`, `CostAdjustment`, `SkuSuffix`, `WeightKg` |
| `IsMultiSelect` / `IsRequired` | Ignored | Controls multi-select (`true` default) and required selection on storefront |
| Allowed on Digital Products | No (rejected by `SaveProductOptions`) | Yes |

## Models & Settings

Sources: [`ProductOption.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductOption.cs), [`ProductOptionValue.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductOptionValue.cs).

- **`ProductOption`:** `Id`, `Name`, `Alias`, `SortOrder`, `OptionTypeAlias` (semantic type), `OptionUiAlias` (UI control), `IsVariant` (`true`), `IsMultiSelect` (`true`, add-ons only), `IsRequired` (add-ons only), `ProductOptionValues`.
- **`ProductOptionValue`:** `Id`, `Name`, `FullName` (e.g., `"Colour: Red"`), `SortOrder`, `HexValue` (for `colour` swatches), `MediaKey` (Umbraco media key for `image` thumbnails), and add-on-only `PriceAdjustment`, `CostAdjustment`, `SkuSuffix`, `WeightKg` (ignored when parent `IsVariant == true`).

**`MerchelloSettings` defaults** (configuring `OptionTypeAliases` or `OptionUiAliases` in `appsettings.json` replaces defaults rather than appending):

- `OptionTypeAliases`: `["colour", "size", "material", "pattern"]` (extend e.g. `"misc"`)
- `OptionUiAliases`: `["dropdown", "colour", "image", "checkbox", "radiobutton"]` (`dropdown` select, `colour` swatches via `HexValue`, `image` thumbnails via `MediaKey`, `checkbox` multi-select, `radiobutton` single-select)
- `MaxProductOptions`: `5` · `MaxOptionValuesPerOption`: `20` (exposed to backoffice UI to guard against exponential variant growth)

## Variant Generation & View Rendering

`IProductService.SaveProductOptions()` computes the Cartesian product of all `IsVariant = true` options (ordered by `SortOrder`, then `Id` — e.g., 3 Colours × 4 Sizes = 12 `Product` variants), assigning each variant a comma-separated `VariantOptionsKey` of option value GUIDs, `" - "`-joined `Name` (`"Red - S"`), and slugified `Url` (`"red-s"`).

**Changing options keeps your variants.** Existing variants keep their ID, SKU, GTIN, price, stock, images and other settings:

- **Add a value** (a new size): only the missing variants are created. **Remove a value:** only the variants with that value are deleted.
- **Rename a value:** its variants get the new name. A name that you typed yourself, the SKU and the URL stay.
- **Add an option:** each existing variant becomes the variant with the first value of the new option. The other combinations are created beside it.
- **Remove an option:** several variants become the same. The default variant stays, or else the first by name. The others are deleted, together with their stock.
- **New variants** take price, cost, availability and stock settings from the variant they come from. They start with no stock and get a SKU and URL of their own.

The Backoffice tells you how many variants stay, are added and are removed before it saves.

`MerchelloProductViewModel` exposes `VariantOptions` (`IsVariant == true`) and `AddOnOptions` (`IsVariant == false`). Serialize both to JSON (reference: [Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml), resolving `MediaKey` via `MediaCache.GetById(v.MediaKey.Value)?.GetCropUrl(width: 900)`). To pre-select the active variant from `SelectedVariant.VariantOptionsKey` (e.g. on `/mesh-office-chair/blue-large` vs default `/mesh-office-chair`):

```csharp
var selectedOptions = new Dictionary<string, string>();
var selectedIds = (viewModel.SelectedVariant.VariantOptionsKey ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToHashSet(StringComparer.OrdinalIgnoreCase);
foreach (var option in viewModel.VariantOptions)
{
    var match = option.ProductOptionValues.FirstOrDefault(v => selectedIds.Contains(v.Id.ToString()));
    if (match != null) selectedOptions[option.Alias ?? option.Id.ToString()] = match.Id.ToString();
}
```

## Custom Personalization Inputs & File Uploads

Non-variant options (`IsVariant = false`) also support freeform shopper inputs configured via `OptionInputType`:

| `OptionInputType` | Integer | Input Behavior |
| --- | ---: | --- |
| `Select` | `0` | Standard selectable `ProductOptionValue` choices |
| `Text` / `TextArea` | `10` / `20` | Single-line / multi-line text (`MaxLength`, optional `ValidationRegex`) |
| `Date` / `Number` | `30` / `40` | Date picker / numeric input |
| `FileUpload` | `50` | Customer upload (`AllowedFileExtensions`, `MaxFileSizeBytes`) |

- **Distinct Line Items (`CustomPropertiesHash`):** Adding the same SKU with different custom inputs keeps separate basket line items rather than merging quantities.
- **Secure File Storage (`ICustomLineItemFileService`):** Enforces allowlisted extensions (`.png`, `.jpg`, `.jpeg`, `.webp`, `.pdf`, `.txt`), byte caps (5 MB default / 25 MB hard cap), magic-byte MIME validation, and opaque tokens stored outside `wwwroot` in `App_Data/Merchello/CustomUploads`. `CustomUploadCleanupJob` purges unreferenced uploads automatically.

### Uploading a File & Attaching `customProperties` from the Storefront

Upload the customer's file first to `POST /api/merchello/storefront/custom-uploads` (rate-limited at 10/min and 50/hr per IP, max 25 MiB), then pass the returned `opaqueToken` inside `customProperties` when calling `POST /api/merchello/storefront/basket/add`:

```javascript
// 1. Upload customer artwork file for a FileUpload option
const formData = new FormData();
formData.append("file", fileInput.files[0]);

const uploadRes = await fetch(
    `/api/merchello/storefront/custom-uploads?productId=${variantId}&optionId=${fileOptionId}`,
    { method: "POST", body: formData }
);
const upload = await uploadRes.json(); // { success, opaqueToken, originalFileName, verifiedContentType, sizeBytes }

// 2. Add variant to basket with engraving text + uploaded file token
const storeKey = document.querySelector('meta[name="merchello-store"]')?.content;
const headers = { "Content-Type": "application/json", ...(storeKey ? { "X-Merchello-Store": storeKey } : {}) };

await fetch("/api/merchello/storefront/basket/add", {
    method: "POST",
    headers,
    body: JSON.stringify({
        productId: variantId,
        quantity: 1,
        addons: [],
        customProperties: {
            "Engraving Text": "Happy Birthday!",
            "Logo Artwork": upload.opaqueToken
        }
    })
});
window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
```

**Design tips:** Use variant options for attributes needing separate SKU, price, or inventory (2–3 options × 5–10 values typical); use add-ons for cross-variant extras (gift wrap, engraving, warranty); prefer `colour` swatches or `image` thumbnails over dropdowns for visual attributes.

## Next Steps

- [Products Overview](./products-overview.md) · [Building Product Views](./product-views.md) · [Product Page Routing](./product-routing.md)
