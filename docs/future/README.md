# Planned Features & Roadmap Blueprints

Condensed, zero-design-loss architectural specifications for unbuilt (or partially scaffolded) Merchello features targeted for **Merchello 4.x (`v19/main` — Umbraco v19 / .NET 11)**. Every spec verifies what database tables, models, or primitives already exist in `src/` versus what remains to be built.

| Spec | Target | Current Codebase Status | Summary |
| --- | --- | --- | --- |
| [v19-enterprise-roadmap.md](v19-enterprise-roadmap.md) | **4.x (Umbraco v19 / .NET 11)** | **Unbuilt** (builds on `2.x` baseline including manual capture, webhook reconciliation, tax exemptions, clustered job guards, basket cleanup, and inventory movement ledger) | Master enterprise backend roadmap (30 capabilities across Multi-Store/Markets/Tax-Inclusive/i18n, Catalog, Inventory/POs/BOPIS, Drafts/Labels/PDFs, Bulk/Tiered Discounts & Store Credit, RBAC, GDPR, B2B, Fraud, Reporting, M2M/Headless APIs, and Workflow Automation) |
| [audit-trail.md](audit-trail.md) | **4.x (Umbraco v19 / .NET 11)** | **DB & models exist** (`AuditTrailEntry`, `AuditAction`, `merchelloAuditTrailEntries`); services/handlers/API/UI unbuilt | Compliance-grade immutable audit log built on Merchello notifications |
| [checkout-htmx-modernization.md](checkout-htmx-modernization.md) | **Exploratory / Deferred** | **Unbuilt** (current checkout is self-hosted Light-DOM Lit + TypeScript) | Server-driven checkout exploration using HTMX + OOB swaps + targeted TypeScript |
| [customer-account-portal.md](customer-account-portal.md) | **4.x (Umbraco v19 / .NET 11)** | **Partial DB** (`CustomerAddress`, `merchelloCustomerAddresses`); saved payment methods already live; portal API/UI unbuilt | Member-authenticated self-service backend APIs (orders, addresses, profile, saved cards) |
| [gift-cards.md](gift-cards.md) | **4.x (Umbraco v19 / .NET 11)** | **DB & models exist** (`GiftCard`, `GiftCardTransaction`, enums); services/API/checkout/UI unbuilt | Digital, physical, and store-credit gift cards with ledger transactions & partial redemption |
| [product-search.md](product-search.md) | **4.x (Umbraco v19 / .NET 11)** | **Partial DB** (`SearchProviderSetting`, `merchelloSearchProviderSettings`); provider/indexing/query/UI unbuilt | Pluggable search (`ISearchProvider`) with built-in Examine/Lucene + Algolia/Elasticsearch support |
| [rate-limiting-v2.md](rate-limiting-v2.md) | **4.x (Umbraco v19 / .NET 11)** | **Partial implementation** (`IRateLimiter` / `AtomicRateLimiter` + ASP.NET Core `"downloads"` policy exist); global config-driven middleware unbuilt | Centralized config-driven HTTP rate limiting middleware, response headers, and monitoring |
| [returns-rma.md](returns-rma.md) | **4.x (Umbraco v19 / .NET 11)** | **DB & models exist** (`Return`, `ReturnLineItem`, `ReturnReason`, enums); services/API/UI unbuilt | Self-service & admin RMA workflow with restocking, refunds, and exchanges |
| [subscriptions.md](subscriptions.md) | **4.x (Umbraco v19 / .NET 11)** | **DB & models exist** (`Subscription`, `SubscriptionInvoice`, `ProductRoot` subscription fields) + Vaulted Payments live; provider billing/service/webhooks/UI unbuilt | Provider-managed recurring billing (Stripe, PayPal, Braintree) driven by payment webhooks |

See also the public [Planned Features](../documentation/planned/planned-features.md) overview.
