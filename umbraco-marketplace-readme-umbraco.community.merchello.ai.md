# Merchello AI

Native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) integration for **Merchello** on Umbraco v17 LTS, v18 & v19.

## What's Included

- **8 Backend Entity Adapters (`IAIEntityAdapter`):** Products (with Product Type subtypes), Orders (including custom order sub-statuses), Returns (RMA), Subscriptions, Customers, Discounts, Emails, and Upsells, paired automatically with frontend `uaiEntityAdapter` manifests shipped in `Umbraco.Community.Merchello`.
- **3 Native Context Resource Types (`AIContextResourceTypeBase`):** Attach live **Merchello Store** (`merchello-store`), **Merchello Product** (`merchello-product`), and **Merchello Collection** (`merchello-collection`) grounding resources inside **AI > Contexts** using native searchable Merchello pickers (`StorePicker`, `ProductRootPicker`, `CollectionPicker`) with live RBAC enforcement and `<untrusted>` / secret-redacted Markdown formatting.
- **28 Permission-Gated AI Tools (`AIToolBase`) across 7 Scopes** for Umbraco.AI Copilot & Agents:
  - **25 read-only tools:** multi-store directory (`ListStoresTool`), regional Markets (`ListMarketsTool`), store overview, sales analytics, product search/details, stock alerts, order search/details, Returns/RMA (`GetReturnTool`, `SearchReturnsTool`), Gift Cards (`GetGiftCardTool`, `SearchGiftCardsTool`), B2B Draft Orders (`GetDraftOrderTool`, `SearchDraftOrdersTool`), Subscriptions (`GetSubscriptionTool`, `SearchSubscriptionsTool`), customer search/details, discounts, abandoned checkouts, setup status, masked provider overview, DataSync overview, and store health checks.
  - **3 guarded Backoffice staging tools** (`StageStoreSetupTool`, `StageProductImportTool`, `StageProviderHandoffTool`): share Merchello's MCP proposal & DataSync staging guardrails — staging diff previews or zero-secret handoff links for human approval in Backoffice while hard-rejecting secrets on input. Requires Store MCP write proposals enabled or `Merchello:Mcp:AllowCopilotWriteProposals = true` (defaults `false`).
  - **Store & RBAC enforcement:** Every store-scoped tool (all 27 tools outside `ListStoresTool`) accepts optional `storeKey` (store key slug or store GUID), enters `IStoreContext.BeginScope(...)` after verifying per-store User Group access, and enforces `Merchello.Section` plus granular permission verbs (`Merchello.Catalog.Read`/`Write`, `Merchello.Orders.Read`, `Merchello.Customers.Read`, `Merchello.Discounts.Read`, `Merchello.Reports.Read`, `Merchello.Settings.Read`/`Write`, `Merchello.Providers.Manage`) via `IMerchelloAIToolAuthorizer`.
- **7 Tool Scopes (`AIToolScopeBase`):** `merchello-catalog-read`, `merchello-orders-read`, `merchello-customers-read`, `merchello-analytics-read`, `merchello-discounts-read`, `merchello-setup-read`, and `merchello-setup-stage` (localized across all 28 Umbraco languages via camelCase `uaiToolScope_*` keys).
- **Merchello Commerce Knowledge Set (`AIKnowledgeSetBase`):** built-in domain context for Merchello's data model, Multi-Store `storeKey` scoping, Markets & Price Lists, Subscriptions, Gift Cards, Draft Orders, Gross Pricing & B2B VAT stripping, Custom Order Sub-Statuses, variants, options, SEO conventions, guarded setup workflows, and zero-secret provider handoff rules. *(On Umbraco.AI 19, opt the `Merchello Commerce` knowledge set into each Agent/Prompt that should use it.)*

## Version Compatibility

| `Umbraco.Community.Merchello.AI` | Target Framework | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.5.0, 18.0.0)` | `[17.9.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` |

## Installation

Install matching major versions alongside `Umbraco.Community.Merchello` and `Umbraco.AI` (plus `Umbraco.AI.Prompt` / `Umbraco.AI.Agent.Copilot` as needed):

```bash
# Umbraco 17 LTS (.NET 10, Merchello 2.x)
dotnet add package Umbraco.AI --version 17.*
dotnet add package Umbraco.Community.Merchello.AI --version 2.*

# Umbraco 18 (.NET 10, Merchello 3.x)
dotnet add package Umbraco.AI --version 18.*
dotnet add package Umbraco.Community.Merchello.AI --version 3.*

# Umbraco 19 (.NET 11, Merchello 4.x)
dotnet add package Umbraco.AI --version 19.*
dotnet add package Umbraco.Community.Merchello.AI --version 4.*
```

Zero startup wiring required — `MerchelloAIComposer` registers adapters and authorization via Umbraco `IComposer` discovery, and Umbraco.AI auto-discovers all tools, scopes, context resource types, and the knowledge set.

Full documentation: [Umbraco.AI Integration](https://YodasMyDad.github.io/Merchello/ai/umbraco-ai/).
