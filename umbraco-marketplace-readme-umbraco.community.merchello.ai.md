# Merchello AI

Native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) integration for **Merchello** on Umbraco v17 LTS & v18.

## What's Included

- **6 Backend Entity Adapters (`IAIEntityAdapter`):** Products (with Product Type subtypes), Orders, Customer Segments, Discounts, Emails, and Upsells, paired automatically with frontend `uaiEntityAdapter` manifests shipped in `Umbraco.Community.Merchello`.
- **25 Permission-Gated AI Tools (`AIToolBase`) across 7 Scopes** for Umbraco.AI Copilot & Agents:
  - **22 read-only tools:** multi-store directory (`ListStoresTool`), regional Markets (`ListMarketsTool`), store overview, sales analytics, product search/details, stock alerts, order search/details, Gift Cards (`GetGiftCardTool`, `SearchGiftCardsTool`), B2B Draft Orders (`GetDraftOrderTool`, `SearchDraftOrdersTool`), Subscriptions (`SearchSubscriptionsTool`), customer search/details, discounts, abandoned checkouts, setup status, masked provider overview, DataSync overview, and store health checks.
  - **3 guarded Backoffice staging tools** (`StageStoreSetupTool`, `StageProductImportTool`, `StageProviderHandoffTool`): share Merchello's MCP proposal & DataSync staging guardrails — staging diff previews or zero-secret handoff links for human approval in Backoffice while hard-rejecting secrets on input.
  - **Store & RBAC enforcement:** Every tool supports optional `storeKey` / `storeId` scoping and verifies `Merchello.Section` access, per-store User Group access, and granular permission verbs (`Merchello.Catalog.Read`/`Write`, `Merchello.Orders.Read`, `Merchello.Customers.Read`, `Merchello.Discounts.Read`, `Merchello.Reports.Read`, `Merchello.Settings.Read`/`Write`, `Merchello.Providers.Manage`) via `IMerchelloAIToolAuthorizer`.
- **7 Tool Scopes (`AIToolScopeBase`):** `merchello-catalog-read`, `merchello-orders-read`, `merchello-customers-read`, `merchello-analytics-read`, `merchello-discounts-read`, `merchello-setup-read`, and `merchello-setup-stage`.
- **Merchello Commerce Knowledge Set (`AIKnowledgeSetBase`):** built-in domain context for Merchello's data model, pricing, multi-currency, variants, options, orders, SEO conventions, guarded setup workflows, and zero-secret provider handoff rules.

## Version Compatibility

| `Umbraco.Community.Merchello.AI` | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` | `[17.9.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |

## Installation

Install matching major versions alongside `Umbraco.Community.Merchello` and `Umbraco.AI` (plus `Umbraco.AI.Prompt` / `Umbraco.AI.Agent.Copilot` as needed):

```bash
# Umbraco 17 LTS (Merchello 2.x)
dotnet add package Umbraco.AI --version 17.*
dotnet add package Umbraco.Community.Merchello.AI --version 2.*

# Umbraco 18 (Merchello 3.x)
dotnet add package Umbraco.AI --version 18.*
dotnet add package Umbraco.Community.Merchello.AI --version 3.*
```

Zero startup wiring required — `MerchelloAIComposer` registers adapters and authorization via Umbraco `IComposer` discovery, and Umbraco.AI auto-discovers all tools, scopes, and the knowledge set.

Full documentation: [Umbraco.AI Integration](https://YodasMyDad.github.io/Merchello/ai/umbraco-ai/).
