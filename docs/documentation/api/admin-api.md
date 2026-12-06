# Admin API Overview

The Admin API powers the Merchello backoffice UI and exposes full store management under `/umbraco/api/v1`.

> **Note:** Most site builders do not call these endpoints directly. Use the interactive Swagger UI documented in [OpenAPI / Swagger Documentation](openapi-swagger.md) for exact request/response schemas and live testing.

---

## Authentication

All Admin API controllers inherit from `MerchelloApiControllerBase` (`[BackOfficeRoute("api/v{version:apiVersion}")]`, `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]`, `[MapToApi("merchello")]`) and declare `[ApiVersion("1.0")]`.

- Uses Umbraco Management API authentication (OpenIddict OAuth 2.0 Bearer tokens / authenticated backoffice user session).
- Returns `401 Unauthorized` when unauthenticated and `403 Forbidden` when the user lacks **Merchello** section (`Merchello.Section`) access.
- For headless/external automation (ERP, PIM, B2B portals), authenticate via an Umbraco API user belonging to a group with **Merchello** section access to obtain a Bearer token.

---

## API Areas

| Area | Route prefix(es) under `/umbraco/api/v1` | Capabilities |
| --- | --- | --- |
| **Orders & Shipments** | `/orders/*`, `/shipments/*` | Query, create manual orders, edit/preview invoices, apply discounts, cancel, add notes, batch-mark paid, export CSV rows (`POST /orders/export`), manage shipments, release explicit-release fulfilment (`POST /orders/{orderId}/fulfillment/release`) |
| **Payments & Links** | `/invoices/{id}/payments*`, `/payments/*`, `/payment-links*`, `/saved-payment-methods/*` | Payment status, manual payments, refund preview & processing, payment link lifecycle, customer vaulted methods |
| **Products & Filters** | `/products*`, `/products/types*`, `/products/collections*`, `/filter-groups*`, `/filters*` | Product root & variant CRUD, options/add-ons, types, collections, filter groups, shipping exclusions |
| **Product Feeds & Sync** | `/product-feeds*`, `/product-sync/*` | Google Shopping XML feed configuration and Shopify-format CSV import/export runs with issue tracking |
| **Customers & Segments** | `/customers*`, `/customer-segments*` | Customer CRUD, tags, outstanding balances, PDF statements, manual & automated segments |
| **Discounts & Upsells** | `/discounts*`, `/upsells*`, `/abandoned-checkouts*` | Discount rules/codes/metrics, pre- & post-purchase upsell rules/analytics, abandoned checkout inspection & recovery resend |
| **Shipping, Warehouses & Tax** | `/warehouses*`, `/suppliers*`, `/shipping-options*`, `/shipping-costs*`, `/shipping-weight-tiers*`, `/shipping-postcode-rules*`, `/tax-groups*`, `/shipping-tax-overrides*` | Warehouses, service regions, suppliers, flat-rate shipping tiers/postcode rules, tax groups/rates, regional shipping tax overrides |
| **Providers** | `/payment-providers*`, `/shipping-providers*`, `/tax-providers*`, `/fulfilment-providers*`, `/exchange-rate-providers*`, `/address-lookup-providers*` | Install, configure, toggle, test connections, inspect sync logs, and simulate payment/fulfilment webhooks |
| **Email & Webhooks** | `/emails*`, `/webhooks*` | Email template config, topics/tokens/attachments, preview & test send; outbound webhook subscriptions & deliveries (see [Webhook API](webhook-api.md)) |
| **Reporting & Settings** | `/reporting/*`, `/settings*`, `/countries*` | Sales summaries, time-series & AOV analytics, store configuration, country/region lookups |
| **Platform & Dev Tools** | `/actions*`, `/health-checks*`, `/ucp-test/*`, `/notifications`, `/seed-data/*`, `/ping` | Custom [Merchello Actions](../advanced/actions-system.md) (server-side, sidebar, download), store health checks, UCP flow test runner, notification/handler priority introspection, seed data install, connectivity ping |

---

## When to Use the Admin API

Use the [Storefront API](storefront-api.md) and [Checkout API](checkout-api.md) for shopper-facing experiences. Use the Admin API when building:

- Custom B2B portals managing orders, statements, or customers outside Umbraco
- Scheduled automation (bulk catalog updates, CSV exports, sync jobs)
- ERP / PIM / warehouse integrations
- Custom reporting dashboards
