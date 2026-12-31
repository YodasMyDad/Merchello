---
title: Switching from Umbraco Commerce
description: Practical agency guide mapping Umbraco Commerce concepts, APIs, DevOps tooling, and payment gateways directly to Merchello.
---

# Switching from Umbraco Commerce

If your agency already knows **Umbraco Commerce** (formerly Vendr), moving an existing client—or starting your next Umbraco 17, 18, or 19 project—on **Merchello** takes hours, not weeks. Every core mental model you rely on exists in Merchello under clean, idiomatic `.NET 10` / `.NET 11` services with **zero commercial licensing fees**.

## Migration Journey at a Glance

```mermaid
flowchart LR
    A["1. Map Store & Markets\nStore Key, Currency, Gross VAT, Price Lists"] --> B["2. Configure Providers\n17 Gateways, 6 Carriers, 4 Tax Engines, 4 Review Providers"]
    B --> C["3. Import Catalog & Customers\nDataSync CSV / API / IProductAdapter"]
    C --> D["4. Wire Storefront\nRazor / Headless API + Drop-In Widgets"]
    D --> E["5. Automate DevOps\nuSync / Deploy / Testing Builders"]
```

## Concept-by-Concept Mapping

| Umbraco Commerce Concept | Merchello Equivalent | Notes & Improvements |
| --- | --- | --- |
| **Store + Store Picker** | `MerchelloStore` + `Merchello.PropertyEditorUi.StorePicker` | Pinned sidebar **Active Store** switcher (auto-hidden on single-store installs; includes **All Stores** triage view), hostname/path/Umbraco root domain bindings, built-in catalog/warehouse pickers, Global vs. Store Override providers, per-store checkout branding & `~/Views/Checkout/{storeKey}/` Razor overrides, and per-store User Group RBAC. |
| **Tax-Inclusive Prices (`PricesIncludeTax`)** | `MerchelloStore.PricesIncludeTax` & `Market.PricesIncludeTax` | Penny-accurate VAT back-out, automatic B2B `TaxExempt` VAT stripping, optional EU OSS/IOSS cross-border dynamic VAT. |
| **Per-Currency Product Prices** | **Markets & Fixed Price Lists** (`IPriceResolutionService`) | Exact fixed prices (`£19.99` / `$24.99` / `€22.99`) preserved to checkout with zero reverse-FX rounding drift, plus Member Group & Segment tiers. |
| **Content-Node Products / `IProductAdapter`** | Dedicated `ProductRoot`/`Product` tables OR external `IProductAdapter` | Zero CMS tree bloat by default, plus pluggable `IProductAdapter` & `IProductPricingResolver` if you keep products in Umbraco nodes or an ERP. |
| **Order Statuses** | Core `OrderStatus` + **Custom Order Sub-Statuses** | Map merchant-defined sub-statuses (e.g. *Awaiting Engraving*) to core states and fire emails, webhooks, or Automate workflows. |
| **Composable Discount Rules (`ALL`/`ANY`)** | **Composable Discount Rule Engine** (`ALL`/`ANY`/`FUNNEL`) | 5 built-in rules + custom `IDiscountRuleProvider`, bulk coupon code pools, shareable discount links, tiered volume brackets, and `IPriceAdjusterPipeline`. |
| **Gift Cards** | Built-in `IGiftCardService` & `GiftCardPaymentProvider` | Digital/physical/store-credit cards, 1-click store credit & split-tender checkout, GDPR/Merge, AI & Automate integration. |
| **Subscriptions (Stripe)** | Multi-Gateway `ISubscriptionPaymentProvider` & Selling Plans | Works across **Stripe, PayPal, and Braintree** including `$0` free trials and mixed recurring + one-off carts. |
| **Product Bundles** | `Product.IsBundle` (`PrePacked` or `ExplodeComponents`) | Real warehouse component floor-stock (`min(floor(available / qty))`) + atomic component reservation & Packing Slip explosion. |
| **Product Reviews** *(add-on / third-party)* | Built-in `IReviewProvider` ([Product Reviews](../products/product-reviews.md)) | 4 built-in providers (Merchello Native, Reviews.io, Trustpilot, Feefo), verified-buyer badges, photo uploads, JSON-LD schema, and Reviews CSV DataSync import. |
| **Returns & Exchanges (RMA)** *(custom / third-party)* | Built-in [Returns & RMA](../orders/returns-and-rma.md) | Self-service portal & Backoffice RMA workflows, configurable return reasons, exchanges, restocking, and store-credit or payment refunds. |
| **Click & Collect / Local Pickup** *(custom)* | Built-in **Click & Collect** (Simple & Advanced Modes) | Configure store/warehouse pickup locations, hours, and instructions with checkout fulfillment-mode switching. |
| **Order Properties & Secure Properties** | `ExtendedData` + server-only `ProtectedExtendedData` | `ProtectedExtendedData` is stripped from all public storefront DTOs and rendered read-only in Backoffice. |
| **Print & Export Templates** | **Document Templates** (`IOrderDocumentRenderer`, `IOrderExportRenderer`) | Built-in PDF Invoices, Packing Slips, Pick Lists, and CSV/XML order exports. |
| **Audit Trail & M2M API Access** *(custom)* | Built-in [Compliance Audit Trail](../store-configuration/audit-trail.md) & **M2M Admin API Keys** | Domain-wide automatic audit logging (~7-year default retention, sensitive-field redaction) plus scoped, store-bound M2M API keys. |
| **Umbraco Commerce Checkout** | Built-in Zero-CDN `/checkout` + **30 Storefront Widgets** (13 Web Components + 17 overridable Razor Widgets) | Self-hosted Lit components + SSR Razor widgets with Razor slot injection and 28-language/RTL localization—no extra checkout add-on needed. |
| **`Umbraco.Commerce.uSync` / `Deploy`** | `Umbraco.Community.Merchello.uSync` & `Umbraco.Community.Merchello.Deploy` | Deterministic zero-PII/zero-secret config sync plus built-in Backoffice **Developer → Config Sync** dry-run diff UI. |
| **`Umbraco.Commerce.Testing`** | `Umbraco.Community.Merchello.Testing` | Fluent builders (`StoreBuilder`, `ProductBuilder`, `BasketBuilder`, `InvoiceBuilder`, `CustomerBuilder`) + SQLite `InMemoryMerchelloTestHost`. |
| **EU Gateways (Buckaroo, Nets, Opayo, Kustom, Klarna, Mollie, Quickpay, TrueLayer)** | All **18** shipped built-in | Zero separate paid gateway NuGet packages to track or license. |
| **Backoffice UI Extensions** | `merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction` | Formal Umbraco Backoffice extension manifest types registered via `umbraco-package.json` or `umbExtensionsRegistry`. |

