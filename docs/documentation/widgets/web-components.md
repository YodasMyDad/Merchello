---
title: Web Components Reference
description: Copy-paste HTML reference for Merchello's self-hosted storefront web components (<merchello-*>), script URLs, attributes, and Shadow DOM parts.
---

# Web Components Reference

Merchello ships **13 drop-in web components** across **14 self-hosted, zero-CDN ES module bundles** (13 per-widget bundles plus the combined `widgets.js` bundle), published at stable unhashed URLs so upgrades never break your `<script>` tags.

## Loading Scripts

Load **all 13 widgets in one tag** (custom-element registration is idempotent, so mixing `widgets.js` with individual widget scripts is safe):

```html
<script type="module" src="/App_Plugins/Merchello/js/storefront/widgets.js"></script>
```

Or load **only the widgets you use**:

| Tag | Individual Script URL |
|-----|-----------------------|
| All 13 widgets combined | `/App_Plugins/Merchello/js/storefront/widgets.js` |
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
| `<merchello-star-rating>` | `/App_Plugins/Merchello/js/storefront/star-rating.js` |
| `<merchello-reviews-carousel>` | `/App_Plugins/Merchello/js/storefront/reviews-carousel.js` |

### Common Attributes (All Widgets)

| Attribute | Default | Notes |
|-----------|---------|-------|
| `store-key` | Auto-resolved | Reads `store-key` → `window.merchelloStore.storeKey` → `<meta name="merchello-store">` → `?storeId=` and sends `X-Merchello-Store` on every request |
| `credentials` | `"same-origin"` | Set `credentials="include"` for cross-origin headless SPAs (Next.js, Nuxt, Astro) |
| `culture` | Auto-resolved | Optional locale override (e.g. `de-DE`, `ar`, `he`); resolves UI strings & automatic `dir="rtl"` via `GET /api/merchello/storefront/localization` across all 28 Umbraco languages |
| `api-base` | Per-widget default | Override to point at a remote Merchello backend (for example `https://shop.example.com/api/merchello/storefront`) |

!!! note "Boolean attributes"
    All boolean attributes accept both HTML presence (`open-on-add`) and explicit strings (`open-cart="false"` / `show-trigger="false"`).

---

## `<merchello-mini-cart>`

Header cart trigger button + slide-over drawer with thumbnails, variant/custom property details, live quantity controls, item removal, discount code form, applied discount chips (with automatic-discount badge and one-click remove button for promo codes), dismissible pending discount code banner (for discount links awaiting eligibility), pre-order/backorder expected release badges, subscription plan / free-trial / recurring total metadata, optional free-shipping progress bar, and checkout/basket links.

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
**CSS Parts:** `trigger`, `badge`, `overlay`, `backdrop`, `drawer`, `header`, `close-button`, `shipping-progress`, `body`, `retry-button`, `items`, `item`, `promo-form`, `discounts`, `discount-chip`, `discount-remove`, `pending-discount`, `footer`, `checkout-button`, `basket-link`.

---

## `<merchello-add-to-cart>`

One-tag buy button with optional quantity stepper, subscription selling-plan support, double-click guard, loading/added confirmation state, and automatic mini-cart sync.

```html
<!-- Standard one-time purchase -->
<merchello-add-to-cart
  product-id="00000000-0000-0000-0000-000000000000"
  show-quantity
  label="Add to Bag"
  open-cart="true">
</merchello-add-to-cart>

<!-- Subscribe & Save / subscription plan -->
<merchello-add-to-cart
  product-id="00000000-0000-0000-0000-000000000000"
  selling-plan-id="11111111-1111-1111-1111-111111111111"
  label="Subscribe & Save">
</merchello-add-to-cart>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-id` | *(required)* | Merchello variant `Product.Id` GUID |
| `selling-plan-id` | `""` | Optional `SellingPlan.Id` GUID to add the variant as a recurring subscription (Subscribe & Save or subscription-only product) |
| `quantity` | `1` | Initial quantity |
| `show-quantity` | `false` | Render an inline `− / qty / +` stepper next to the button |
| `label` | `"Add to Cart"` | Idle button label |
| `added-label` | `"Added!"` | Temporary confirmation label after adding |
| `sold-out-label` | `"Out of Stock"` | Label when `disabled` is true |
| `disabled` | `false` | Disables adding (for example out-of-stock variants) |
| `open-cart` | `true` | Dispatches `merchello:open-cart` after adding |

**Methods:** `add()` (`Promise<boolean>`).  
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
| `reload-on-change` | `false` | Reload the page after changing country so server-rendered Razor prices refresh. *(Note: the `MerchelloCountrySwitcher` Razor ViewComponent defaults `reloadOnChange` to `true` for SSR sites, whereas the raw Web Component defaults to `false` for SPA / client-only refresh.)* |
| `compact` | `false` | Render compact code + symbol (e.g. `GB · £`) instead of full country name |
| `appearance` | `"default"` | Visual preset: `"default"`, `"subtle"`, or `"dark"` |

