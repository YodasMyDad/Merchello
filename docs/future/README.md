# Planned Features & `4.x` Roadmap Blueprints

Condensed architectural specs for unbuilt Merchello capabilities targeting **`4.x` (`v19/main`, Umbraco v19 / .NET 11)**. All Pre-v19 Umbraco Commerce parity features (`P1`–`P7`: Multi-Store, Markets/Price Lists, Gross Pricing, Multi-Language, Subscriptions, Bundles, Gift Cards, Draft Orders, Account Portal & Drop-In Widgets, Composable Discounts, Custom Statuses/Documents, Headless Catalog & Search, Config Sync/`uSync`/`Deploy`/`Testing`, 17 Payment Gateways, Built-In MCP, `Umbraco.AI`, `Umbraco.Automate`) are **shipped in `2.x`/`3.x`** and documented under [docs/internal/](../internal/architecture.md) and [docs/documentation/](../documentation/index.md).

| Blueprint | Target | Current Codebase Status | Summary |
| --- | --- | --- | --- |
| [v19-enterprise-roadmap.md](v19-enterprise-roadmap.md) | **`4.x` (`v19/main`)** | Unbuilt (15 full capabilities + 2 partial remainders + incremental `2.x`/`3.x` polish items) | Post-parity enterprise differentiators: Deep Financial Reports, Catalog/Order Ops, Backorders, Smart Collections, Extended Inventory/Cycle Counts, Purchase Orders, BOPIS/Local Delivery, Carrier Labels/Tracking, Store Credit Wallet, Fraud Engine, M2M Admin API Keys, Waitlist, CAPI, Enterprise B2B, DDP Landed Cost |
| [returns-rma.md](returns-rma.md) | **`4.x` (`v19/main`)** | DB tables, models, GDPR/Merge & `GiftCardTransaction.ReturnId` hooks exist; factory/service/API/UI unbuilt | Self-service & staff RMA workflow with condition grading, restocking, refunds, exchanges, and store credit |
| [audit-trail.md](audit-trail.md) | **`4.x` (`v19/main`)** | DB table, models & `AuditTrailEntryFactory` active (MCP, Privacy, Merge); domain handler/API/UI unbuilt | Domain-wide compliance audit stream driven by notifications with Backoffice viewer & exports |
| [rate-limiting-v2.md](rate-limiting-v2.md) | **`4.x` (`v19/main`)** | Bounded `AtomicRateLimiter` (`50k`), 3 ASP.NET policies & 27+ call sites exist; centralized middleware/metrics/Redis unbuilt | Config-driven global HTTP rate-limiting middleware, RFC 6585 headers, telemetry, and Redis backend |

See also the public [Roadmap & Shipped Features](../documentation/planned/planned-features.md) page.
