---
title: Web Components Reference
description: Copy-paste HTML reference for Merchello's self-hosted storefront web components (<merchello-*>), script URLs, attributes, and Shadow DOM parts.
---

# Web Components Reference

Merchello's drop-in web components are self-hosted, zero-CDN ES modules published at stable unhashed URLs so upgrades never break your `<script>` tags.

## Loading Scripts

Load **all widgets in one tag** (custom-element registration is idempotent, so mixing `widgets.js` with individual widget scripts is safe):

```html
<script type="module" src="/App_Plugins/Merchello/js/storefront/widgets.js"></script>
```

Or load **only the widgets you use**:

| Tag | Individual Script URL |
|-----|-----------------------|
| `<merchello-mini-cart>` | `/App_Plugins/Merchello/js/storefront/mini-cart.js` |
| `<merchello-add-to-cart>` | `/App_Plugins/Merchello/js/storefront/add-to-cart.js` |
| `<merchello-country-switcher>` | `/App_Plugins/Merchello/js/storefront/country-switcher.js` |
| `<merchello-product-search>` | `/App_Plugins/Merchello/js/storefront/product-search.js` |
| `<merchello-product-grid>` | `/App_Plugins/Merchello/js/storefront/product-grid.js` |
| `<merchello-upsells>` | `/App_Plugins/Merchello/js/storefront/upsells.js` |
| `<merchello-product-availability>` | `/App_Plugins/Merchello/js/storefront/product-availability.js` |
| `<merchello-back-in-stock>` | `/App_Plugins/Merchello/js/storefront/back-in-stock.js` |
| `<merchello-gift-card-balance>` | `/App_Plugins/Merchello/js/storefront/gift-card-balance.js` |
| `<merchello-account-portal>` | `/App_Plugins/Merchello/js/storefront/account-portal.js` |
| `<merchello-product-reviews>` | `/App_Plugins/Merchello/js/storefront/product-reviews.js` |

### Common Attributes (All Widgets)

| Attribute | Default | Notes |
|-----------|---------|-------|
| `store-key` | Auto-resolved | Reads `store-key` → `window.merchelloStore.storeKey` → `<meta name="merchello-store">` → `?storeId=` and sends `X-Merchello-Store` on every request |
| `credentials` | `"same-origin"` | Set `credentials="include"` for cross-origin headless SPAs (Next.js, Nuxt, Astro) |
| `culture` | Auto-resolved | Optional locale override (e.g. `de-DE`, `ar`, `he`); resolves UI strings &amp; automatic `dir="rtl"` via `GET /api/merchello/storefront/localization` across all 28 Umbraco languages |
| `api-base` | Per-widget default | Override to point at a remote Merchello backend (for example `https://shop.example.com/api/merchello/storefront`) |

!!! note "Boolean attributes"
    All boolean attributes accept both HTML presence (`open-on-add`) and explicit strings (`open-cart="false"` / `show-trigger="false"`).

---

## `<merchello-mini-cart>`

Header cart trigger button + slide-over drawer with thumbnails, variant/custom property details, live quantity controls, item removal, discount code form, applied discount chips (with automatic-discount badge and one-click remove button for promo codes), optional free-shipping progress bar, and checkout/basket links.

```html
<merchello-mini-cart
  trigger-label="Basket"
  checkout-url="/checkout"
  basket-url="/basket"
  free-shipping-threshold="75"
  open-on-add>
</merchello-mini-cart>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `checkout-url` | Auto (`/checkout`) | Destination for the **Proceed to Checkout** CTA |
| `basket-url` | Auto (optional) | Displays a **View Full Basket** link beneath checkout |
| `show-trigger` | `true` | Set `show-trigger="false"` to open exclusively via `merchello:open-cart` or `el.open()` |
| `trigger-label` | `"Cart"` | Trigger button text |
| `open-on-add` | `false` | Automatically open the drawer on cart add actions (honors explicit `open-cart="false"` and ignores country/basket sync refreshes) |
| `show-promo-code` | `true` | Show/hide the discount code form inside the drawer |
| `free-shipping-threshold` | `0` | Display a free-shipping progress bar when `> 0` (configured in store currency and automatically scaled to the active display currency via `exchangeRate`) |

**Methods:** `open()`, `close()`, `toggle()`, `refresh()`.  
**CSS Parts:** `trigger`, `badge`, `backdrop`, `drawer`, `header`, `close-button`, `shipping-progress`, `body`, `items`, `item`, `promo-form`, `discounts`, `discount-chip`, `discount-remove`, `footer`, `checkout-button`, `basket-link`.

---

## `<merchello-add-to-cart>`

One-tag buy button with optional quantity stepper, double-click guard, loading/added confirmation state, and automatic mini-cart sync.

```html
<merchello-add-to-cart
  product-id="00000000-0000-0000-0000-000000000000"
  show-quantity
  label="Add to Bag"
  open-cart="true">