**Methods:** `refresh()`, `selectCountry(countryCode)`.  
**Events:** Dispatches `merchello:country-changed`, `merchello:currency-changed`, and `merchello:cart-updated` (`{ source: "country-switcher", action: "locale" }`).  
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

**Methods:** `search(queryText)`.  
**CSS Variables (Dropdown Alignment):** `--merchello-search-dropdown-left` (default `0`) and `--merchello-search-dropdown-right` (default `auto`) — for example, set `--merchello-search-dropdown-left: auto; --merchello-search-dropdown-right: 0;` to right-align the dropdown in compact headers.  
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
| `empty-message` | `"No products available right now."` | Message displayed when the query returns zero items |

**Methods & Read-Only Properties:** `refresh()`, `goToPage(page)`, `currentPage`, `totalPages`, `totalItems`.  
**CSS Parts:** `collection-header`, `retry-button`, `grid`, `card`, `media`, `sale-badge`, `body`, `title`, `price`, `button`, `pagination`, `page-button`, `empty`.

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

**Methods:** `refresh()`.  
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
| `low-stock-threshold` | *(Store Settings)* | Overrides the store's `LowStockThreshold` for this badge. Leave it out to follow Store Settings, where `0` means that stock is never called low |

**Methods:** `refresh()`.  
**CSS Parts:** `badge`, `dot`, `text`.

---

## `<merchello-back-in-stock>`

Out-of-stock "Notify Me" waitlist form backed by `{api-base}/back-in-stock/product/{id}/status` and `POST {api-base}/back-in-stock/subscribe` (automatically checks product waitlist eligibility, refreshes on `merchello:country-changed`, hides when the variant is in stock or waitlists are disabled, includes a hidden anti-bot honeypot field, and displays localized confirmation/error states).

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
| `api-base` | `"/api/merchello/storefront"` | Storefront API root (appends `/back-in-stock/product/{id}/status` and `/back-in-stock/subscribe`) |

**Methods:** `refresh()`.  
**Events dispatched:** `merchello:back-in-stock-subscribed` (`detail: { productId, alreadySubscribed }`).  
**CSS Parts:** `container`, `header`, `title`, `subtitle`, `success`, `form`, `input`, `button`, `error`.

---

## `<merchello-gift-card-balance>` { #merchello-gift-card-balance }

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

**Methods:** `checkBalance(event?)` (`Promise<GiftCardBalanceResult | null>`).  
**CSS Parts:** `card`, `form`, `input`, `button`, `result`, `error`.

---

## `<merchello-account-portal>`

Full Umbraco Member self-service portal backed by `/api/merchello/account/*` and `/api/merchello/storefront/payment-methods/*` (CSRF-protected): paginated Orders with full financial breakdown, addresses, `application/pdf` invoice download, and 1-click Reorder; paginated self-service Returns / RMA with status timeline, return shipping instructions, tracking submission, cancellation, and restocking fee visibility; Subscriptions (pause/resume/cancel/skip/quantity/shipping address/payment method switch/billing portal); WCAG-labeled Address Book CRUD with Country & Region dropdowns; Profile & Change Password (with marketing double opt-in pending controls); Gift Cards & Available Store Credit summary banner (grouped by currency with Store Credit / Gift Card badges); Digital Downloads; Saved Payment Methods (add via Light-DOM `<slot name="vault-mount">` for Stripe/Braintree or `<slot name="vault-custom-form">` for custom providers, set-default, remove); and header Sign Out with safe same-origin `returnUrl` preservation.

Deep-link directly to any of the 8 portal tabs via the `?tab=` query parameter (`orders`, `returns`, `subscriptions`, `addresses`, `profile`, `gift-cards`, `downloads`, `payment-methods`) — for example `/account?tab=returns`.

For full Account Portal setup, CSRF headers, and the complete `/api/merchello/account/*` REST API reference, see [Customer Account Portal](../storefront/drop-in-widgets.md).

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
| `login-url` | `"/login"` | Sign-in link shown when nobody is signed in (the API returns `401`) (automatically appends safe relative `?returnUrl=...` when on a non-root page) |
| `return-url` | Current relative path | Optional explicit same-origin relative return path appended to `login-url` |
| `logout-redirect-url` | `""` | Optional same-origin or relative URL to navigate to after signing out (external hosts rejected; when omitted, renders the sign-in card in place) |
| `checkout-url` | Auto (`/checkout`) | Checkout link displayed after reordering |
| `orders-page-size` | `20` | Number of orders fetched per page (1–100) for "Load more orders" pagination |
| `culture` | Auto (`<html lang>`) | Optional BCP-47 culture override for localized portal strings and formatting |

