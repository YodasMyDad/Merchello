# Starter Site Walkthrough

[src/Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) is a minimal Umbraco v17 storefront demonstrating Merchello's integration points: homepage best sellers, category filtering/sorting/pagination, basket display, virtual product pages, and the integrated checkout. Its entry point ([Program.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Program.cs)) is a standard Umbraco host calling `.AddMerchello()`.

[![Starter Site YouTube Video](https://img.youtube.com/vi/jRSXaJpZekE/0.jpg)](https://www.youtube.com/watch?v=jRSXaJpZekE)

## First-Run Flow

1. Run `dotnet run`, complete the Umbraco installer, and grant **Merchello** section access under **Settings > User Groups**.
2. Import [uSync/v17](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site/uSync/v17) from the **uSync** dashboard to load document types and content.
3. Click the **Merchello** root node and click **Install Sample Data** (see [Seed Data](./seed-data.md)).
4. Browse `/` (`HomeController`), a category page (`CategoryController`), a product URL such as `/classic-cotton-tee` (`ProductContentFinder`), the basket page (`BasketController`), and `/checkout` (Manual Payment enabled by default).

## Project Layout

```text
Merchello.Site/
  Home/
    Controllers/HomeController.cs
    Models/Home.cs                      # Partial adding List<Product> BestSellers
  Basket/
    Controllers/BasketController.cs
    Models/Basket.cs                    # Partial (data passed via ViewBag.BasketData)
  Category/
    Controllers/CategoryController.cs
    Models/Category.cs                  # Partial adding CategoryPageViewModel
    Models/CategoryPageViewModel.cs
  Shared/
    Controllers/BaseController.cs
    Components/                         # 8 ViewComponents (ProductBox, ProductFilters,
                                        # PriceRangeSlider, SortDropdown, Pagination,
                                        # ProductOptionSelector, ProductAddonSelector,
                                        # StorefrontCurrency)
  Views/
    Website.cshtml                      # Shared layout
    Home.cshtml, Basket.cshtml, Category.cshtml
    Products/
      Default.cshtml                    # Virtual product detail template
      Partials/                         # _ProductGallery, _ProductPurchasePanel, _ProductUpsells
    Emails/                             # Overridable Razor email templates
```

## BaseController

All storefront controllers inherit [BaseController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Shared/Controllers/BaseController.cs), which extends `SurfaceController` and implements `IRenderController` for Umbraco route hijacking:

```csharp
public class BaseController(/* Umbraco dependencies */)
    : SurfaceController(/* ... */), IRenderController
{
    protected ActionResult CurrentTemplate<T>(T model, string viewName = "")
    {
        if (string.IsNullOrEmpty(viewName))
            viewName = ControllerContext.RouteData.Values["action"]?.ToString();
        return View(viewName, model);
    }
}
```

## HomeController

[HomeController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Controllers/HomeController.cs) populates `BestSellers` on the partial [Home.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Models/Home.cs) model using `IReportingService`:

```csharp
public class HomeController(/* Umbraco dependencies */, IReportingService reportingService)
    : BaseController(/* ... */)
{
    public async Task<IActionResult> Home(Home model)
    {
        model.BestSellers = await reportingService.GetBestSellersAsync(take: 8);
        return CurrentTemplate(model);
    }
}
```

[Views/Home.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Home.cshtml) renders each item via the `ProductBox` ViewComponent.

## BasketController

[BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) loads the basket, display context, and stock/shipping availability, then maps them to a display-ready `StorefrontBasketDto` via `IStorefrontDtoMapper`:

```csharp
public async Task<IActionResult> Basket(Basket model, CancellationToken cancellationToken = default)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
    var displayContext = await storefrontContext.GetDisplayContextAsync(cancellationToken);

    if (basket == null || basket.LineItems.Count == 0)
    {
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(
            null, displayContext, _settings.CurrencySymbol);
    }
    else
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(
            basket.LineItems, ct: cancellationToken);
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(
            basket, displayContext, _settings.CurrencySymbol, availability);
    }

    return CurrentTemplate(model);
}
```

- `GetDisplayContextAsync()` returns `StorefrontDisplayContext` (11 fields: currency code/symbol/decimals, store-to-presentment `ExchangeRate`, `StoreCurrencyCode`, `DisplayPricesIncTax`, tax country/region, and shipping tax flags/mode).
- Basket totals stay in **store currency**: UI display multiplies by `displayContext.ExchangeRate` (store → presentment), while invoice creation divides by the locked `PricingExchangeRate` (presentment → store). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).
- [Views/Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml) serializes `ViewBag.BasketData` for Alpine.js quantity/removal controls, availability warnings, upsell suggestions, and a link to `/checkout/information`.

## CategoryController

[CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) reads the Umbraco `"collection"` picker property (`ProductCollection`) and queries filtered, sorted, paginated products into [CategoryPageViewModel.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Models/CategoryPageViewModel.cs):

```csharp
var collections = model.Value<IEnumerable<ProductCollection>>("collection");
var collection = collections?.FirstOrDefault();
if (collection == null) { model.ViewModel = new CategoryPageViewModel(); return CurrentTemplate(model); }

var priceRange = await productService.GetPriceRangeForCollection(collection.Id);
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collection.Id],
    FilterKeys = filterKeys,
    MinPrice = minPrice,
    MaxPrice = maxPrice,
    OrderBy = orderBy,
    CurrentPage = page,
    AmountPerPage = 12,
    NoTracking = true,
    AvailabilityFilter = ProductAvailabilityFilter.Available
});
var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id);
```

- `ProductOrderBy` supports `PriceAsc`, `PriceDesc`, `ProductRoot`, `Popularity`, `DateCreated`, `DateUpdated`, and `WarehousePriority`.
- `ProductAvailabilityFilter.Available` restricts results to in-stock, purchasable products.
- `GetFilterGroupsForCollection()` returns only filter groups used by products in that collection.
- [Views/Category.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Category.cshtml) renders the grid, sidebar `PriceRangeSlider` and `ProductFilters`, `SortDropdown`, and `Pagination` components.

## Product Pages (Virtual Routing)

Product pages require no Umbraco content node. `ProductContentFinder` resolves `/{root-url}` (and `/{root-url}/{variant-url}`) to a virtual `MerchelloPublishedProduct`, and `MerchelloProductController` renders the Razor view matching `ProductRoot.ViewAlias` (default `Default.cshtml`) from `ProductViewLocations` ([Configuration Reference](./configuration-reference.md#product-view-locations)).

[Views/Products/Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml) demonstrates:

- Variant-aware gallery ([_ProductGallery.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductGallery.cshtml))
- Multi-currency & tax-inclusive display pricing (`GetDisplayContextAsync()`, `ITaxService.GetApplicableRateAsync()`, `ICurrencyService.Round()`)
- Variant selectors, add-ons (`IsVariant = false`), stock availability (`GetProductAvailabilityAsync()`), and Google Auto Discount banners ([_ProductPurchasePanel.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductPurchasePanel.cshtml))
- Product-page upsell/cross-sell suggestions ([_ProductUpsells.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductUpsells.cshtml))
- TipTap description rendering (`Description.ToTipTapHtml(RichTextRenderer)`), Schema.org JSON-LD, Open Graph meta tags, and storefront basket API integration

## Extending the Starter Site

- **Custom pages:** add Umbraco document types with matching controllers inheriting `BaseController` and injecting Merchello services.
- **Custom product templates:** drop `.cshtml` files into `~/Views/Products/` and assign `ViewAlias` on the product root.
- **Customer accounts:** inject `ICustomerService` for profile and order history views.
- **Checkout styling:** configure branding and order terms in the backoffice or `Merchello:Checkout` ([Configuration Reference](./configuration-reference.md#checkout-settings)).
- **Custom grouping:** implement `IOrderGroupingStrategy` and set `Merchello:OrderGroupingStrategy` (see [Custom Order Grouping](../extending/custom-order-grouping.md)).

> **Controller rule:** Keep controllers limited to HTTP orchestration. Never access `DbContext` directly or duplicate basket, tax, shipping, or payment status calculations — always delegate to Merchello services (see [AGENTS.md](https://github.com/YodasMyDad/Merchello/blob/main/AGENTS.md)).

## Next Steps

- [Product Routing](../products/product-routing.md) — virtual product URL resolution
- [Building Product Views](../products/product-views.md) — custom product Razor templates
- [Products Overview](../products/products-overview.md) — product data model
- [Checkout Flow](../checkout/checkout-flow.md) — end-to-end checkout lifecycle