</merchello-add-to-cart>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-id` | *(required)* | Merchello variant `Product.Id` GUID |
| `quantity` | `1` | Initial quantity |
| `show-quantity` | `false` | Render an inline `− / qty / +` stepper next to the button |
| `label` | `"Add to Cart"` | Idle button label |
| `added-label` | `"Added!"` | Temporary confirmation label after adding |
| `sold-out-label` | `"Out of Stock"` | Label when `disabled` is true |
| `disabled` | `false` | Disables adding (for example out-of-stock variants) |
| `open-cart` | `true` | Dispatches `merchello:open-cart` after adding |

**Events:** Dispatches `merchello:added` (composed/bubbling) plus `merchello:cart-updated` and optionally `merchello:open-cart`.  
**CSS Parts:** `container`, `quantity`, `button`, `error`.

---

## `<merchello-country-switcher>`

Shipping country & currency selector backed by `/api/merchello/storefront/shipping/countries`. Selecting a country updates the storefront shipping country cookie, converts the active basket currency, and notifies other widgets (or reloads the page for SSR Razor storefronts).

```html
<!-- Dark utility bar (reloads SSR prices on change) -->
<merchello-country-switcher appearance="dark" reload-on-change></merchello-country-switcher>

<!-- Compact pill for mobile headers -->
<merchello-country-switcher compact reload-on-change></merchello-country-switcher>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `reload-on-change` | `false` | Reload the page after changing country so server-rendered Razor prices refresh |
| `compact` | `false` | Render compact code + symbol (e.g. `GB · £`) instead of full country name |
| `appearance` | `"default"` | Visual preset: `"default"`, `"subtle"`, or `"dark"` |

**CSS Parts:** `trigger`, `label`, `menu`, `option`.

---

## `<merchello-product-search>`

Debounced live search input backed by `/api/merchello/storefront/catalog/search` and `/search/suggest`, with keyboard navigation (`ArrowDown`/`ArrowUp`/`Enter`/`Escape`), suggestion chips, product thumbnails, prices, and stock indicators.

```html
<merchello-product-search
  placeholder="Search store..."
  results-url="/search"
  max-results="6">
</merchello-product-search>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `api-base` | `"/api/merchello/storefront/catalog"` | Headless catalog API root |
| `store-prefix` | Auto (`window.merchelloStore.pathPrefix`) | Prefix prepended to product slug URLs |
| `placeholder` | `"Search products..."` | Input placeholder and accessible label |
| `results-url` | `""` | Optional search results page (`?q=...` appended on Enter / View All) |
| `max-results` | `6` | Maximum preview rows in the dropdown (1–24) |
| `min-chars` | `2` | Minimum characters before querying |
| `debounce-ms` | `220` | Input debounce delay in milliseconds |
| `show-suggestions` | `true` | Show autocomplete suggestion chips above results |

**CSS Parts:** `form`, `input`, `clear-button`, `dropdown`, `suggestions`, `results`, `item`, `empty`.

---

## `<merchello-product-grid>`

Embeddable client-rendered product shelf backed by `/api/merchello/storefront/catalog/products` or `/collections/{slug}/products`. Renders sale badges (`-X%` / `Sale`) and strikethrough compare-at prices for discounted products, built-in pagination controls, and automatically re-fetches when currency or shipping country changes.

```html
<merchello-product-grid
  collection-slug="clothing"
  page-size="8"
  columns="4"
  show-pagination
  show-add-to-cart>
</merchello-product-grid>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `api-base` | `"/api/merchello/storefront/catalog"` | Headless catalog API root |
| `storefront-api-base` | `"/api/merchello/storefront"` | Storefront basket API root used when quick-adding single-variant items |
| `store-prefix` | Auto (`window.merchelloStore.pathPrefix`) | Prefix prepended to product card URLs on path-prefixed multi-store sites |
| `collection-slug` | `""` | Filter to a collection by slug (or GUID) |
| `collection-id` | `""` | Filter by collection GUID |
| `show-collection-header` | `false` | When `collection-slug` is set, fetch `/collections/{slug}` and render the collection title, description, and image banner above the grid |
| `product-type` | `""` | Filter by product type alias |
| `query` | `""` | Optional keyword filter |
| `sort-by` | `""` | Catalog sort order (`featured`, `bestselling`, `name-asc`, `name-desc`, `price-asc`, `price-desc`, `newest`, `oldest`). When omitted on a collection grid, honors the collection's configured `DefaultSortOrder`. |
| `page` | `1` | Active page number (1-based; resets to `1` when filter or sort attributes change) |
| `page-size` | `8` | Number of products to display per page (1–48) |
| `show-pagination` | `true` | Show/hide Previous, page number, and Next pagination controls when `totalPages > 1` |
| `columns` | `4` | Desktop grid columns (1–6) |
| `in-stock-only` | `false` | Hide out-of-stock products |
| `show-add-to-cart` | `true` | Render **Add to Cart** for single-variant products or **Select Options** for multi-variant products |
| `open-cart-on-add` | `true` | Open mini-cart after quick-adding |
| `empty-message` | `"No products found."` | Message displayed when the query returns zero items |

