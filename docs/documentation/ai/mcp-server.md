---
description: Connect ChatGPT, Claude.ai, Claude Desktop, Cursor, VS Code Copilot, and Claude Code to Merchello's built-in OAuth 2.1 Streamable HTTP MCP server with 91 tools, mode/collection/slice filtering, 10-layer write guardrails, and zero-secret provider handoffs.
---

# Built-In MCP Server

Merchello ships a built-in **Model Context Protocol (MCP)** server (`Streamable HTTP`, JSON-RPC 2.0, negotiating MCP `2025-11-25`, `2025-06-18`, and `2025-03-26` with `structuredContent` outputs and rich tool annotations) at `/merchello/mcp` with **OAuth 2.1 + PKCE (`S256`) + Dynamic Client Registration (RFC 7591)** and **Scoped API Keys**. Connect Claude.ai, ChatGPT, Claude Desktop, Cursor, VS Code Copilot, or Claude Code directly to your store while keeping every write guarded by Umbraco Backoffice approval and ensuring **no provider secret ever touches an LLM**.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-integrations/edit/integrations/view/mcp</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Store Settings AI & MCP Tab](../assets/screenshots/backoffice-mcp-settings.png){ loading=lazy }

<figcaption><strong>Store Settings &rarr; Integrations &rarr; AI &amp; MCP:</strong> Live self-test handshake (91 tools, 9 resources, 5 resource templates, 11 prompts), Quick Connect snippets (including VS Code &amp; Umbraco MCP pairing), connected OAuth apps with 1-click Disconnect, scoped API keys, and staged proposal queue.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/dashboard/overview?mcpAuthorize=...</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello OAuth 2.1 AI Application Consent Modal](../assets/screenshots/backoffice-mcp-oauth-consent.png){ loading=lazy }

<figcaption><strong>OAuth 2.1 + PKCE Consent:</strong> Merchants review exact read scopes and opt-in write-staging scopes inside Umbraco Backoffice, automatically intersected with their live Umbraco User Group permissions.</figcaption>
</figure>
</div>

## Quick Start & Connecting Clients

1. Open **Merchello → Store Settings → Integrations → AI & MCP**, toggle **Enable MCP Server** (and optionally **Allow AI Write Proposals**), click **Save settings**, and run **Test MCP Connection**.
2. **Claude.ai / ChatGPT (OAuth 2.1 — Recommended):** Paste `https://your-store.com/merchello/mcp` into **Settings → Connectors → Add Custom Connector** (Claude.ai) or **Apps / Connectors → Add MCP Server** (ChatGPT). The client discovers `/.well-known/oauth-protected-resource/merchello/mcp` and `/.well-known/oauth-authorization-server/merchello/oauth`, registers dynamically, and opens the Backoffice consent modal.
3. **Desktop / IDE clients** (use OAuth via `mcp-remote` or a Scoped API Key `mch_live_...` from **Store Settings → Integrations → AI & MCP → Scoped API Keys**):
   - **Claude Desktop (`claude_desktop_config.json`):** `{"mcpServers":{"merchello":{"command":"npx","args":["-y","mcp-remote","https://your-store.com/merchello/mcp"]}}}`
   - **Cursor (`.cursor/mcp.json`):** `{"mcpServers":{"merchello":{"url":"https://your-store.com/merchello/mcp","headers":{"Authorization":"Bearer mch_live_YOUR_SCOPED_KEY"}}}}`
   - **VS Code / GitHub Copilot (`.vscode/mcp.json`):** `{"servers":{"merchello":{"type":"http","url":"https://your-store.com/merchello/mcp","headers":{"Authorization":"Bearer mch_live_YOUR_SCOPED_KEY"}}}}`
   - **Claude Code CLI:** `claude mcp add --transport http merchello https://your-store.com/merchello/mcp --header "Authorization: Bearer mch_live_YOUR_SCOPED_KEY"`
4. **Localhost tunnels (for cloud clients):** Run `devtunnel host -p 44300 --allow-anonymous` or `cloudflared tunnel --url https://localhost:44300` and set the public origin in **Store Settings → Integrations → AI & MCP → Public Base URL**.
5. **Multi-Store targeting:** Each API key and OAuth grant is pinned to the store active when it was issued. To target a non-default store, select that store in **Merchello → Store Settings → Integrations → AI & MCP**, mint a credential for it, and send header `X-Merchello-Store: <storeKey>` (or `?storeId=<storeKey>`) — Quick Connect snippets include this header automatically for non-default stores. Call `list_stores` (or read `merchello://store/stores`) to discover accessible store keys.

