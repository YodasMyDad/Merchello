---
title: Umbraco.AI Integration
description: Install and configure Umbraco.Community.Merchello.AI for 8 contextual entity adapters, 3 native Context Resource Types, TipTap & Element Type prompts, 28 RBAC-gated store-scoped Copilot tools across 7 scopes, and MerchelloKnowledgeSet.
---

# Umbraco.AI Integration

Merchello integrates natively with [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) on Umbraco 17 LTS, Umbraco 18, and Umbraco 19 so editors and merchants can use **Prompts**, **TipTap AI toolbar**, **Contextual Copilot**, and **Knowledge Sets** directly on Merchello products, orders, returns, subscriptions, customer segments, discounts, emails, and upsells—with the same UX as native Umbraco CMS content.

## Two-Layer Zero-Coupling Architecture

Core Merchello has **zero runtime dependency** on Umbraco.AI:

1. **`Umbraco.Community.Merchello` (Built-In Frontend Support):**
   - Ships passive `uaiEntityAdapter` manifests in `src/Merchello/Client/src/ai/manifest.ts` using local TS interface mirrors (`uai-entity-adapter.types.ts`) — safely ignored when Umbraco.AI is absent: `Merchello.AI.EntityAdapter.{Product,Order,Return,Subscription,Customer,Discount,Email,Upsell}`.
   - Every routable Merchello workspace exposes a reactive RxJS `unique` observable (`id` / `"new"` / `undefined`) synced with `UmbEntityContext.setUnique(...)` so `UaiWorkspaceRegistryContext` tracks the active record.
   - `MerchelloProductsWorkspaceContext` implements Umbraco 17.8+'s content workspace surface (`IS_CONTENT_WORKSPACE_CONTEXT = true`, `UMB_CONTENT_WORKSPACE_CONTEXT`, `UMB_PROPERTY_STRUCTURE_WORKSPACE_CONTEXT`, `contentTypeAliases`, `getContentTypeProperties`, `propertyStructureById`) with `<umb-property-dataset>` + `<umb-property>` so the **TipTap AI toolbar** and property-level Prompts attach to descriptions and custom [Element Type properties](../products/element-type-properties.md) automatically.
   - Provides localization keys (`uaiToolScope_{camelCaseId}Label`/`Description`) for Merchello's 7 tool scopes across all **28 Umbraco languages** and passive Merchello pickers (`StorePicker`, `ProductRootPicker`, `CollectionPicker`) used by Context Resource Types.
2. **`Umbraco.Community.Merchello.AI` (Optional Companion NuGet Package):**
   - Registers **8 backend `IAIEntityAdapter`** implementations (including **Product Type subtypes** for Prompt scoping, Returns, Subscriptions, and custom order sub-status serialization on Orders).
   - Auto-registers **3 native `AIContextResourceTypeBase`** resources (**Merchello Store**, **Merchello Product**, **Merchello Collection**) selectable in **AI → Contexts** using native Merchello pickers.
   - Auto-registers **7 `AIToolScopeBase` scopes**, **28 permission-gated `AIToolBase` tools** (25 read-only + 3 guarded Backoffice staging tools, with explicit `storeKey` scoping across all 27 store-scoped tools), and **`MerchelloKnowledgeSet`** (`id: "merchello"`).

## Compatibility & Installation

