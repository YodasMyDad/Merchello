# Backoffice Overview

Merchello registers a dedicated **Merchello** section inside the Umbraco v17 backoffice built with TypeScript, Lit web components, Umbraco UI (`@umbraco-ui`), and Vite.

## Navigation Structure

Clicking the **Merchello** root node opens **Store Configuration** (currency, store info, countries/regions, product rendering, email/checkout settings) and the **Seed Data** installer when enabled and not yet installed. The **Health Checks** dashboard is registered at the section level.

| Tree Item | Children / Views | Purpose |
| --- | --- | --- |
| **Orders** | `Outstanding`, `Abandoned Checkouts` | View/edit invoices and orders, process payments/refunds/cancellations, manage shipments, release Supplier Direct orders, export data, track unpaid balances and abandoned cart recovery |
| **Products** | `Upsells`, `Import & Export` | Manage product roots, variants, add-on options, pricing, stock, digital files, Element Type properties, upsell rules & analytics, and Shopify-format CSV sync |
| **Customers** | `Customers`, `Segments` | Customer directory, order history, statements, tags, and manual or criteria-based segments |
| **Collections** / **Filters** / **Product Types** | — | Catalog merchandising, faceted search filter groups/values, and product classifications |
| **Product Feed** | — | Google Shopping product and promotions XML feeds and custom value resolvers |
| **Analytics** | — | Revenue summaries, order trends, AOV, and product/country breakdowns |
| **Discounts** | — | Promotional and automatic discounts, BOGO, free shipping, eligibility rules, and usage tracking |
| **Suppliers** / **Warehouses** | — | Supplier records, warehouse locations, service regions, shipping options, weight tiers, postcode rules, and stock priority |
| **Emails** | — | Topic-to-MJML email configurations, token browser, live previews, and test sends |
| **Providers** | `Payments`, `Shipping`, `Tax`, `Fulfilment`, `Exchange Rates`, `Address Lookup` | Configure built-in and custom providers in one workspace |
| **Webhooks** | — | Outbound webhook subscriptions, HMAC signing, URL ping/test, and delivery logs |
| **Notifications** | — | Live explorer of discovered Merchello notifications and registered handler priorities |

### Built-In Providers Available in **Providers**

- **Payments (10):** Manual, Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay (including payment links, saved methods, connection tests, and webhook simulation)
- **Shipping (6):** Flat Rate, UPS, FedEx, DHL Express, EasyPost, Shipmondo (live carrier rates + warehouse markups/exclusions)
- **Tax (4):** Manual (tax groups, regional rates, shipping tax overrides), Avalara AvaTax, Stripe Tax, TaxJar
- **Fulfilment (2):** ShipBob, Supplier Direct (with sync/webhook log monitoring and connection tests)
- **Exchange Rates (1):** Frankfurter (ECB rates)
- **Address Lookup (1):** getAddress.io

## Content Property Editors & Presence

- **Umbraco Property Editors:** Six picker editors (`Product Picker`, `Collection Picker`, `Product Type Picker`, `Filter Group Picker`, `Filter Value Picker`, `Google Shopping Category Picker`) let editors reference Merchello entities directly on Umbraco document types.
- **Real-time Editing Presence:** SignalR presence tracking (`MerchelloPresenceHub`) displays who is actively viewing or editing an entity in the backoffice.

## Extending the Backoffice

- **Umbraco Manifests:** Merchello registers sections, trees, routable workspaces, workspace views, modals, dashboards, and property editors through standard Umbraco v17 manifests (`src/Merchello/Client/src/*/manifest.ts`). Custom extensions follow standard Umbraco v17 patterns.
- **Merchello Actions:** Add custom contextual actions (server-side handlers or custom Lit sidebars/downloads) via [`IMerchelloAction`](../advanced/actions-system.md).
- **UI Conventions:** See the internal [Backoffice UI/UX Guide](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/backoffice-ui.md) for Umbraco/UUI primitive rules, `umb-property` dataset wiring, status badge contrast, and manifest casing (`pathname` vs `pathName`).

## Related Topics

- [Health Checks](../health-checks/health-checks.md)
- [Actions System](../advanced/actions-system.md)
- [Admin API Reference](../api/admin-api.md)
