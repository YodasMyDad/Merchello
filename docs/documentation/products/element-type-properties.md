# Element Type Properties

Attach any Umbraco **Element Type** to a `ProductRoot` to add custom properties (Rich Text, Block List, Media Picker, Multi URL Picker, tags, etc.) without custom database tables. Values are stored inline as JSON on `ProductRoot.ElementPropertyData` and converted through Umbraco's standard value conversion pipeline when rendered.

## Setup Workflow

1. **Create an Element Type:** In Umbraco backoffice (**Settings > Document Types**), create a document type, enable **"Is an Element Type"**, add your properties, and save.
2. **Assign to a Product:** In the Merchello product workspace, select the Element Type (`ProductRoot.ElementTypeAlias`). Its tabs and property editors render inline, persisting raw values as JSON in `ProductRoot.ElementPropertyData`.
3. **Read in Views:** Access typed values through `Model.Content.Value<T>()` or iterate `Model.Properties`:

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

Iterate all properties directly when needed:

```html
@foreach (var property in Model.Properties)
{
    <p>@property.Alias: @property.GetValue()</p>
}
```

## Under the Hood

When [`ProductContentFinder`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/ProductContentFinder.cs) resolves a product with a non-empty `ElementTypeAlias`, it deserializes `ElementPropertyData` via `IProductService.DeserializeElementProperties()`. If at least one property value exists, [`MerchelloPublishedElementFactory`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Factories/MerchelloPublishedElementFactory.cs) constructs an `IPublishedElement`:

1. Resolves the content type by alias via `IContentTypeService` and verifies `IsElement == true`.
2. Fetches the `IPublishedContentType` from `IPublishedContentTypeCache` by `contentType.Key` (avoiding Umbraco's alias-lookup limitation for elements).
3. Normalizes stored values:
   - Unwraps `JsonElement` values to CLR types.
   - Runs `propertyEditor.GetValueEditor().FromEditor()` so value converters see source-format data.
   - Skips redundant `FromEditor()` conversion for persisted string values on `Umbraco.MultipleTextstring`, and JSON-array strings on `Umbraco.CheckBoxList` and `Umbraco.DropDown.Flexible`.
4. Returns an `IPublishedElement` (`PublishedElement` on Umbraco 17 / `MerchelloPublishedElement` on Umbraco 18) attached to `MerchelloPublishedProduct`, which delegates `Properties` and `GetProperty(alias)` to the element while wrapping its `ContentType` in a hybrid `MerchelloProductContentType` (preserving `"MerchelloProduct"` for route hijacking). On Umbraco 18 (`v3.x`), `MerchelloPublishedElement` wraps variant properties in `MerchelloVariantPublishedProperty` so culture- and segment-variant Element Type properties resolve via `Model.Content.Value<T>("alias", culture, segment)`.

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

## Key Details

- **Optional:** Products work without an Element Type.
- **Resilient to schema changes:** If an assigned Element Type is deleted or renamed, stored JSON remains intact while the factory logs a warning and renders the product without element properties.
- **No extra tables:** Values serialize inline in `ProductRoot.ElementPropertyData`.
- **Independent of `ProductRoot.Description`:** Element rich-text properties coexist with the built-in TipTap `ProductRoot.Description` field.

## Next Steps

- [Building Product Views](./product-views.md) -- rendering product pages
- [Product Page Routing](./product-routing.md) -- how `ProductContentFinder` builds the published element
- [Products Overview](./products-overview.md) -- full product data model