!!! info "Off by default with a host kill-switch & Copilot opt-in"
    Starts disabled (`MerchelloStore.Mcp.Enabled = false`). Deployment safety limits (`AllowEnable: true`, `AllowCopilotWriteProposals: false`, `ProposalTtlMinutes: 15`, `AccessTokenTtlMinutes: 60`, `RefreshTokenTtlDays: 30`, `MaxExecutionsPerHour: 20`, `MaxAffectedRecordsPerDay: 500`) live in `appsettings.json` under `Merchello:Mcp` — setting `AllowEnable: false` acts as a host kill-switch regardless of DB settings, while setting `AllowCopilotWriteProposals: true` explicitly allows in-process Backoffice Copilot (`Merchello.AI`) staging tools even when external MCP HTTP is disabled. See [Configuration Reference](../getting-started/configuration-reference.md#protocols-ucp-built-in-mcp-server).

## Tool Filtering: Modes, Collections, Slices & Read-Only Mode

To keep LLM context windows lean and avoid token bloat (inspired by Umbraco's `@umbraco-cms/mcp-dev` filtering model), every request to `/merchello/mcp` accepts optional **query parameters** or **`X-Merchello-Mcp-*` HTTP headers**. Filters are enforced identically on both `tools/list` and `tools/call` (calling a filtered-out tool returns `-32003 Forbidden`).

| Query Param | HTTP Header | Example | Effect |
| --- | --- | --- | --- |
| `modes` | `X-Merchello-Mcp-Modes` | `?modes=catalog,localization` | Enable named workflow presets (`onboarding`, `catalog`, `operations`, `marketing`, `localization`, `devops`, `readonly`) |
| `collections` | `X-Merchello-Mcp-Collections` | `?collections=orders,subscriptions,gift-cards` | Whitelist specific domain collections |
| `excludeCollections` | `X-Merchello-Mcp-Exclude-Collections` | `?excludeCollections=datasync` | Exclude specific domain collections |
| `slices` | `X-Merchello-Mcp-Slices` | `?slices=read,list,search` | Filter by interaction slice (`read`, `list`, `search`, `diagnostics`, `stage`) |
| `excludeSlices` | `X-Merchello-Mcp-Exclude-Slices` | `?excludeSlices=stage` | Exclude specific interaction slices |
| `readonly` | `X-Merchello-Mcp-Readonly` | `?readonly=true` | Strip all write-staging and outbound-mutating probe tools (`stage_*`, `test_payment_provider`, `simulate_payment_webhook`) for this connection, even when using a write-enabled credential |

**Available Workflow Modes:**

- `onboarding` — `setup`, `providers`, `stores`, `proposals`
- `catalog` — `catalog`, `datasync`, `localization`, `markets`, `proposals`
- `operations` — `orders`, `draft-orders`, `subscriptions`, `gift-cards`, `customers`, `proposals`
- `marketing` — `discounts`, `markets`, `customers`, `analytics`, `proposals`
- `localization` — `localization`, `catalog`, `markets`, `proposals`
- `devops` — `setup`, `providers`, `stores`, `config-sync`, `proposals`
- `readonly` — read, list, search, and safe diagnostic tools across all authorized collections (zero `stage_*` or outbound-mutating payment probe tools)

Call `list_tool_collections` at any time (available in every mode and filter preset) to inspect active filters, modes, collections, slices, and authorized tool counts. Non-`initialize` requests supplying an unsupported `MCP-Protocol-Version` header receive `400 Bad Request`.

## How Merchello MCP Compares to Umbraco MCP (`@umbraco-cms/mcp-dev`)

| Dimension | Umbraco Developer MCP (`@umbraco-cms/mcp-dev`) | Merchello Built-In MCP (`/merchello/mcp`) |
| --- | --- | --- |
| **Domain Focus** | CMS schema & content: Document Types, Data Types, Templates, Media, Content Nodes, Dictionaries, Members | Ecommerce: Stores, Catalog, Bundles, Localization, Markets & Price Lists, DataSync Imports, Tax, Shipping, 17+ Payment/Search/3PL Providers, Orders, Draft Orders, Subscriptions, Gift Cards, Discounts, Upsells, Analytics, Config Sync |
| **Runtime & Hosting** | Standalone Node.js 22+ `npx` stdio bridge (or Cloudflare Worker via `@umbraco-cms/mcp-hosted` + `Umbraco.Mcp.HostedAuth`) | Built directly into your ASP.NET Core / Umbraco app — zero Node.js sidecar or extra hosting required |
| **Authentication** | Umbraco Backoffice API User OAuth2 Client Credentials | Native OAuth 2.1 + PKCE (`S256`) + RFC 7591 DCR (works directly in Claude.ai & ChatGPT) + Scoped API Keys (`mch_live_`), live-intersected with Umbraco User Group RBAC & multi-store access |
| **Protocol & Output** | MCP tools with `readOnlyHint`, `structuredContent`, and Modes/Collections/Slices filtering | MCP `2025-11-25` / `2025-06-18` / `2025-03-26`, `structuredContent`, full tool `annotations`, Modes/Collections/Slices/Readonly filtering, **9** static resources, **5** RFC 6570 resource templates, and **11** guided workflow prompts |
| **Write Safety Model** | Direct Management API execution governed by API User permissions (plus optional `readonly` / `dry-run` modes) | **10-layer Guarded Staging Engine:** zero destructive/money-moving/PII-export/secret tools; every mutation stages a diff-previewed Backoffice proposal or uncommitted DataSync session with typed confirmation, `SnapshotHash` concurrency, and zero-secret provider handoff |

Use both servers side-by-side (see [Developer Setup with AI](./developer-setup-with-ai.md)) for full CMS + Commerce automation.

## Security Architecture (10 Write Guardrails)

Every MCP call is authorized through the **live intersection** of the credential's granted `McpScopes` **and** the authorizing Umbraco user's current active status, `Merchello.Section` access, store access, and granular `Merchello.*` user-group permissions (`IMerchelloPermissionEvaluator`). Revoking a permission or disconnecting an app takes effect immediately. Token authentication uses a **read-before-write** pattern (`McpRequestAuthenticator` / `McpApiKeyService` validate hashed credentials with an `AsNoTracking()` read scope first and only open a write scope to update `LastUsedAtUtc` when stale by at least 1 minute), and OAuth 2.1 enforces **multi-rotation refresh-token family revocation** (retaining `PreviousRefreshTokenHash` plus up to **64** historical rotated token hashes in `RotatedRefreshTokenHashesJson`; replaying any previously rotated refresh token revokes the entire grant family immediately).

1. **Zero direct destructive mutations:** Exposes only read + `stage_*` tools (plus uncommitted DataSync patching/auto-fix). Zero delete, refund, GDPR erase, RBAC edit, or `commit_datasync_session` tools.
2. **Backoffice-only execution & archived-store protection:** `POST /umbraco/api/v1/mcp/proposals/{id}/execute` requires an authenticated Umbraco Backoffice session (MCP OAuth tokens and API keys return `401`) and rejects execution against archived/inactive stores with **`409 store_archived`**.
3. **Complete before/after preview:** The review screen lists every value that the proposal changes, with the old and the new value in full. Fields that your assistant did not mention stay as they are, and clearing a field is shown as a change. Invisible characters, look-alike letters, added email addresses and very long values are marked. A long value is collapsed until you open it, and the number of all changes stays visible at the top. Changes that follow by themselves, such as another default variant, are listed too. Text from your assistant inside a message or warning is a short quote on one line. Proposals that change nothing, that name a record that does not exist, or that have a value the store cannot save exactly as shown (too long, too many decimals, a discount code on an automatic discount) are refused before they reach you, with the name of the field.
4. **Typed human confirmation:** High-impact proposals require typing a non-autofocused phrase (`APPLY SETUP`, `APPLY TAX`, `APPLY SHIPPING`, `UPDATE SETTINGS`, `SAVE PROVIDER`, `UPDATE N VARIANTS`, `CREATE ORDER`, `CREATE DRAFT ORDER`, `ISSUE GIFT CARD`, `RELEASE FULFILMENT`).
5. **Nothing is overwritten unseen:** On approval Merchello compares the list with the live data. If a shown old value is no longer true, nothing is applied and `409 proposal_stale` names the fields. An import that you have open does not start when the assistant changed its columns, options or cells in the meantime: the page shows the import as it is now, so that you can check it again. A stock amount to add is added to the stock at the moment of approval, so sales in the meantime are kept. If a proposal stops halfway, the message and the audit trail say what was saved and what was not, and a new proposal that would create the same records shows a warning. When an order is released to a supplier and the answer does not arrive or cannot be saved, the message says that the outcome is unknown and what to check, and a second proposal for that order is refused, so nothing is ordered twice.
6. **Atomic single-use execution (CAS):** `Pending → Executing` uses an atomic SQL `ExecuteUpdateAsync` compare-and-swap to prevent double-apply/replay.
7. **Short proposal TTL:** Auto-expires after `Merchello:Mcp:ProposalTtlMinutes` (default `15` min).
8. **Per-store serialized velocity & blast-radius caps:** Per-store caps (`MaxExecutionsPerHour` default `20`, `MaxAffectedRecordsPerDay` default `500`) are serialized via per-store locks (`StoreExecutionLocks`) around the cap check and atomic `Pending → Executing` claim so concurrent requests cannot race past limits; explicit variant GUID lists (max 100 per bulk update or price list proposal, no wildcards) and 500-row / 5 MB DataSync staging limits further cap blast radius.
9. **Zero-secret provider handoff & masked credentials:** All `stage_*` tools hard-reject sensitive keys (`secretKey`, `apiKey`, `webhookSecret`, `password`, `sk_live_...`, `whsec_...`, etc.). Secrets are entered only inside Backoffice password inputs (`POST /umbraco/api/v1/mcp/proposals/{id}/complete-handoff`), encrypted via `IProviderSettingsProtector`, and never echoed to MCP or audit logs. In a store that uses the global provider settings, a handoff gives the store a complete set of its own. The window says so, names the global settings that the store stops using, and asks for required settings the assistant did not send. New payment credentials of a store start in Test Mode. When the store takes real payments with that provider now, the window and the assistant say that it takes only test payments until you switch to Live Mode. The assistant never sees a global value. Issuing a gift card needs `Merchello.GiftCards.Manage` as well as `Merchello.Orders.Write`, both for the user of the assistant and for the person who approves the proposal. Gift card codes are always masked, also in the proposal and its result (PINs omitted, and `search_gift_cards` never matches against codes or recipient emails to prevent substring code-extraction oracles) and draft order payment link tokens are never returned.
10. **Prompt-injection isolation & full auditability:** User-controlled strings returned from tools, `structuredContent`, and resources are wrapped in `<untrusted>` tags with breakout sequences neutralized. All auth, tool, and proposal events are logged to `merchelloAuditTrailEntries`.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-integrations/edit/integrations/view/mcp?mcpProposal=...</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Review AI Proposal Diff Modal](../assets/screenshots/backoffice-mcp-proposal-diff.png){ loading=lazy }

<figcaption><strong>Diff Preview &amp; Typed Confirmation:</strong> Every staged change shows exact before/after values and requires typing a non-autofocused confirmation phrase (such as <code>APPLY SETUP</code>) before atomic execution.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-providers/edit/providers?mcpHandoff=...</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Zero-Secret Provider Handoff Modal](../assets/screenshots/backoffice-mcp-provider-handoff.png){ loading=lazy }

