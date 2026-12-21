---
description: Attach Umbraco Element Types to Merchello products to render Rich Text, Block List, Media Picker, and custom Umbraco properties with full value converter support.
---

# Element Type Properties

Attach any Umbraco **Element Type** to a `ProductRoot` to give editors Rich Text, Block Lists, Media Pickers, Multi URL Pickers, tags, or any custom Umbraco property editor, without creating custom database tables. Values serialize inline as JSON on `ProductRoot.ElementPropertyData` and flow through Umbraco's standard value conversion pipeline when rendered.

## Setup Workflow

1. **Create an Element Type:** In the Umbraco backoffice (**Settings → Document Types**), create a document type, enable **Is an Element Type**, add your properties, and save.
2. **Assign it to a Product:** Open the product in **Merchello → Catalog & Marketing → Products** and select the Element Type (`ProductRoot.ElementTypeAlias`). Its tabs and property editors render inline on the product workspace, persisting raw values as JSON in `ProductRoot.ElementPropertyData`.
3. **Read typed values in Razor views:** Call `Model.Content.Value<T>()` just like any Umbraco template, or iterate `Model.Properties`:

```html
@model MerchelloProductViewModel
@using Umbraco.Cms.Core.Strings
@using Umbraco.Cms.Core.Models

@{
    var description = Model.Content.Value<IHtmlEncodedString>("productDescription");
    var warranty = Model.Content.Value<string>("warranty");
    var links = Model.Content.Value<IEnumerable<Link>>("relatedLinks");
}

@if (description != null) { <div class="product-description">@description</div> }
@if (!string.IsNullOrEmpty(warranty)) { <p><strong>Warranty:</strong> @warranty</p> }
```

To inspect every configured property dynamically:

```html
@foreach (var property in Model.Properties)
{
    <p>@property.Alias: @property.GetValue()</p>
}
```

## Practical Examples

### Specifications Block List

```html
@using Umbraco.Cms.Core.Models.Blocks
@{
    var specs = Model.Content.Value<BlockListModel>("specifications");
}

@if (specs is { Count: > 0 })
{
    <table class="specs-table">
        @foreach (var item in specs)
        {
            <tr>
                <td>@item.Content.Value<string>("label")</td>
                <td>@item.Content.Value<string>("value")</td>
            </tr>
        }
    </table>
}
```

### Media Picker (Video)

Because values pass through Umbraco's value converters, Media Picker 3 returns `MediaWithCrops` directly:

```html
@using Umbraco.Cms.Core.Models
@{
    var video = Model.Content.Value<MediaWithCrops>("productVideo");
}

@if (video != null)
{
    <video controls>
        <source src="@video.MediaUrl()" type="video/mp4" />
    </video>
}
```

## Under the Hood

When [`ProductContentFinder`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/ProductContentFinder.cs) resolves a product with a non-empty `ElementTypeAlias`, it deserializes `ElementPropertyData` via `IProductService.DeserializeElementProperties()`. When at least one value exists, [`MerchelloPublishedElementFactory`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Factories/MerchelloPublishedElementFactory.cs) builds an `IPublishedElement`:

1. Looks up the content type by alias via `IContentTypeService` and verifies `IsElement == true`.
2. Fetches the `IPublishedContentType` from `IPublishedContentTypeCache` by `contentType.Key` (working around Umbraco's alias-lookup limitation for element types).
3. Normalizes stored values:
   - Unwraps `JsonElement` values to CLR types.
   - Runs `propertyEditor.GetValueEditor().FromEditor()` so value converters see source-format data.
   - Skips redundant `FromEditor()` conversion for already-persisted string values on `Umbraco.MultipleTextstring`, and JSON-array strings on `Umbraco.CheckBoxList` and `Umbraco.DropDown.Flexible`.
4. Returns a `PublishedElement` on Umbraco 17 (`v2.x`) (or **`MerchelloPublishedElement`** on Umbraco 18 (`v3.x`) & Umbraco 19 (`v4.x`), where Umbraco removed `PublishedElement`) and attaches it to `MerchelloPublishedProduct`. On Umbraco 18 (`v3.x`) & Umbraco 19 (`v4.x`), `MerchelloPublishedElement` wraps variant properties in `MerchelloVariantPublishedProperty` (with full support for Umbraco 19's split single-select editors such as `Umbraco.DropDown.Single`, `Umbraco.MediaPicker3` single, and `Umbraco.UrlPicker.Single`) so culture-variant Element Type properties resolve via `Model.Content.Value<T>("alias", culture)`. *(Umbraco 19 Core Segments integration on Element Types is planned for a follow-up `4.x` release.)* `MerchelloPublishedProduct` delegates `Properties` and `GetProperty(alias)` to the element while wrapping its `ContentType` in a hybrid `MerchelloProductContentType` (keeping `"MerchelloProduct"` for route hijacking).

## Good to Know

- **Optional:** Products work cleanly with no Element Type assigned.
- **Resilient to schema changes:** If an assigned Element Type is deleted or renamed, stored JSON stays intact while the factory logs a warning and renders the product without element properties.
- **No extra tables:** Values live inline in `ProductRoot.ElementPropertyData`.
- **Independent of `ProductRoot.Description`:** Element rich-text properties coexist alongside the built-in TipTap `ProductRoot.Description` field.

## Next Steps

- [Building Product Views](./product-views.md): rendering product pages with `MerchelloProductViewModel`
- [Product Page Routing](./product-routing.md): how `ProductContentFinder` builds the published element
- [Products Overview](./products-overview.md): full `ProductRoot` and `Product` data model
