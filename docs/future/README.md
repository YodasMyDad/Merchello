# Planned Features & Roadmap Blueprints

Condensed, zero-design-loss architectural specifications for unbuilt (or partially scaffolded) Merchello features. Every spec verifies what database tables, models, or primitives already exist in `src/` versus what remains to be built.

| Spec | Current Codebase Status | Summary |
| --- | --- | --- |
| [audit-trail.md](audit-trail.md) | **DB & models exist** (`AuditTrailEntry`, `AuditAction`, `merchelloAuditTrailEntries`); services/handlers/API/UI unbuilt | Compliance-grade immutable audit log built on Merchello notifications |
| [checkout-htmx-modernization.md](checkout-htmx-modernization.md) | **Unbuilt** (current checkout is Razor + Alpine.js ES modules) | Pixel-identical server-driven checkout refactor using HTMX + OOB swaps + targeted TypeScript |
| [customer-account-portal.md](customer-account-portal.md) | **Partial DB** (`CustomerAddress`, `merchelloCustomerAddresses`); saved payment methods already live; portal API/UI unbuilt | Member-authenticated self-service API (orders, addresses, profile, saved cards) |
| [gift-cards.md](gift-cards.md) | **DB & models exist** (`GiftCard`, `GiftCardTransaction`, enums); services/API/checkout/UI unbuilt | Digital, physical, and store-credit gift cards with ledger transactions & partial redemption |
| [product-search.md](product-search.md) | **Partial DB** (`SearchProviderSetting`, `merchelloSearchProviderSettings`); provider/indexing/query/UI unbuilt | Pluggable search (`ISearchProvider`) with built-in Examine/Lucene + Algolia/Elasticsearch support |
| [rate-limiting-v2.md](rate-limiting-v2.md) | **Partial implementation** (`IRateLimiter` / `AtomicRateLimiter` + ASP.NET Core `"downloads"` policy exist); global config-driven middleware unbuilt | Centralized config-driven HTTP rate limiting middleware, response headers, and monitoring |
| [returns-rma.md](returns-rma.md) | **DB & models exist** (`Return`, `ReturnLineItem`, `ReturnReason`, enums); services/API/UI unbuilt | Self-service & admin RMA workflow with restocking, refunds, and exchanges |
| [subscriptions.md](subscriptions.md) | **DB & models exist** (`Subscription`, `SubscriptionInvoice`, `ProductRoot` subscription fields) + Vaulted Payments live; provider billing/service/webhooks/UI unbuilt | Provider-managed recurring billing (Stripe, PayPal, Braintree) driven by payment webhooks |

See also the public [Planned Features](../documentation/planned/planned-features.md) overview.
