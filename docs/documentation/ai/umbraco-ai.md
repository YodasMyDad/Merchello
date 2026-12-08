---
description: Integrate Merchello with Umbraco.AI for contextual Copilot tools, Prompt editing on products/discounts/emails/upsells, and MerchelloKnowledgeSet on Umbraco 17 LTS and 18.
---

# Umbraco.AI Integration

Merchello integrates natively with [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) on Umbraco v17+, so editors and merchants can use Umbraco's AI **Prompts**, **TipTap AI toolbar**, **Contextual Copilot**, and **Knowledge Sets** directly on Merchello products, orders, customer segments, discounts, emails, and upsells, using the exact same UX as native Umbraco CMS content.

## Architecture Overview

Integration is split cleanly into two layers so core Merchello has **zero runtime dependency** on Umbraco.AI:

1. **`Umbraco.Community.Merchello` (Built-in Frontend Support):**
   - Ships native `uaiEntityAdapter` backoffice manifests (`Products`, `Orders`, `Customer Segments`, `Discounts`, `Emails`, `Upsells`).
   - Exposes Umbraco 17.8+ reactive workspace identity (`unique`, `name`, `UmbEntityContext`) and `UMB_CONTENT_WORKSPACE_CONTEXT` / `UMB_PROPERTY_STRUCTURE_WORKSPACE_CONTEXT` primitives on the Product workspace so `Umbraco.AI.Prompt` attaches to product fields and TipTap descriptions automatically.
   - Provides `en` localization labels and descriptions for Merchello's AI tool scopes.
2. **`Umbraco.Community.Merchello.AI` (Optional Companion NuGet Package):**
   - Registers 6 backend `IAIEntityAdapter` implementations (including Product Type subtypes for Prompt scoping).
   - Auto-registers 7 `AIToolScopeBase` tool scopes and 18 permission-gated `AIToolBase` commerce tools for Copilot & Agents (15 read-only + 3 opt-in guarded write-staging tools sharing Merchello's Backoffice Proposal Review UI).
   - Auto-registers the `MerchelloKnowledgeSet` (`AIKnowledgeSetBase`) supplying Merchello's domain model, pricing/multi-currency, SEO authoring, and guarded setup/DataSync/zero-secret provider handoff guidance to LLMs on demand.

## Installation & Version Compatibility

| `Umbraco.Community.Merchello.AI` | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` *(17.8.2+ recommended)* | `[17.9.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |

Install `Umbraco.Community.Merchello.AI` matching your Merchello major version alongside `Umbraco.Community.Merchello` and the Umbraco.AI packages you want to use:

```bash
# Umbraco 17 LTS (use Umbraco.AI 18.* and Merchello.AI 3.4.0 for Umbraco 18)
dotnet add package Umbraco.AI --version 17.*
dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0

# Optional Umbraco.AI add-ons (match your Umbraco major version)
dotnet add package Umbraco.AI.Prompt --version 17.*
dotnet add package Umbraco.AI.Agent.Copilot --version 17.*
```

!!! note "Install `Umbraco.AI` alongside `Umbraco.Community.Merchello.AI`"
    `Umbraco.Community.Merchello.AI` depends only on `Umbraco.AI.Core` contracts so it stays decoupled from specific persistence or provider packages. Your host site must also install `Umbraco.AI` (which supplies the runtime services and EF Core persistence).

No manual `Program.cs` wiring is needed; `MerchelloAIComposer` automatically registers backend entity adapters and authorization services, while Umbraco.AI discovers tools, tool scopes, and the knowledge set via `IDiscoverable`. Because Umbraco.AI registers adapters and tools as singletons, all Merchello AI adapters and tools resolve scoped Merchello services per invocation via `IServiceScopeFactory`.

## Supported Entities & Capabilities

| Entity | Entity Type Alias | Contextual Read | Staged AI Edits & Save | Prompt Subtypes |
| --- | --- | --- | --- | --- |
| Products | `merchello-products` | Yes (root, description, SEO, options, variants, Element Type properties) | Yes (including TipTap description & custom Element Type fields) | Yes (Merchello Product Types) |
| Orders / Invoices | `merchello-orders` | Yes (totals, statuses, fulfillment orders, line items; no payment secrets) | Read-only | - |
| Customer Segments | `merchello-customers` | Yes (criteria, member count, type) | Read-only | - |
| Discounts | `merchello-discounts` | Yes (rules, schedule, limits) | Yes (name, description, code, value, feed name) | - |
| Emails | `merchello-emails` | Yes (topic, template, stats) | Yes (name, subject expression, description) | - |
| Upsells | `merchello-upsells` | Yes (rules, placement, status) | Yes (name, heading, message, description) | - |

## Built-in Copilot Tools & Tool Scopes

All Merchello tools follow the `merchello_*` naming convention and authorize every call through `IMerchelloAIToolAuthorizer`—verifying both `Merchello.Section` access **and** the matching granular `Merchello.*` permission verb from the user's Umbraco User Groups (see [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)). The 3 opt-in staging tools in `merchello-setup-stage` delegate directly to `IMcpProposalService` / `IDataSyncService` (`CredentialKind = "copilot"`), so every staged change goes through the exact same Backoffice approval modal and 10 guardrail layers as the [Built-In MCP Server](./mcp-server.md):

| Scope ID | Required Permission | Tools |
| --- | --- | --- |
| `merchello-analytics-read` | `Merchello.Reports.Read` | `merchello_get_store_overview`, `merchello_get_sales_analytics` |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_search_products`, `merchello_get_product`, `merchello_get_stock_alerts`, `merchello_get_datasync_overview` |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_search_orders`, `merchello_get_order`, `merchello_get_abandoned_checkouts` |
| `merchello-customers-read` | `Merchello.Customers.Read` | `merchello_search_customers`, `merchello_get_customer` *(also checks `Merchello.Orders.Read` before returning `recentOrders`)* |
| `merchello-discounts-read` | `Merchello.Discounts.Read` | `merchello_get_discounts` |
| `merchello-setup-read` | `Merchello.Settings.Read` *(or `Providers.Manage` for providers)* | `merchello_get_setup_status`, `merchello_get_health_checks`, `merchello_get_providers_overview` |
| `merchello-setup-stage` | `Merchello.Settings.Write` / `Catalog.Write` / `Providers.Manage` | `merchello_stage_store_setup`, `merchello_stage_product_import`, `merchello_stage_provider_handoff` |

Because Merchello read scopes are not restricted to a single entity type, editors can ask Copilot commerce questions from any workspace (for example, summarizing top products while authoring an Umbraco CMS landing page).

## Knowledge Set

`MerchelloKnowledgeSet` (`id: "merchello"`) is automatically surfaced by Umbraco.AI's knowledge set resolver and provides on-demand reference context covering:

- Catalog structure (`ProductRoot` vs `Product` variants, variant options vs add-on options, digital products, SEO/TipTap conventions)
- Orders, invoices, multi-warehouse fulfillment, payment status, and inventory lifecycle
- Store vs presentment multi-currency pricing, tax groups, discounts, upsells, and transactional emails

## Related Guides

- [Built-In MCP Server](./mcp-server.md)
- [Developer Setup with AI](./developer-setup-with-ai.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Backoffice Overview](../backoffice/backoffice-overview.md)
- [Products Overview](../products/products-overview.md)
- [Admin API Overview](../api/admin-api.md)
