# Merchello AI

Native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) integration for **Merchello** on Umbraco v17+.

## What's Included

- **Backend Entity Adapters (`IAIEntityAdapter`)** for Merchello Products (with Product Type subtypes), Orders, Customer Segments, Discounts, Emails, and Upsells, paired automatically with the native frontend `uaiEntityAdapter` manifests shipped in `Umbraco.Community.Merchello`.
- **Permission-Gated AI Tools (`AIToolBase` — 25 tools across 7 scopes)** for Umbraco.AI Copilot & Agents:
  - **22 read-only tools** covering multi-store directory (`ListStoresTool`), regional Markets (`ListMarketsTool`), store overview, sales analytics, product search/details, stock alerts, order search/details, Gift Cards (`GetGiftCardTool`, `SearchGiftCardsTool`), B2B Draft Orders (`GetDraftOrderTool`, `SearchDraftOrdersTool`), Subscriptions (`SearchSubscriptionsTool`), customer search/details, discounts, abandoned checkouts, setup status, provider overview (with secrets masked), DataSync overview, and store health checks.
  - **3 guarded Backoffice staging tools** (`StageStoreSetupTool`, `StageProductImportTool`, `StageProviderHandoffTool`) that share Merchello's built-in MCP proposal & DataSync staging guardrails — staging diff previews or zero-secret handoff links for explicit human approval in Umbraco Backoffice while hard-rejecting secrets on input.
  - Every tool supports optional `storeKey` / `storeId` scoping and verifies `Merchello.Section` access, per-store User Group access, and the matching granular Umbraco User Group permission verb (`Merchello.Catalog.Read`/`Write`, `Merchello.Orders.Read`, `Merchello.Customers.Read`, `Merchello.Discounts.Read`, `Merchello.Reports.Read`, `Merchello.Settings.Read`/`Write`, `Merchello.Providers.Manage`) via `IMerchelloAIToolAuthorizer`.
- **7 Tool Scopes (`AIToolScopeBase`):** `merchello-catalog-read`, `merchello-orders-read`, `merchello-customers-read`, `merchello-analytics-read`, `merchello-discounts-read`, `merchello-setup-read`, and `merchello-setup-stage`, so administrators can grant fine-grained read-only or guarded-staging tool access per agent or prompt.
- **Merchello Commerce Knowledge Set (`AIKnowledgeSetBase`)** providing built-in domain context for Merchello's data model, pricing, multi-currency, variants, options, orders, SEO conventions, guarded setup workflows, and zero-secret provider handoff rules.

## Version Compatibility

| `Umbraco.Community.Merchello.AI` | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` | `[17.9.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |

## Installation

Install `Umbraco.Community.Merchello.AI` matching your Merchello major version alongside `Umbraco.Community.Merchello` and `Umbraco.AI` (plus `Umbraco.AI.Prompt` and/or `Umbraco.AI.Agent.Copilot` as desired):

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet add package Umbraco.AI --version 17.*
dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0

# Umbraco 18 (Merchello v3)
dotnet add package Umbraco.AI --version 18.*
dotnet add package Umbraco.Community.Merchello.AI --version 3.4.0
```

No extra startup registration is required. `MerchelloAIComposer` automatically registers the adapters and authorization services via Umbraco's `IComposer` discovery, and Umbraco.AI auto-discovers the tools, scopes, and knowledge set.

Full documentation: [Umbraco.AI Integration](https://YodasMyDad.github.io/Merchello/ai/umbraco-ai/).
