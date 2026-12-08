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
- **Checkout &amp; Drop-In Widgets:** All labels, validation errors, and buttons resolve via `ICheckoutLocalizationService` (checking Umbraco Dictionary keys first, then built-in localized defaults).
- **Backoffice UI:** Starter community Backoffice translation files ship for **English (`en`)**, **Danish (`da`)**, **German (`de`)**, **Dutch (`nl`)**, **French (`fr`)**, and **Spanish (`es`)**.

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
@foreach (var alt in Model.AlternateLanguageUrls)
{
    <link rel="alternate" hreflang="@alt.Culture" href="@alt.AbsoluteUrl" />
}
```

### Passing `Accept-Language` to Headless APIs

```http
GET /api/merchello/storefront/catalog/products?page=1&pageSize=24
Accept-Language: de-DE
X-Merchello-Store: eu
```

## Related Guides

- [Product Page Routing](../products/product-routing.md)
- [Markets &amp; Fixed Price Lists](markets-and-price-lists.md)
- [Drop-In Storefront Widgets](../storefront/drop-in-widgets.md)
- [Email System](../email/email-overview.md)
