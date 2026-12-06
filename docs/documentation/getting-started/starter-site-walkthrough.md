---
description: Tour of the Merchello Starter Site (Merchello.Site) for Umbraco 17 LTS and Umbraco 18 — URL request map, controllers, views, ViewComponents, and extending patterns.
---

# Starter Site Walkthrough

[src/Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) is a minimal reference storefront for **Umbraco 17 LTS (`v2.x`) and Umbraco 18 (`v3.x`)** demonstrating Merchello's integration points: homepage best sellers, category filtering/sorting/pagination, basket display, virtual product pages, and the integrated checkout. Its entry point ([Program.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Program.cs)) is a standard Umbraco host calling `.AddMerchello()`.

[![Starter Site YouTube Video](https://img.youtube.com/vi/jRSXaJpZekE/0.jpg)](https://www.youtube.com/watch?v=jRSXaJpZekE)

## URL-to-File Request Map

Every storefront request lands on either a normal Umbraco content node (with a route-hijacked controller) or one of Merchello's virtual content finders:

| URL | Resolved By | Controller | Razor View | Data Source |
| --- | --- | --- | --- | --- |
| `/` | Umbraco content node (`Home`) | `HomeController` | `Views/Home.cshtml` | `IReportingService.GetBestSellersAsync()` |
| `/t-shirts` | Umbraco content node (`Category`) | `CategoryController` | `Views/Category.cshtml` | `IProductService.QueryProducts()` + `IProductFilterService` |
| `/classic-cotton-tee` | `ProductContentFinder` (virtual) | `MerchelloProductController` | `Views/Products/Default.cshtml` | `MerchelloPublishedProduct` / `MerchelloProductViewModel` |
| `/basket` | Umbraco content node (`Basket`) | `BasketController` | `Views/Basket.cshtml` | `ICheckoutService.GetBasket()` + `IStorefrontDtoMapper` |
| `/checkout` | `CheckoutContentFinder` (virtual) | `MerchelloCheckoutController` | Built-in RCL `Checkout/SinglePage.cshtml` | Self-hosted Light-DOM Lit checkout app + Checkout API |

## First-Run Flow

1. Run `dotnet run` and complete the Umbraco installer.
2. **Verify section access:** `EnsureAdminSectionAccessHandler` grants the **Merchello** section (`Merchello.Section`) to the built-in **Administrators** group automatically on first run — only custom non-Administrator user groups need manual access granted under **Settings > User Groups**.
3. **Complete the Setup Wizard:** Open the **Merchello** section. Fresh installs start in **Simple Mode** (single-location store with a guided Setup Wizard); switch to **Advanced Mode** anytime under **Merchello > Settings** if you want multi-warehouse, suppliers, and 3PL fulfilment (see [Store Settings & Modes](../store-configuration/store-settings.md)).
4. **Import starter content:** Open the **uSync** dashboard and run an import to load the sample Umbraco document types, templates, and content tree.
5. **Install sample commerce data (optional, dev only):** Click the **Merchello** root node and click **Install Sample Data** (see [Seed Data](./seed-data.md)).
6. **Test the full shopping flow:** Browse `/`, open a category (e.g. `/t-shirts`), open a product (e.g. `/classic-cotton-tee`), add an item to `/basket`, and complete a test order at `/checkout` by selecting **Purchase Order** and entering any test PO number (e.g. `TEST-001`).

!!! info "Why does the starter site use Alpine.js?"
    The starter site uses **Alpine.js** for lightweight HTML-first interactivity (variant switching, category filters, basket quantity updates, and mini-cart state) with **zero frontend build step** in your web project. Alpine.js is strictly a starter-template convenience — Merchello's storefront APIs are plain JSON REST endpoints, so you can swap Alpine.js for vanilla JavaScript, HTMX, React, Vue, or plain Razor form posts without changing anything in Merchello. The built-in `/checkout` app is completely independent and runs its own self-hosted Light-DOM Lit bundle.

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
    Website.cshtml                      # Shared layout (header, country picker, mini-cart)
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

[Views/Home.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Home.cshtml) renders each item through the `ProductBox` ViewComponent.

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

- `GetDisplayContextAsync()` returns `StorefrontDisplayContext` (currency code/symbol/decimals, store-to-presentment `ExchangeRate`, `StoreCurrencyCode`, `DisplayPricesIncTax`, tax country/region, and shipping tax flags/mode).
- Basket totals stay in **store currency**: UI display multiplies by `displayContext.ExchangeRate` (store → presentment), while invoice creation divides by the locked `PricingExchangeRate` (presentment → store). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).
- [Views/Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml) serializes `ViewBag.BasketData` for quantity/removal controls, availability warnings, upsell suggestions, and a checkout button.

!!! note "`/checkout` vs `/checkout/information`"
    `Views/Basket.cshtml` links to `/checkout/information`, while linking to `/checkout` works identically — `CheckoutContentFinder` resolves both `/checkout` and `/checkout/information` to the single-page checkout (`CheckoutStep.Information`). In your own site, `/checkout` is the cleanest URL to link to.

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

- **Custom pages:** Add Umbraco document types with matching controllers inheriting `BaseController` and injecting Merchello services.
- **Custom product templates:** Drop `.cshtml` files into `~/Views/Products/` and assign `ViewAlias` on the product root.
- **Customer accounts:** Inject `ICustomerService` for profile and order history views.
- **Checkout styling:** Configure branding and order terms in **Merchello > Settings** or `Merchello:Checkout` ([Configuration Reference](./configuration-reference.md#checkout-settings)), or inject Razor snippets with `data-checkout-slot` ([Customizing Checkout Views](../checkout/checkout-razor.md)).
- **Custom grouping:** Implement `IOrderGroupingStrategy` and set `Merchello:OrderGroupingStrategy` (see [Custom Order Grouping](../extending/custom-order-grouping.md)).

!!! tip "Keep storefront controllers thin"
    Limit your controllers to reading request parameters, calling Merchello services, and returning views or DTOs. Avoid querying `MerchelloDbContext` directly or re-implementing basket totals, tax rates, shipping costs, or payment status calculations in controllers or JavaScript — always delegate to Merchello's services (`ICheckoutService`, `ITaxService`, `IStorefrontContextService`, `IShippingQuoteService`, `IPaymentService`) so your storefront stays consistent with checkout and invoicing.

## Next Steps

- [Build Your Store](./build-your-store.md) — build these storefront pieces from scratch in your own Umbraco project
- [Product Routing](../products/product-routing.md) — virtual product URL resolution
- [Building Product Views](../products/product-views.md) — custom product Razor templates
- [Checkout Flow](../checkout/checkout-flow.md) — end-to-end checkout lifecycle
