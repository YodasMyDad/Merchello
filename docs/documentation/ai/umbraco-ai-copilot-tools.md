---
title: Copilot Tools, Scopes & Knowledge Set
description: Complete reference for all 25 Merchello Umbraco.AI Copilot tools, 7 RBAC tool scopes, multi-store filtering, guarded Backoffice staging tools, and MerchelloKnowledgeSet.
---

# Copilot Tools, Scopes & Knowledge Set

Installing `Umbraco.Community.Merchello.AI` equips Umbraco.AI Copilot and custom Umbraco.AI Agents with **25 commerce tools** (22 read-only + 3 guarded Backoffice staging tools) grouped into **7 granular tool scopes**, plus the built-in **`MerchelloKnowledgeSet`** (`id: "merchello"`). Every tool supports optional `storeKey` / `storeId` scoping and enforces live Umbraco User Group per-store access.

Because Merchello's read scopes are not locked to a single entity type, editors can ask Copilot commerce questions from **any** Umbraco workspace—for example, looking up best-selling products or active discount codes while authoring a CMS campaign landing page.

## Authorization & RBAC Enforcement

Every tool invocation is authorized at runtime by `IMerchelloAIToolAuthorizer` against the **live Umbraco Backoffice user**:

1. **Section Check:** Confirms the user has access to `Merchello.Section`.
2. **Granular Capability Check:** Confirms the user's Umbraco User Groups grant the exact `Merchello.*` permission verb required by that tool (via `IMerchelloPermissionEvaluator`).
3. **Cross-Entity Field Pruning:** Tools that join across domains check secondary permissions too—for example, `merchello_get_customer` checks `Merchello.Orders.Read` before populating `recentOrders`.
4. **Scoped DI Per Call:** All tools are singletons in Umbraco.AI and create a fresh `IServiceScope` per invocation to resolve `IMerchelloAIToolAuthorizer` and Merchello domain services safely.

## Tool Scopes & Complete Tool Reference (25 Tools / 7 Scopes)

### Read-Only Commerce Scopes (22 Tools)