<figcaption><strong>Zero-Secret Provider Handoff:</strong> AI prepares non-sensitive settings and the webhook endpoint URL; merchants paste API keys and webhook secrets directly into Backoffice password inputs.</figcaption>
</figure>
</div>

## Scopes & Required Umbraco Permissions

| Scope | Type | Required Permission | Capabilities |
| --- | --- | --- | --- |
| `mcp:read` | Read | `Merchello.Section` | Handshake, capability/mode discovery (`list_tool_collections`), authorized proposal status tracking (`list_proposals`, `get_proposal`) |
| `setup:read` / `setup:stage` | Read / Stage | `Settings.Read` / `Settings.Write` *(+ `Catalog.Write` for markets, because a market changes prices)* | Setup status, settings, multi-store discovery, markets, tax, shipping, warehouses, suppliers, custom order statuses, document templates, emails, webhooks, health checks, Config Sync export/diff; stage initial/patch setup & markets |
| `providers:read` / `providers:stage` | Read / Stage | `Settings.Read` or `Providers.Manage` / `Providers.Manage` | Inspect payment, shipping, tax, fulfilment, exchange-rate, address-lookup, and search providers (masked secrets), checkout preview; stage zero-secret handoffs & safe test-mode payment/webhook diagnostics |
| `catalog:read` / `catalog:stage` | Read / Stage | `Catalog.Read` / `Catalog.Write` | Products, bundles, stock alerts, types, collections, filters, feeds, languages & translations, price lists, DataSync runs; stage imports, patch/auto-fix uncommitted sessions, stage catalog/taxonomy/translation/bundle/price-list edits |
| `discounts:read` / `discounts:stage` | Read / Stage | `Discounts.Read` / `Discounts.Write` | List or stage discounts and upsell rules |
| `orders:read` / `orders:stage` | Read / Stage | `Orders.Read` *(+ `Discounts.Read` for gift cards)* / `Orders.Write` *(+ `Orders.Fulfil` for release, + `GiftCards.Manage` for gift cards)* | PII-minimized orders, abandoned checkouts, draft orders, subscriptions, and masked gift cards *(customer names, and searching by them, also need `customers:read` with `Customers.Read`; without it the tool or the order resource says so in `withheld`)*; stage manual orders, draft orders/quotes, gift card issuance, notes, paid Supplier Direct releases |
| `customers:read` | Read | `Customers.Read` | PII-minimized customers and segments (no bulk exports) *(the number of orders also needs `orders:read` with `Orders.Read`)* |
| `analytics:read` | Read | `Reports.Read` | Dashboard KPIs, sales analytics, and subscription MRR metrics |