| `Umbraco.Community.Merchello.AI` | Target | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.5.0, 18.0.0)` *(17.8.2+ recommended)* | `[17.9.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` |

=== "Umbraco 17 LTS (Merchello 2.x)"

    ```bash
    dotnet add package Umbraco.AI --version 17.*
    dotnet add package Umbraco.Community.Merchello.AI --version 2.*
    # Optional add-ons:
    dotnet add package Umbraco.AI.Prompt --version 17.*
    dotnet add package Umbraco.AI.Agent.Copilot --version 17.*
    ```

=== "Umbraco 18 (Merchello 3.x)"

    ```bash
    dotnet add package Umbraco.AI --version 18.*
    dotnet add package Umbraco.Community.Merchello.AI --version 3.*
    # Optional add-ons:
    dotnet add package Umbraco.AI.Prompt --version 18.*
    dotnet add package Umbraco.AI.Agent.Copilot --version 18.*
    ```

=== "Umbraco 19 (Merchello 4.x / .NET 11)"

    ```bash
    dotnet add package Umbraco.AI --version 19.*
    dotnet add package Umbraco.Community.Merchello.AI --version 4.*
    # Optional add-ons:
    dotnet add package Umbraco.AI.Prompt --version 19.*
    dotnet add package Umbraco.AI.Agent.Copilot --version 19.*
    ```

!!! tip "Umbraco.AI 19 Knowledge Set Opt-In"
    On **Umbraco.AI 19**, Knowledge Sets are no longer injected globally into every agent/prompt by default. After installing `Umbraco.Community.Merchello.AI` `4.x`, verify **Merchello Commerce** (`merchello`) appears under **AI → Knowledge Sets** and explicitly opt it into each Agent or Prompt that should receive Merchello domain guidance.

!!! note "Host dependencies & automatic composition"
    `Umbraco.Community.Merchello.AI` references only `Umbraco.AI.Core` contracts — install `Umbraco.AI` plus an LLM provider package (`Umbraco.AI.OpenAI`, `Umbraco.AI.Anthropic`, etc.). No manual `Program.cs` wiring is needed: `MerchelloAIComposer` runs `builder.AddMerchelloAI()` automatically, and Umbraco.AI discovers all 28 tools, 7 scopes, 3 Context Resource Types, and `MerchelloKnowledgeSet` via `IDiscoverable`. Because Umbraco.AI registers adapters, tools, and context resource types as **singletons**, every Merchello implementation injects `IServiceScopeFactory` and resolves `IMerchelloAIToolAuthorizer` and scoped Merchello services inside a fresh `IServiceScope` per call (preventing captive `DbContext` bugs).

---

## Entity Adapters & Prompts

Entity adapters let Prompts and Contextual Copilot inspect the open Merchello record and — for editorial entities — stage property updates into the open form for review before clicking **Save** (**no direct DB writes**; normal Backoffice write permissions apply on save). `MerchelloOrderEntityAdapter` redacts payment tokens, webhook secrets, and raw gateway payloads.

| Entity | Alias | Backend Adapter | Contextual Read | Staged Edits & Save | Prompt Subtypes |
| --- | --- | --- | --- | --- | --- |
| **Products** | `merchello-products` | `MerchelloProductEntityAdapter` | Root metadata, TipTap description, SEO, options, variants, Element Type properties | Yes (`rootName`, `description`, `pageTitle`, `metaDescription`, `rootUrl`, `canonicalUrl`, feed fields, Element Type properties) | **Yes** (by Merchello Product Type) |
| **Orders / Invoices** | `merchello-orders` | `MerchelloOrderEntityAdapter` | Invoice number, totals (presentment & store), payment status, orders (including custom sub-status alias/name), line items *(zero secrets)* | Read-only (financial ledger protection) | — |
| **Customer Segments** | `merchello-customers` | `MerchelloCustomerEntityAdapter` | Segment name, type (`Manual`/`Automated`), criteria, match mode, member count | Read-only | — |
| **Discounts** | `merchello-discounts` | `MerchelloDiscountEntityAdapter` | Rules, method (`Code`/`Automatic`), schedule, usage limits, status | Yes (`name`, `description`, `code`, `value`, `feedAutoDiscountName`) | — |
| **Emails** | `merchello-emails` | `MerchelloEmailEntityAdapter` | Topic, template path, enabled state, delivery stats | Yes (`name`, `subjectExpression`, `description`) | — |
| **Upsells** | `merchello-upsells` | `MerchelloUpsellEntityAdapter` | Trigger rules, placements, status, analytics summary | Yes (`name`, `heading`, `message`, `description`) | — |
| **Returns** | `merchello-returns` | `MerchelloReturnEntityAdapter` | RMA number, status, line items, refund totals, carrier tracking | Read-only | — |
| **Subscriptions** | `merchello-subscriptions` | `MerchelloSubscriptionEntityAdapter` | Plan, status, cadence, gateway, dunning failures, renewal invoices *(zero secrets)* | Read-only | — |

**Recommended Prompt Recipes:**

- **SEO Title & Meta (`merchello-products`):** read `rootName`, `description`, variant attributes, `shoppingFeedBrand` → 50–60 char `pageTitle` and 140–160 char `metaDescription`.
- **Product Copy (`merchello-products`, Physical subtype):** turn specs/Element Type attributes into semantic HTML for the TipTap `description` field.
- **Abandoned Cart Subject (`merchello-emails`):** craft `subjectExpression` preserving Merchello merge tokens.
- **Upsell Pitch (`merchello-upsells`):** refine `heading` and `message` for Product Page, Checkout Bump, or Post-Purchase placement.
- **Order Support Summary (`merchello-orders`, Copilot):** summarize split-warehouse orders, payment balance, and outstanding shipments.

---

## Native Context Resource Types (`AI → Contexts`)

Ground Prompts and Copilot agents with live Merchello commerce data by adding Merchello resources directly inside **AI → Contexts** — configured via native searchable Merchello pickers (no raw GUID pasting). Every resource enforces live RBAC (`IMerchelloAIToolAuthorizer` + store allow-lists), wraps merchant text in `<untrusted>` boundaries, and redacts any secret-shaped patterns before reaching the LLM:

| Resource Type ID | Display Name | Picker UI | Required Permission | What It Injects |
| --- | --- | --- | --- | --- |
| `merchello-store` | **Merchello Store** | `Merchello.PropertyEditorUi.StorePicker` *(optional; defaults to active store)* | `Settings.Read` or `Catalog.Read` | Store identity, base currency, tax display mode, default shipping country, warehouses, and active regional markets |
| `merchello-product` | **Merchello Product** | `Merchello.PropertyEditorUi.ProductRootPicker` | `Merchello.Catalog.Read` | Product root details, product type, tax group, description, options, variant SKUs/prices/availability, and optional SEO metadata |
| `merchello-collection` | **Merchello Collection** | `Merchello.PropertyEditorUi.CollectionPicker` | `Merchello.Catalog.Read` | Collection name and a bounded catalog summary of matching products (SKUs, pricing, variant counts) |

---

## Copilot Tools, Scopes & Knowledge Set

All **28 tools** (25 read-only + 3 guarded staging) across **7 scopes** work from **any** Umbraco workspace (e.g., querying products/discounts while authoring a CMS campaign page). Every store-scoped tool (all 27 tools outside `merchello_list_stores`) accepts an optional `storeKey` parameter (accepting either a store slug such as `"uk-flagship"` or a store GUID), switches `IStoreContext.BeginScope(...)` after verifying per-store User Group access, and enforces live Backoffice RBAC via `IMerchelloAIToolAuthorizer` + `IMerchelloPermissionEvaluator`:

1. Verifies `Merchello.Section` access and per-store User Group access.
2. Verifies the exact required `Merchello.*` capability verb.
3. Prunes cross-entity and PII fields when secondary permissions are absent: `merchello_get_customer` checks `Merchello.Orders.Read` before returning `recentOrders`, `merchello_search_customers` checks it before returning order counts, and order, return, draft-order, subscription, and gift-card tools check `Merchello.Customers.Read` before returning unmasked customer emails/names or allowing email-based searches (masking emails and omitting names when absent). Numbers of another area, such as the order count of a customer or the customer count in the store and DataSync overviews, are left empty and never shown as `0`. Tools that leave something out say so in `withheld`, so that Copilot does not report it as missing. `Merchello.Customers.Read` covers customer records. Notes that staff wrote on orders, draft orders, and returns are shown as they are, also when they contain a name.
4. Refuses filter values it does not know and lists the valid ones, so that an unfiltered list is never presented as the answer.

### Read-Only Commerce Scopes (6 Scopes / 25 Tools)

| Scope ID | Required Permission | Tools |
| --- | --- | --- |
| `merchello-analytics-read` | `Reports.Read` *(or `Settings.Read` for overview)* | `merchello_get_store_overview` (KPIs, currency, today's orders, outstanding/overdue), `merchello_get_sales_analytics` (gross sales, returning rate, fulfilled/total over window) |
| `merchello-catalog-read` | `Merchello.Catalog.Read` | `merchello_search_products`, `merchello_get_product`, `merchello_get_stock_alerts`, `merchello_get_datasync_overview`, `merchello_list_markets` (regional Markets, currencies, rounding) |
| `merchello-orders-read` | `Merchello.Orders.Read` | `merchello_search_orders`, `merchello_get_order`, `merchello_get_abandoned_checkouts`, `merchello_get_draft_order`, `merchello_search_draft_orders`, `merchello_search_returns`, `merchello_get_return`, `merchello_search_subscriptions`, `merchello_get_subscription` |
| `merchello-customers-read` | `Merchello.Customers.Read` *(+ `Orders.Read` for orders)* | `merchello_search_customers` (non-anonymized), `merchello_get_customer` (profile, tags, flags, lifetime spend, segments, optional `recentOrders`) |
| `merchello-discounts-read` | `Merchello.Discounts.Read` | `merchello_get_discounts`, `merchello_get_gift_card` (balance, status, ledger), `merchello_search_gift_cards` |
| `merchello-setup-read` | `Settings.Read` *(or `Providers.Manage` for providers)* | `merchello_get_setup_status`, `merchello_get_health_checks`, `merchello_get_providers_overview` *(secrets masked)*, `merchello_list_stores` (Multi-Store) |

### Opt-In Guarded Staging Scope (`merchello-setup-stage`, 3 Tools)

Separated from read scopes so admins explicitly control which agents can propose changes. Delegates to `IMcpProposalService` / `IDataSyncService` with `CredentialKind = "copilot"`, inheriting all **[10 MCP write guardrails](mcp-server.md#security-architecture-10-write-guardrails)**:

!!! important "Host Opt-In Required When External MCP HTTP Is Disabled (`AllowCopilotWriteProposals`)"
    By default, `Merchello:Mcp:AllowCopilotWriteProposals` is **`false`**, so Copilot staging tools follow the store's **Store Settings → Integrations → AI & MCP** `Enabled` and `AllowWriteProposals` policy. If you want Backoffice Copilot to stage setup proposals, provider handoffs and product imports **while keeping external `/merchello/mcp` HTTP endpoints turned off**, explicitly opt in via `appsettings.json` (provided the master kill switch `Merchello:Mcp:AllowEnable` remains `true`):

    ```json
    {
      "Merchello": {
        "Mcp": {
          "AllowCopilotWriteProposals": true
        }
      }
    }
    ```

| Tool ID | Required Permission | Guarded Workflow |
| --- | --- | --- |
| `merchello_stage_store_setup` | `Merchello.Settings.Write` | Stages settings, tax groups, warehouses, or flat-rate shipping as a `Pending` Backoffice Proposal with diff preview and typed confirmation (`APPLY SETUP`). |
| `merchello_stage_product_import` | `Merchello.Catalog.Write` | Stages structured products or CSV rows into an uncommitted `DataSyncSession` for review and import in **Merchello > Import & Export**. |
| `merchello_stage_provider_handoff` | `Merchello.Providers.Manage` | Hard-rejects any secret/API key in tool input; stages non-sensitive provider fields and returns a Backoffice Handoff link where the merchant enters secrets into encrypted storage. |

!!! warning "Secrets are hard-rejected in Copilot chat"
    Never paste Stripe keys, PayPal secrets, carrier tokens, or SMTP passwords into Copilot — `merchello_stage_provider_handoff` rejects sensitive keys/patterns immediately before anything reaches proposals or audit logs.

### Merchello Commerce Knowledge Set (`MerchelloKnowledgeSet`, `id: "merchello"`)

Auto-discovered by Umbraco.AI; provides four on-demand domain modules to Prompts and Copilot:

1. **`catalog-and-variants`** — `ProductRoot` vs `Product` variants, `IsVariant` vs add-on options, digital products, TipTap HTML and SEO length guidelines (`pageTitle` 50–60 chars, `metaDescription` 140–160 chars).
2. **`orders-payments-fulfilment`** — `Invoice` (+ `Source`) vs multi-warehouse `Order`s, custom order sub-statuses, B2B Draft Orders, Subscriptions, `IPaymentService.CalculatePaymentStatus()` source of truth, stock reserve/allocate/release lifecycle.
3. **`pricing-currency-promotions`** — Multi-Store (`storeKey`), regional Markets & fixed Price Lists, Gross Pricing & B2B VAT stripping, store vs presentment currency, locked `PricingExchangeRate`, Gift Cards, discount methods/categories, upsell placements, email templates.
4. **`setup-datasync-and-mcp-handoff`** — zero-secret handoff rules, diff-previewed proposals, DataSync sessions, Store Settings single-owner model.

### Configuring Tool Scopes in Backoffice

1. In the **AI** section, edit your **Copilot** or custom **Agent**.
2. Enable only the read scopes that role needs (e.g., `Merchello Catalog (Read)` + `Merchello Analytics (Read)` for merchandisers).
3. Enable **`Merchello Setup & Import (Staged)`** (`merchello-setup-stage`) only on admin agents whose users hold `Settings.Write`, `Catalog.Write`, or `Providers.Manage`.
4. Attach the **`Merchello Commerce`** knowledge set.

## Related Guides

- [Built-In MCP Server & 10 Guardrails](mcp-server.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Element Type Properties on Products](../products/element-type-properties.md)
- [Backoffice UI Overview](../backoffice/backoffice-overview.md)