**Methods &amp; Read-Only Properties:** `refresh()`, `goToPage(page)`, `currentPage`, `totalPages`, `totalItems`.  
**CSS Parts:** `grid`, `card`, `media`, `sale-badge`, `body`, `title`, `price`, `button`, `pagination`, `page-button`, `empty`.

---

## `<merchello-upsells>`

Dynamic product-page or basket cross-sell strip powered by Merchello's Upsell Engine (`/api/merchello/storefront/upsells`), including deduplicated impression & click tracking, sanitized Backoffice `DisplayStyles`, and quick add-to-cart.

```html
<!-- Product page upsells -->
<merchello-upsells product-id="00000000-0000-0000-0000-000000000000"></merchello-upsells>

<!-- Basket page upsells -->
<merchello-upsells location="basket"></merchello-upsells>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-id` | `""` | Variant ID for product-page upsells (switches endpoint to `/upsells/product/{id}`) |
| `location` | `"basket"` | `"basket"`, `"product"`, or `"checkout"` when `product-id` is omitted |
| `store-prefix` | Auto (`window.merchelloStore.pathPrefix`) | Prefix prepended to upsell product URLs on path-prefixed multi-store sites |
| `show-add-to-cart` | `true` | Quick add button for single-variant upsells |
| `open-cart-on-add` | `true` | Open mini-cart after adding |

**CSS Parts:** `section`, `heading`, `message`, `grid`, `card`, `button`.

---

## `<merchello-product-availability>`

Live stock and shipping-region availability pill (`/api/merchello/storefront/products/{id}/availability`). Automatically refreshes when the shopper changes country via `<merchello-country-switcher>`.

```html
<merchello-product-availability
  product-id="00000000-0000-0000-0000-000000000000"
  quantity="1">
</merchello-product-availability>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-id` | *(required)* | Variant `Product.Id` GUID |
| `quantity` | `1` | Requested quantity to verify stock against |
| `show-stock-count` | `true` | Display exact stock count when Store Settings has `ShowStockLevels` enabled |

**CSS Parts:** `badge`, `dot`, `text`.

---

## `<merchello-back-in-stock>`

Out-of-stock "Notify Me" waitlist form backed by `/api/merchello/storefront/back-in-stock` (automatically checks product waitlist eligibility, hides when the variant is in stock or waitlists are disabled, includes a hidden anti-bot honeypot field, and displays localized confirmation/error states).

```html
<merchello-back-in-stock
  product-id="00000000-0000-0000-0000-000000000000"
  email="shopper@example.com">
</merchello-back-in-stock>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-id` | *(required)* | Merchello variant `Product.Id` GUID |
| `email` | `""` | Optional prefilled email address (for example for a signed-in member) |
| `api-base` | `"/api/merchello/storefront/back-in-stock"` | Storefront waitlist API root |

**Events dispatched:** `merchello:waitlist-subscribed`.  
**CSS Parts:** `container`, `heading`, `description`, `form`, `input`, `button`, `message`.

---

## `<merchello-gift-card-balance>`

Anonymous, rate-limited gift card balance lookup card backed by `POST /api/merchello/checkout/gift-cards/check-balance`.