`Customers.Read` covers customer records. Notes that staff wrote on orders, draft orders, and returns are shown as they are, also when they contain a name. A number that needs a permission you do not have is empty, and `withheld` says which permission it needs.

The total that staff see for a manual order is calculated in the same way as the order itself, with the store's tax settings, the customer's tax exemption and the rounding of the currency. The prices that the assistant sends are on the store's terms: with tax when the store's prices include tax, otherwise without. When the store uses a tax service such as Avalara, the shown tax comes from the store's own rates, and the reviewer is told that the service calculates the final tax when the order is created.

## Catalog: 91 Tools, 9 Resources, 5 Resource Templates & 11 Guided Prompts

- **Read & Diagnostic Tools (65):**
  - *Setup, Settings, Multi-Store, Config Sync & Health (12):* `get_setup_status`, `get_store_settings`, `list_stores`, `list_tool_collections`, `list_health_checks`, `run_health_check`, `get_health_check_details`, `get_countries_and_currencies`, `export_store_config`, `preview_store_config_diff`, `list_custom_order_statuses`, `list_document_templates`
  - *Proposal Tracking (2):* `list_proposals`, `get_proposal`
  - *Providers & Safe Diagnostics (6):* `list_available_providers`, `list_configured_providers`, `get_provider_configuration_fields`, `get_checkout_payment_preview`, `test_payment_provider`, `simulate_payment_webhook` *(includes `search` providers alongside payment, shipping, tax, fulfilment, exchange-rate, and address-lookup)*
  - *Catalog, Bundles, Inventory, Feeds & Localization (11):* `search_products`, `get_product`, `get_product_bundle`, `get_stock_alerts`, `list_product_types`, `list_collections`, `list_filter_groups`, `list_product_feeds`, `list_languages`, `get_product_translations`, `get_collection_translation`
  - *Markets & Fixed Price Lists (3):* `list_markets`, `list_price_lists`, `get_price_list`
  - *DataSync Inspection (6):* `get_datasync_overview`, `list_datasync_adapters`, `get_datasync_session`, `get_datasync_session_grid`, `list_datasync_runs`, `get_datasync_run_issues`
  - *Tax, Warehouses, Suppliers & Shipping (5):* `list_tax_groups`, `list_shipping_tax_overrides`, `list_warehouses`, `list_suppliers`, `list_shipping_options`
  - *Orders, Draft Orders, Subscriptions & Gift Cards (9):* `search_orders`, `get_order`, `get_abandoned_checkouts`, `search_draft_orders`, `get_draft_order`, `search_subscriptions`, `get_subscription`, `search_gift_cards`, `get_gift_card`
  - *Analytics, Customers, Marketing & Comms (11):* `get_sales_analytics`, `get_dashboard_stats`, `get_subscription_metrics`, `search_customers`, `get_customer`, `list_customer_segments`, `list_discounts`, `list_upsells`, `list_email_configurations`, `list_email_topics_and_templates`, `list_webhooks`