| Scope ID | Required Permission | Tool ID | Purpose |
| --- | --- | --- | --- |
| `merchello-analytics-read` | `Merchello.Reports.Read` or `Merchello.Settings.Read` | `merchello_get_store_overview` | Store KPIs, currency, today's order counts, outstanding/overdue balances |
| `merchello-analytics-read` | `Merchello.Reports.Read` | `merchello_get_sales_analytics` | Gross sales, returning customer rate, fulfilled/total orders over a date window |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_search_products` | Search products by keyword, collection, product type, or availability |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_get_product` | Detailed `ProductRoot`, variants, options, pricing, and stock summary |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_get_stock_alerts` | Tracked product variants at or below their effective low-stock threshold |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_get_datasync_overview` | Recent DataSync import/export sessions and run status |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_search_orders` | Search invoices/orders by invoice number, customer, status, or date range |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_get_order` | Full invoice/order breakdown with payment status, shipments, and line items |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_get_abandoned_checkouts` | List abandoned checkouts with recovery stage and basket totals |
| `merchello-customers-read` | `Merchello.Customers.Read` | `merchello_search_customers` | Search non-anonymized customers by name, email, or tag |
| `merchello-customers-read` | `Merchello.Customers.Read` *(+ `Orders.Read` for orders)* | `merchello_get_customer` | Customer profile, tags, flags, lifetime spend, segments, and optional recent orders |
| `merchello-discounts-read` | `Merchello.Discounts.Read` | `merchello_get_discounts` | List discounts by status/method with rules, schedule, and usage counts |
| `merchello-setup-read` | `Merchello.Settings.Read` | `merchello_get_setup_status` | Store onboarding completeness (currency, tax, shipping, payments, catalog) |
| `merchello-setup-read` | `Merchello.Settings.Read` | `merchello_get_health_checks` | Runs Merchello health checks and surfaces actionable warnings/errors |
| `merchello-setup-read` | `Merchello.Settings.Read` or `Merchello.Providers.Manage` | `merchello_get_providers_overview` | Configured payment, shipping, tax, and fulfilment providers *(secrets masked)* |
| `merchello-setup-read` | `Merchello.Settings.Read` | `merchello_list_stores` | List active stores, currencies, default flags, and domain bindings (Multi-Store) |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_list_markets` | List regional Markets, country assignments, currencies, and rounding rules |
| `merchello-discounts-read` | `Merchello.Discounts.Read` | `merchello_get_gift_card` | Look up a Gift Card's balance, status, and transaction ledger |
| `merchello-discounts-read` | `Merchello.Discounts.Read` | `merchello_search_gift_cards` | Search Gift Cards by code, status, type, or customer |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_get_draft_order` | Inspect a B2B Draft Order / Quote with line items, expiration, and payment link status |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_search_draft_orders` | Search Draft Orders by status, customer, or reference number |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_search_subscriptions` | Search recurring Subscriptions by status, provider, plan, or customer |

### Opt-In Guarded Staging Scope (3 Tools)

The `merchello-setup-stage` scope is separated from read scopes so administrators can explicitly decide which Umbraco.AI agents may propose configuration or catalog changes. Every tool delegates to Merchello's `IMcpProposalService` / `IDataSyncService` with `CredentialKind = "copilot"`, inheriting all **10 MCP write guardrails**:

| Scope ID | Required Permission | Tool ID | Guarded Workflow |
| --- | --- | --- | --- |
| `merchello-setup-stage` | `Merchello.Settings.Write` | `merchello_stage_store_setup` | Stages store settings, tax groups, warehouses, or flat-rate shipping into a `Pending` Backoffice Proposal with before/after diff preview and typed confirmation (`APPLY SETUP`). |
| `merchello-setup-stage` | `Merchello.Catalog.Write` | `merchello_stage_product_import` | Stages structured products or CSV rows into a validated, uncommitted `DataSyncSession` for review and one-click Commit/Revert in **Merchello > Import & Export**. |
| `merchello-setup-stage` | `Merchello.Providers.Manage` | `merchello_stage_provider_handoff` | Hard-rejects any secret/API key in tool input; stages non-sensitive provider fields and returns a Backoffice Handoff link where the merchant enters credentials directly into encrypted storage. |

!!! warning "Secrets are hard-rejected in Copilot chat"
    Never paste Stripe keys, PayPal secrets, carrier tokens, or SMTP passwords into Copilot. If an agent passes a sensitive key or credential pattern to `merchello_stage_provider_handoff`, Merchello rejects the call immediately before anything touches proposals or audit logs.

## Merchello Commerce Knowledge Set

`MerchelloKnowledgeSet` (`id: "merchello"`, display name **Merchello Commerce**) is auto-discovered by Umbraco.AI and delivers four focused reference modules on demand to Prompts and Copilot:

1. **`catalog-and-variants`** — `ProductRoot` vs `Product` variants, `IsVariant = true` vs add-on options (`IsVariant = false`), digital products, TipTap HTML and SEO length guidelines (`pageTitle` 50–60 chars, `metaDescription` 140–160 chars).
2. **`orders-payments-fulfilment`** — Relationship between `Invoice` (financial record + `Source`), multi-warehouse `Order`s, `IPaymentService.CalculatePaymentStatus()` single source of truth, and stock reserve/allocate/release lifecycle.
3. **`pricing-currency-promotions`** — Store vs presentment currency, locked `PricingExchangeRate` at invoice creation, discount methods/categories/lifecycle, upsell placements, and email templates.
4. **`setup-datasync-and-mcp-handoff`** — Zero-secret handoff rules, human-in-the-loop proposal diff reviews, DataSync staging sessions, and the Store Settings single-owner model.

## Configuring Tool Scopes in Umbraco.AI

1. Open the **AI** section in Umbraco Backoffice and edit your **Copilot** or custom **Agent**.
2. Under **Tool Scopes**, enable the read scopes appropriate for that agent (for example, `Merchello Catalog (Read)` and `Merchello Analytics (Read)` for merchandisers).
3. Only enable **`Merchello Setup & Import (Staged)`** (`merchello-setup-stage`) on agents used by store administrators who have `Merchello.Settings.Write`, `Merchello.Catalog.Write`, or `Merchello.Providers.Manage`.
4. Attach the **`Merchello Commerce`** knowledge set so the agent understands Merchello's domain terminology without manual prompt engineering.

## Related Guides

- [Umbraco.AI Overview & Installation](umbraco-ai.md)
- [Entity Adapters & Prompts](umbraco-ai-entity-adapters.md)
- [Built-In MCP Server & 10 Guardrails](mcp-server.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