```html
<merchello-gift-card-balance
  heading="Check Your Gift Card"
  show-pin="true">
</merchello-gift-card-balance>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `api-base` | `"/api/merchello/checkout/gift-cards"` | Gift card endpoint root |
| `heading` | `"Check Gift Card Balance"` | Card heading text |
| `show-pin` | `true` | Show the PIN input field |
| `require-pin` | `false` | Make PIN entry mandatory before submitting |

**CSS Parts:** `card`, `form`, `input`, `button`, `result`, `error`.

---

## `<merchello-account-portal>`

Full Umbraco Member self-service portal backed by `/api/merchello/account/*` and `/api/merchello/storefront/payment-methods/*` (CSRF-protected): paginated Orders with full financial breakdown, addresses, `application/pdf` invoice download, and 1-click Reorder; paginated self-service Returns with status timeline, return shipping instructions, and restocking fee visibility; Subscriptions (pause/resume/cancel/skip/quantity/shipping address/payment method switch/billing portal); WCAG-labeled Address Book CRUD with Country &amp; Region dropdowns; Profile &amp; Change Password (with marketing double opt-in pending controls); Gift Cards &amp; Available Store Credit summary banner (grouped by currency with Store Credit / Gift Card badges); Digital Downloads; Saved Payment Methods (add via Light-DOM `<slot name="vault-mount">` for Stripe/Braintree or `<slot name="vault-custom-form">` for custom providers, set-default, remove); and header Sign Out with safe same-origin `returnUrl` preservation.

```html
<merchello-account-portal
  login-url="/login"
  return-url="/account"
  logout-redirect-url="/"
  checkout-url="/checkout"
  orders-page-size="20">
</merchello-account-portal>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `api-base` | `"/api/merchello/account"` | Account API root |
| `login-url` | `"/login"` | Sign-in link shown when the API returns `401` (automatically appends safe relative `?returnUrl=...` when on a non-root page) |
| `return-url` | Current relative path | Optional explicit same-origin relative return path appended to `login-url` |
| `logout-redirect-url` | `""` | Optional same-origin or relative URL to navigate to after signing out (external hosts rejected; when omitted, renders the sign-in card in place) |
| `checkout-url` | Auto (`/checkout`) | Checkout link displayed after reordering |
| `orders-page-size` | `20` | Number of orders fetched per page (1–100) for "Load more orders" pagination |
| `culture` | Auto (`<html lang>`) | Optional BCP-47 culture override for localized portal strings and formatting |

**Events dispatched:** `merchello:cart-updated` (on reorder &amp; sign-out), `merchello:signed-out`, `merchello:vault-setup-ready`.
**CSS Parts:** `portal`, `header`, `sign-out-button`, `tabs`, `tab`, `panel`, `banner`, `button`.

---

## `<merchello-product-reviews>`

Full product reviews section backed by `/api/merchello/storefront/reviews/products/{productRootId}`: overall rating score, interactive 5★–1★ distribution histogram, customer photo gallery with lightbox, filter chips (`All`, `With Photos`, `Verified Buyers`), sort dropdown, verified buyer badges, merchant replies, helpfulness voting, pagination, and a collapsible review submission form.

```html
<!-- Uses the store's "Default Review Sort Order" setting -->
<merchello-product-reviews
  product-root-id="00000000-0000-0000-0000-000000000000"
  page-size="10">
</merchello-product-reviews>

<!-- Override the initial sort order for a specific placement -->
<merchello-product-reviews
  product-root-id="00000000-0000-0000-0000-000000000000"
  sort="MostHelpful">
</merchello-product-reviews>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-root-id` | *(required)* | Merchello `ProductRoot.Id` GUID |
| `product-id` | `""` | Optional active variant `Product.Id` GUID attached to newly submitted reviews |
| `api-base` | `"/api/merchello/storefront/reviews"` | Storefront reviews API root |
| `page-size` | `10` | Reviews per page (1–50) |
| `sort` | Store default | Optional initial sort override for this placement. Accepts `ReviewSortOrder` enum names (case-insensitive): `MostRecent`, `HighestRated`, `LowestRated`, `MostHelpful`. Wins over the store's **Default Review Sort Order** setting; omitted or unrecognised values fall back to the store default |
| `credentials` | `"include"` | Fetch credentials mode (`"include"` by default) |

!!! note "Store Default Sort Order & Dropdown Sync"
    When `sort` is omitted (or unrecognised), `<merchello-product-reviews>` omits `sortBy` from its request so the storefront API applies the store's **Default Review Sort Order** (**Merchello > Store Settings > Reviews**). The API returns the applied `sortBy` on `ProductReviewPageDto` and the widget syncs its sort dropdown automatically—so it works identically in plain HTML / headless SPAs and custom Razor overrides without passing any server-rendered attribute. Once a shopper picks a sort from the dropdown, that choice is sent explicitly and persists across pagination and filter changes.

**CSS Parts:** `container`, `review`, `merchant-reply`.

## Related Guides

- [Customizable Razor Widgets](razor-widgets.md) · [Styling &amp; Copy-Paste Recipes](recipes-and-styling.md)
- [Storefront &amp; Catalog REST API](../api/storefront-api.md) · [Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)