- **Guarded Write-Staging & DataSync Tools (26):**
  - *Setup, Settings, Markets & Handoff (9):* `stage_store_setup`, `stage_update_store_settings`, `stage_tax_setup`, `stage_warehouse_and_shipping_setup`, `stage_manage_market`, `stage_provider_handoff`, `stage_email_configuration`, `stage_discount`, `stage_upsell_rule`
  - *DataSync Staging (Uncommitted, 3):* `stage_product_import`, `patch_datasync_session`, `apply_datasync_autofix`
  - *Catalog, Bundles, Translations, Price Lists & Taxonomy (9):* `stage_create_product`, `stage_update_product`, `stage_bulk_catalog_update`, `stage_product_bundle`, `stage_product_translation`, `stage_manage_price_list`, `stage_manage_collection`, `stage_manage_product_type`, `stage_manage_filter_group`
  - *Operational Orders, Draft Orders & Gift Cards (5):* `stage_create_manual_order`, `stage_create_draft_order`, `stage_issue_gift_card`, `stage_add_order_note`, `stage_release_supplier_fulfilment`
- **Static Resources (`merchello://store/*`, 9):** `overview`, `setup-checklist`, `health-checks`, `providers`, `shipping-and-tax`, `catalog-summary`, `recent-proposals`, `stores`, `markets-and-pricing`
- **Dynamic Resource Templates (`resources/templates/list`, 5):** `merchello://products/{productRootId}`, `merchello://orders/{invoiceId}`, `merchello://customers/{customerId}`, `merchello://proposals/{proposalId}`, `merchello://datasync/sessions/{sessionId}`
- **Guided Prompts (11):** `setup_new_store`, `import_catalog`, `setup_payment_provider`, `setup_shipping_and_tax`, `go_live_checklist`, `daily_store_briefing`, `catalog_health_audit`, `promotion_planner`, `translate_catalog`, `setup_markets_and_pricing`, `audit_subscriptions_and_gift_cards`