## Merchant Setup Checklist

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-stores</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Multi-Store Directory](../assets/screenshots/backoffice-stores-list.png){ loading=lazy }

<figcaption><strong>Unlimited Multi-Store Without Per-Domain Licenses:</strong> Run UK, EU, US, and B2B stores from one Umbraco install.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-config-sync/edit/config-sync</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Environment Config Sync](../assets/screenshots/backoffice-config-sync.png){ loading=lazy }

<figcaption><strong>Agency DevOps Included:</strong> Deterministic zero-secret JSON, <code>uSync</code>, and Umbraco Deploy config sync out of the box.</figcaption>
</figure>
</div>

1. **Install Merchello** (`dotnet add package Umbraco.Community.Merchello --version 2.*` for Umbraco 17 LTS, or `3.*` / `4.*` for Umbraco 18 / 19) and complete the first-run **Setup Wizard** in **Merchello → Overview** (or **Store Settings**).
2. **Create Additional Stores (if multi-store):** Open **Merchello → Stores** to add regional stores, bind domains/path prefixes/Umbraco roots, and click **Settings** or **Customize Checkout** to configure per-store currencies, gross/net tax flags, and checkout themes.
3. **Configure Markets & Price Lists:** Under **Catalog & Marketing → Markets & Price Lists**, define country groups, exact fixed per-currency prices using the built-in Product Picker, and B2B member-group or segment price lists.
4. **Enable Payment, Shipping, Tax, Search & Review Providers:** Enable your regional gateways (e.g., Mollie, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, Stripe) and providers under **Merchello → Configuration → Providers** (globally or as per-store overrides).
5. **Import Catalog, Customers & Reviews:** Use **Catalog & Marketing → Import & Export** (DataSync) to bulk-import products, variants, customers, and reviews cleanly via CSV or custom `IImportSourceAdapter`.

!!! tip "Keep CMS-Node Products If You Want"
    If your existing site stores products on Umbraco Document Types and you want to migrate gradually, implement `IProductAdapter` and `IProductPricingResolver` to resolve live catalog snapshots directly from Umbraco content without moving your catalog on day one.

## Developer Quick Comparison (C#)

```csharp
using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;

// Custom composable discount rule in Merchello (auto-discovered via ExtensionManager)
public sealed class VipDomainRuleProvider : IDiscountRuleProvider
{
    public string Alias => "vip-email-domain";
    public string DisplayName => "VIP Email Domain";
    public string Description => "Matches customers whose email ends with a configured VIP domain.";
    public IReadOnlyList<string> SettingKeys => ["domain"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        var domain = context.Settings.TryGetValue("domain", out var v) ? v?.Trim() : null;
        var matched = !string.IsNullOrWhiteSpace(domain) &&
            (context.DiscountContext.CustomerEmail?.EndsWith($"@{domain}", StringComparison.OrdinalIgnoreCase) ?? false);
        return matched
            ? DiscountRuleEvaluationResult.Match(context.CandidateLineItems)
            : DiscountRuleEvaluationResult.Fail($"Requires @{domain} email.");
    }
}
```

## Related Guides

- [Multi-Store Overview & Backoffice Setup](../global-commerce/multi-store.md)
- [Multi-Store Storefront, Routing & Checkout](../global-commerce/multi-store-storefront.md)
- [Markets & Fixed Price Lists](../global-commerce/markets-and-price-lists.md)
- [Config Sync, uSync & Deploy](../extending/config-sync-and-devops.md)
- [Automated Testing with Merchello.Testing](../extending/automated-testing.md)