**Methods:** `refresh()`, `confirmCustomVaultSetup(paymentMethodToken?)` (`Promise<boolean>`, used by custom vault provider integrations listening for `merchello:vault-setup-ready`).  
**Events dispatched:** `merchello:cart-updated` (on reorder & sign-out), `merchello:signed-out`, `merchello:vault-setup-ready`.  
**CSS Parts:** `portal`, `header`, `sign-out-button`, `tabs`, `tab`, `panel`, `banner`, `button`.

---

## `<merchello-product-reviews>`

Full product reviews section backed by `/api/merchello/storefront/reviews/products/{productRootId}`: overall rating score, interactive 5★–1★ distribution histogram, customer photo gallery with lightbox, filter chips (`All`, `With Photos`, `Verified Buyers`), sort dropdown, verified buyer badges, merchant replies, helpfulness voting, pagination, and a collapsible review submission form. See [Product Reviews](../products/product-reviews.md) for backoffice configuration and moderation workflows.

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
| `credentials` | `"same-origin"` | Fetch credentials mode (`"same-origin"` by default; set `"include"` for cross-origin headless SPAs) |

!!! note "Store Default Sort Order & Dropdown Sync"
    When `sort` is omitted (or unrecognised), `<merchello-product-reviews>` omits `sortBy` from its request so the storefront API applies the store's **Default Review Sort Order** (**Merchello → Store Settings → Returns & Reviews → Product Reviews**). The API returns the applied `sortBy` on `ProductReviewPageDto` and the widget syncs its sort dropdown automatically—so it works identically in plain HTML / headless SPAs and custom Razor overrides without passing any server-rendered attribute. Once a shopper picks a sort from the dropdown, that choice is sent explicitly and persists across pagination and filter changes.

**CSS Parts:** `container`, `review`, `merchant-reply`.

---

## `<merchello-star-rating>`

Compact star rating badge backed by `GET /api/merchello/storefront/reviews/products/{productRootId}/summary` (`/App_Plugins/Merchello/js/storefront/star-rating.js`). Automatically hides when product reviews are disabled for the store or when `hide-if-empty` is enabled and the product has zero published reviews. When `scroll-to` is set, renders an accessible `<button>` that smoothly scrolls to the target reviews section; otherwise renders a non-interactive `<span>`.

```html
<!-- Product detail page header with smooth scroll to the reviews section -->
<merchello-star-rating
  product-root-id="00000000-0000-0000-0000-000000000000"
  scroll-to="#reviews">
</merchello-star-rating>

<!-- Compact product card badge (hidden if no reviews yet) -->
<merchello-star-rating
  product-root-id="00000000-0000-0000-0000-000000000000"
  compact
  hide-if-empty>
</merchello-star-rating>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `product-root-id` | *(required)* | Merchello `ProductRoot.Id` GUID |
| `api-base` | `"/api/merchello/storefront/reviews"` | Storefront reviews API root |
| `hide-if-empty` | `false` | Hide the badge completely when `totalReviews === 0` |
| `compact` | `false` | Render compact 14px stars and numeric count `(42)` without the decimal average score (ideal for product cards) |
| `scroll-to` | `""` | Optional CSS selector (e.g. `#reviews`) to smoothly scroll into view when clicked |
| `credentials` | `"same-origin"` | Fetch credentials mode (`"same-origin"` by default) |

**CSS Parts:** `badge`.

---

## `<merchello-reviews-carousel>`

Storewide verified reviews showcase backed by `GET /api/merchello/storefront/reviews/store?count={count}&minRating={minRating}` (`/App_Plugins/Merchello/js/storefront/reviews-carousel.js`). Ideal for homepages and landing pages: displays the storewide average rating pill alongside cards with star ratings, verified buyer badges, reviewer location, and product thumbnail links. Hides automatically when reviews are disabled or no matching reviews exist.

```html
<merchello-reviews-carousel
  count="6"
  min-rating="4"
  heading="What Our Customers Say">
</merchello-reviews-carousel>
```

| Attribute | Default | Description |
|-----------|---------|-------------|
| `api-base` | `"/api/merchello/storefront/reviews"` | Storefront reviews API root |
| `count` | `6` | Maximum number of featured reviews to display (1–24) |
| `min-rating` | `4` | Minimum star rating threshold (1–5) |
| `heading` | `""` | Optional section heading override (falls back to localized `"What Our Customers Say"`) |
| `store-prefix` | Auto (`window.merchelloStore.pathPrefix`) | Prefix prepended to linked product URLs on path-prefixed multi-store sites |
| `credentials` | `"same-origin"` | Fetch credentials mode (`"same-origin"` by default) |

**CSS Parts:** `section`, `grid`, `card`.

## Related Guides

- [Customizable Razor Widgets](razor-widgets.md) · [Styling & Copy-Paste Recipes](recipes-and-styling.md)
- [Product Reviews](../products/product-reviews.md) · [Customer Account Portal](../storefront/drop-in-widgets.md)
- [Storefront & Catalog REST API](../api/storefront-api.md) · [Headless & SPA Guide](../getting-started/headless-spa-guide.md)