## Troubleshooting

- **OAuth redirect fails behind proxy/tunnel:** Set **Public Base URL** in **Store Settings → Integrations → AI & MCP** to your exact public HTTPS origin so `.well-known` metadata and deep links match.
- **Toggles locked in Backoffice:** Check `Merchello:Mcp:AllowEnable` in `appsettings.json` (merchant-facing toggles like `Enabled`, `AllowWriteProposals`, `PublicBaseUrl`, `DailyToolCallQuota`, `DefaultRateLimitPerMinute`, `AllowedScopes` live in Backoffice).
- **`409 proposal_outdated` on Apply:** The proposal was staged before an upgrade, by a version whose preview did not list every change. Cancel it and ask your assistant for a fresh one.
- **`409 proposal_stale` or `409 store_archived` on Apply:** Underlying entity changed since staging (`proposal_stale` — stage a fresh proposal), or the target store was archived (`store_archived`).
- **`execution_partly_saved` on Apply:** One of several steps failed. The message lists what was saved and what was not. Check those records before you ask for a new proposal, so that nothing is created twice.
- **"It is not certain whether the supplier received this order" on Apply:** Look at the fulfilment status of the order and at the delivery history under **Emails** and **Webhooks**, and ask the supplier. Release the order again in the Backoffice only when the supplier does not have it. AI proposals for this order stay refused.
- **Too many tools in your IDE context window:** Append `?modes=catalog` (or `?collections=orders,customers`, `?slices=read,list,search`, `?readonly=true`) to your `/merchello/mcp` URL.
- **Coexistence with UCP:** MCP uses path-scoped `.well-known` routes (`/.well-known/oauth-protected-resource/merchello/mcp`, `/.well-known/oauth-authorization-server/merchello/oauth`), avoiding collision with UCP (`/.well-known/ucp`, `/.well-known/oauth-authorization-server`).

## Related Guides

- [Developer Setup with AI](./developer-setup-with-ai.md) · [Umbraco.AI Integration](./umbraco-ai.md) · [Configuration Reference](../getting-started/configuration-reference.md#protocols-ucp-built-in-mcp-server) · [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md) · [Product Import / Export](../products/product-import-export.md)
