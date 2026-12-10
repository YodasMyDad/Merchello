---
title: Multi-Language & Localization
description: Translate Merchello products, URLs (with hreflang), collections, filters, shipping options, checkout copy, and transactional emails across all Umbraco languages.
---

# Multi-Language &amp; Localization

Selling across borders means speaking your customer's language from Google search results all the way through checkout and order confirmation emails.

Merchello's localization system integrates directly with **Umbraco's configured Languages (`ILocalizationService`)**—staying completely out of the way on single-language sites and revealing a clean **Culture Switcher pill** across Backoffice workspaces the moment you configure 2 or more languages in Umbraco.

## End-to-End Localized Request Flow

```mermaid
flowchart LR
    URL["/de/produkte/baumwoll-tshirt\nor Accept-Language: de-DE"] --> CF["ProductContentFinder\nMatches ProductRootTranslation.RootUrl"]
    CF --> VM["MerchelloProductViewModel\nLocalized Name, Copy, SEO + hreflang Links"]
    VM --> CHK["/checkout &amp; Drop-In Widgets\nICheckoutLocalizationService (Umbraco Dictionary)"]
    CHK --> INV["Invoice.Culture = 'de-DE'\nCustomer.PreferredCulture"]
    INV --> MAIL["IEmailService\nRenders EmailConfigurationTranslation"]
```

## What Can Be Localized

- **Catalog Entities:** Product Roots (`RootName`, `RootUrl`, `PageTitle`, `MetaDescription`, `Description`, `ElementPropertyDataJson`), Product Options &amp; Option Values, Collections, and Filter Values.
- **Shipping &amp; Fulfillment:** Shipping Option display names shown at checkout.
- **Transactional Emails:** Localized email subjects and body templates automatically matched to `Invoice.Culture` or `Customer.PreferredCulture` (with clean fallback to the store default).
- **Checkout &amp; Drop-In Widgets:** All Checkout Razor views, Lit checkout components, Razor storefront widgets (`Price`, `ProductCard`), and drop-in web components (`<merchello-mini-cart>`, `<merchello-account-portal>`, `<merchello-add-to-cart>`, `<merchello-country-switcher>`, `<merchello-product-search>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-product-availability>`, `<merchello-gift-card-balance>`) resolve copy via `ICheckoutLocalizationService` — checking Umbraco Dictionary `Merchello.*` entries first, then built-in 100%-parity bundles matching all **28 Umbraco v17 languages** (`ar`, `bs`, `cs`, `cy`, `da`, `de`, `en` [UK], `en-US`, `es`, `fr`, `he`, `hr`, `it`, `ja`, `ko`, `nb`, `nl`, `pl`, `pt`, `pt-BR`, `ro`, `ru`, `sv`, `tr`, `uk`, `vi`, `zh`, `zh-TW`), with automatic **RTL (`dir="rtl"`)** layout support for Arabic (`ar`) and Hebrew (`he`).
- **Backoffice UI:** Follows Umbraco v17's native Backoffice language switcher automatically with complete, lazy-loaded translations for all **28 Umbraco v17 languages** (`en` UK canonical fallback + `en-US` regional delta + 26 full language packs). Backoffice dates, times, numbers, built-in status badges, and logical CSS properties adapt automatically to the user's Umbraco UI language and direction.

## Merchant Setup (Backoffice First)

1. In Umbraco **Settings &gt; Languages**, add your target store languages (e.g., `da-DK`, `de-DE`, `fr-FR`).
2. Open any **Product**, **Collection**, **Filter**, **Shipping Option**, or **Email Template** inside Merchello.
3. Click the **Culture Switcher pill** at the top of the workspace (`en-US (Default)` | `da-DK` | `de-DE`):
   - **Green dot:** Translation saved for this culture.
   - **Neutral dot:** Inheriting the default language value (shown as a muted reference hint below each field).
4. Enter localized names, descriptions, and localized URL slugs (`RootUrl`), then save.

!!! tip "Automatic SEO `hreflang` Links"
    `MerchelloProductViewModel` automatically exposes localized alternate URLs so your Razor `<head>` can output valid `<link rel="alternate" hreflang="..." href="..." />` tags for every translated culture.

## Developer Customization (Razor &amp; C#)

### Rendering `hreflang` Tags in Your Product Layout

```html
@foreach (var alt in Model.AlternateUrls)
{
    <link rel="alternate" hreflang="@alt.Culture" href="@alt.Url" />
}
```

### Passing `Accept-Language` to Headless APIs

```http
GET /api/merchello/storefront/catalog/products?page=1&pageSize=24
Accept-Language: de-DE
X-Merchello-Store: eu
```

### Overriding Storefront Copy via Umbraco Dictionary &amp; RTL

1. **Umbraco Dictionary overrides:** Create a root dictionary item named `Merchello` under **Translation &gt; Dictionary** and add child keys matching Merchello's checkout/widget keys (for example `Merchello.checkout.payNow` or `Merchello.cart.checkout`). Any non-empty translation overrides the built-in 28-language bundle for that culture.
2. **Storefront RTL (`ar`, `he`):** Checkout pages automatically render `<html lang="..." dir="rtl">`, `/api/merchello/storefront/localization` returns `direction: "rtl"` and `isRtl: true`, and all drop-in storefront web components apply `dir="rtl"` and logical CSS automatically (you can also pass an explicit `culture="ar-SA"` attribute on any widget).

## Related Guides

- [Product Page Routing](../products/product-routing.md)
- [Markets &amp; Fixed Price Lists](markets-and-price-lists.md)
- [Drop-In Storefront Widgets](../storefront/drop-in-widgets.md)
- [Email System](../email/email-overview.md)
