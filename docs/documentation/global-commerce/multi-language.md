---
title: Multi-Language & RTL Localization
description: Translate Merchello products, URLs (with hreflang), options, collections, filters, shipping options, emails, Backoffice workspaces, widgets, and checkout across all 28 Umbraco v17 languages with native RTL support.
---

# Multi-Language &amp; RTL Localization

<p class="merch-lead">
  Sell fluently in every market—from translated product slugs and SEO <code>hreflang</code> tags to <strong>100% Backoffice, Checkout, and Storefront Widget parity across all 28 Umbraco v17 languages</strong>, including automatic right-to-left (<code>dir="rtl"</code>) layout mirroring for Arabic and Hebrew.
</p>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products (Translations)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Product Culture Switcher and German Translation Panel](../assets/screenshots/backoffice-product-translations.png){ loading=lazy }

<figcaption><strong>Backoffice Culture Switcher:</strong> Appears automatically once 2+ Umbraco languages are configured—green dots mark saved translations while neutral dots inherit defaults.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/checkout (Arabic RTL)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Native Arabic RTL Checkout](../assets/screenshots/checkout-rtl-arabic.png){ loading=lazy }

<figcaption><strong>Native RTL Checkout &amp; Widgets:</strong> Automatic <code>dir="rtl"</code> logical mirroring for Arabic (<code>ar</code>) and Hebrew (<code>he</code>), plus Umbraco Dictionary overrides.</figcaption>
</figure>
</div>

## End-to-End Localized Request Flow

```mermaid
flowchart LR
    URL["/de/produkte/baumwoll-tshirt<br/>or Accept-Language: de-DE"] --> CF["ProductContentFinder<br/>Matches ProductRootTranslation.RootUrl"]
    CF --> VM["MerchelloProductViewModel<br/>Localized Name, Copy, SEO + hreflang Links"]
    VM --> CHK["/checkout &amp; 21 Widgets<br/>ICheckoutLocalizationService<br/>(Umbraco Dictionary → 28 Built-In Bundles)"]
    CHK --> INV["Invoice.Culture = 'de-DE'<br/>Customer.PreferredCulture"]
    INV --> MAIL["IEmailService<br/>Renders EmailConfigurationTranslation"]
```

## What Can Be Localized (7 Dedicated Translation Tables)

| Domain | Translation Entities | Localized Fields |
| --- | --- | --- |
| **Products &amp; Options** | `ProductRootTranslation`, `ProductOptionTranslation`, `ProductOptionValueTranslation` | `RootName`, `RootUrl` (localized SEO slug), `PageTitle`, `MetaDescription`, `Description`, `ElementPropertyDataJson`, Option &amp; Value labels |
| **Merchandising** | `ProductCollectionTranslation`, `ProductFilterTranslation` | Collection names and facet filter labels |
| **Shipping** | `ShippingOptionTranslation` | Customer-facing shipping method names at checkout |
| **Transactional Emails** | `EmailConfigurationTranslation` | Localized email subjects &amp; templates matched to `Invoice.Culture` / `Customer.PreferredCulture` |
| **Checkout, Widgets &amp; Backoffice** | 28 embedded `checkout.*.json` &amp; Backoffice locale bundles + Umbraco Dictionary `Merchello.*` | `ar`, `bs`, `cs`, `cy`, `da`, `de`, `en` (UK), `en-US`, `es`, `fr`, `he`, `hr`, `it`, `ja`, `ko`, `nb`, `nl`, `pl`, `pt`, `pt-BR`, `ro`, `ru`, `sv`, `tr`, `uk`, `vi`, `zh`, `zh-TW` |

### Culture Resolution &amp; Fallback Order

`CheckoutLocalizationService` normalizes `_` to `-`, maps legacy aliases (**`no` &rarr; `nb`**, **`zh-hant*` / `zh-hk` / `zh-mo` &rarr; `zh-tw`**), and merges layers in order:

1. Embedded UK `en` defaults
2. Neutral language bundle (e.g. `de`, `ar`)
3. Regional override (`en-us`, `pt-br`, `zh-tw`)
4. **Umbraco Dictionary overrides** under **Translation &rarr; Dictionary &rarr; `Merchello.*`** (exact culture first, then neutral)

`CatalogLocalizationService` resolves entity translations by exact culture first (e.g. `de-DE`), then falls back to neutral/prefix matches (`de`, `de-*`), then the default store language.

## Merchant Setup (Backoffice First)

1. In Umbraco **Settings &rarr; Languages**, add your target store languages (e.g., `de-DE`, `fr-FR`, `ar`).
2. Open any **Product**, **Collection**, **Filter**, **Shipping Option**, or **Email** inside Merchello.
3. Click the **Language** pill at the top of the panel (`en-US (Default)` | `de-DE` | `fr-FR`)—green dots indicate saved translations; neutral dots inherit default values.
4. Enter localized names, descriptions, SEO fields, and URL slugs (`RootUrl`), then save.

## Developer Usage (Razor, C# &amp; REST)

### 1. Render `hreflang` Links on Product Views

```razor
@foreach (var alt in Model.AlternateUrls)
{
    <link rel="alternate" hreflang="@alt.Culture" href="@alt.Url" />
}
```

### 2. Query Translations in C# (`ICatalogLocalizationService`)

```csharp
var translation = await catalogLocalizationService.GetProductRootTranslationAsync(
    productRootId, "de-DE", cancellationToken);

var alternateUrls = await catalogLocalizationService.GetAlternateUrlsForProductRootAsync(
    productRootId, cancellationToken);
```

### 3. Headless Storefront &amp; Backoffice Localization APIs

- **Public Storefront UI Strings &amp; RTL:** `GET /api/merchello/storefront/localization?culture=ar` returns `{ culture, direction: "rtl", isRtl: true, strings }`.
- **Headless Catalog API:** Pass `Accept-Language: de-DE` (or `?culture=de-DE`) and `X-Merchello-Store` on `/api/merchello/storefront/catalog/*`.
- **Backoffice Localization API (`LocalizationApiController`, `/umbraco/api/v1/localization`):**
  - `GET /localization/languages`
  - `GET /localization/products/{productRootId}/cultures`
  - `GET` / `PUT /localization/products/{productRootId}/translations/{culture}`
  - `GET` / `PUT /localization/collections/{collectionId}/translations/{culture}`
  - `GET` / `PUT /localization/filters/{filterId}/translations/{culture}`
  - `GET` / `PUT /localization/shipping-options/{shippingOptionId}/translations/{culture}`
  - `GET` / `PUT /localization/emails/{emailConfigurationId}/translations/{culture}`

### 4. Overriding Copy via Umbraco Dictionary

Create a root Dictionary item named `Merchello` under **Translation &rarr; Dictionary** with child keys matching checkout/widget keys (for example `Merchello.checkout.payNow` or `Merchello.cart.checkout`). Any non-empty entry overrides the built-in 28-language bundle immediately.

## Related Guides

- [Product Page Routing](../products/product-routing.md) &middot; [Markets &amp; Fixed Price Lists](markets-and-price-lists.md)
- [Widgets Overview](../widgets/index.md) &middot; [Email System](../email/email-overview.md)
