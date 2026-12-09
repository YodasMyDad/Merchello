---
description: Connect ChatGPT, Claude.ai, Claude Desktop, Cursor, and Claude Code to Merchello's built-in OAuth 2.1 Streamable HTTP MCP server with 10-layer write guardrails and zero-secret provider handoffs.
---

# Built-In MCP Server

Merchello ships a built-in **Model Context Protocol (MCP)** server (`Streamable HTTP`, JSON-RPC 2.0, negotiating MCP `2025-06-18` and `2025-03-26`) at `/merchello/mcp` with **OAuth 2.1 + PKCE (`S256`) + Dynamic Client Registration (RFC 7591)** and **Scoped API Keys**. Connect Claude.ai, ChatGPT, Claude Desktop, Cursor, or Claude Code directly to your store while keeping every write guarded by Umbraco Backoffice approval and ensuring **no provider secret ever touches an LLM**.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root/edit/root?tab=mcp</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Store Settings AI & MCP Tab](../assets/screenshots/backoffice-mcp-settings.png){ loading=lazy }

<figcaption><strong>Store Settings → AI &amp; MCP:</strong> Live self-test handshake (63 tools, 7 resources, 8 prompts), Quick Connect setup tabs, connected OAuth apps with 1-click Disconnect, scoped API keys, and staged proposal queue.</figcaption>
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

1. Open **Merchello → Store Settings → AI & MCP**, toggle **Enable MCP Server** (and optionally **Allow AI Write Proposals**), click **Save settings**, and run **Test MCP Connection**.
2. **Claude.ai / ChatGPT (OAuth 2.1 — Recommended):** Paste `https://your-store.com/merchello/mcp` into **Settings → Connectors → Add Custom Connector** (Claude.ai) or **Apps / Connectors → Add MCP Server** (ChatGPT). The client discovers `/.well-known/oauth-protected-resource/merchello/mcp` and `/.well-known/oauth-authorization-server/merchello/oauth`, registers dynamically, and opens the Backoffice consent modal.
3. **Desktop / IDE clients** (use OAuth via `mcp-remote` or a Scoped API Key `mch_live_...` from **Store Settings → AI & MCP → Scoped API Keys**):
   - **Claude Desktop (`claude_desktop_config.json`):** `{"mcpServers":{"merchello":{"command":"npx","args":["-y","mcp-remote","https://your-store.com/merchello/mcp"]}}}`
   - **Cursor (`.cursor/mcp.json`):** `{"mcpServers":{"merchello":{"url":"https://your-store.com/merchello/mcp","headers":{"Authorization":"Bearer mch_live_YOUR_SCOPED_KEY"}}}}`
   - **Claude Code CLI:** `claude mcp add --transport http merchello https://your-store.com/merchello/mcp --header "Authorization: Bearer mch_live_YOUR_SCOPED_KEY"`
4. **Localhost tunnels (for cloud clients):** Run `devtunnel host -p 44300 --allow-anonymous` or `cloudflared tunnel --url https://localhost:44300` and set the public origin in **Store Settings → AI & MCP → Public Base URL**.

!!! info "Off by default with a host kill-switch"
    Starts disabled (`MerchelloStore.Mcp.Enabled = false`). Deployment safety limits (`AllowEnable`, `ProposalTtlMinutes: 15`, `AccessTokenTtlMinutes: 60`, `RefreshTokenTtlDays: 30`, `MaxExecutionsPerHour: 20`, `MaxAffectedRecordsPerDay: 500`) live in `appsettings.json` under `Merchello:Mcp` — setting `AllowEnable: false` acts as a host kill-switch regardless of DB settings. See [Configuration Reference](../getting-started/configuration-reference.md#protocols-ucp-built-in-mcp-server).

## Security Architecture (10 Write Guardrails)

Every MCP call is authorized through the **live intersection** of the credential's granted `McpScopes` **and** the authorizing Umbraco user's current active status, `Merchello.Section` access, and granular `Merchello.*` user-group permissions (`IMerchelloPermissionEvaluator`). Revoking a permission or disconnecting an app takes effect immediately.

1. **Zero direct destructive mutations:** Exposes only read + `stage_*` tools (plus uncommitted DataSync patching/auto-fix). Zero delete, refund, GDPR erase, RBAC edit, or `commit_datasync_session` tools.
2. **Backoffice-only execution:** `POST /umbraco/api/v1/mcp/proposals/{id}/execute` requires an authenticated Umbraco Backoffice session (MCP OAuth tokens and API keys return `401`).
3. **Structured before/after diff preview:** Every staged proposal records exact field-level diffs, warnings, and affected counts.
4. **Typed human confirmation:** High-impact proposals require typing a non-autofocused phrase (`APPLY SETUP`, `SAVE PROVIDER`, `UPDATE N VARIANTS`, `CREATE ORDER`, `RELEASE FULFILMENT`).
5. **Optimistic concurrency (`SnapshotHash`):** Entity state is hashed at staging and recomputed on execute; drift returns `409 proposal_stale`.
6. **Atomic single-use execution (CAS):** `Pending → Executing` uses an atomic SQL `ExecuteUpdateAsync` compare-and-swap to prevent double-apply/replay.
7. **Short proposal TTL:** Auto-expires after `Merchello:Mcp:ProposalTtlMinutes` (default `15` min).
8. **Velocity & blast-radius caps:** Per-store caps (`MaxExecutionsPerHour` default `20`, `MaxAffectedRecordsPerDay` default `500`), explicit variant GUID lists (max 100 per bulk update, no wildcards), and 500-row / 5 MB DataSync staging limits.
9. **Zero-secret provider handoff:** All `stage_*` tools hard-reject sensitive keys (`secretKey`, `apiKey`, `webhookSecret`, `password`, `sk_live_...`, `whsec_...`, etc.). Secrets are entered only inside Backoffice password inputs (`POST /umbraco/api/v1/mcp/proposals/{id}/complete-handoff`), encrypted via `IProviderSettingsProtector`, and never echoed to MCP or audit logs.
10. **Prompt-injection isolation & full auditability:** User-controlled strings returned from tools/resources are wrapped in `<untrusted>` tags with breakout sequences neutralized. All auth, tool, and proposal events are logged to `merchelloAuditTrailEntries`.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root/edit/root?tab=mcp&amp;mcpProposal=...</span>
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
| `mcp:read` | Read | `Merchello.Section` | Handshake, capabilities, tool/resource discovery |
| `setup:read` / `setup:stage` | Read / Stage | `Settings.Read` / `Settings.Write` | Setup status, settings, tax, shipping, warehouses, suppliers, emails, webhooks, health checks; stage initial/patch setup |
| `providers:read` / `providers:stage` | Read / Stage | `Settings.Read` or `Providers.Manage` / `Providers.Manage` | Inspect providers (masked secrets), checkout preview; stage zero-secret handoffs & safe test-mode payment/webhook diagnostics |
| `catalog:read` / `catalog:stage` | Read / Stage | `Catalog.Read` / `Catalog.Write` | Products, stock alerts, types, collections, filters, feeds, DataSync runs; stage imports, patch/auto-fix uncommitted sessions, stage catalog/taxonomy edits |
| `discounts:read` / `discounts:stage` | Read / Stage | `Discounts.Read` / `Discounts.Write` | List or stage discounts and upsell rules |
| `orders:read` / `orders:stage` | Read / Stage | `Orders.Read` / `Orders.Write` *(+ `Orders.Fulfil` for release)* | PII-minimized orders & abandoned checkouts; stage manual orders, notes, paid Supplier Direct releases |
| `customers:read` | Read | `Customers.Read` | PII-minimized customers and segments (no bulk exports) |
| `analytics:read` | Read | `Reports.Read` | Dashboard KPIs and sales analytics |

## Catalog: 63 Tools, 7 Resources & 8 Guided Prompts

- **Read & Diagnostic Tools (43):**
  - *Setup, Settings & Health:* `get_setup_status`, `get_store_settings`, `list_health_checks`, `run_health_check`, `get_health_check_details`, `get_countries_and_currencies`
  - *Providers & Safe Diagnostics:* `list_available_providers`, `list_configured_providers`, `get_provider_configuration_fields`, `get_checkout_payment_preview`, `test_payment_provider`, `simulate_payment_webhook`
  - *Catalog, Inventory & Feeds:* `search_products`, `get_product`, `get_stock_alerts`, `list_product_types`, `list_collections`, `list_filter_groups`, `list_product_feeds`
  - *DataSync Inspection:* `get_datasync_overview`, `list_datasync_adapters`, `get_datasync_session`, `get_datasync_session_grid`, `list_datasync_runs`, `get_datasync_run_issues`
  - *Tax, Warehouses, Suppliers & Shipping:* `list_tax_groups`, `list_shipping_tax_overrides`, `list_warehouses`, `list_suppliers`, `list_shipping_options`
  - *Analytics, Orders, Customers & Marketing:* `get_sales_analytics`, `get_dashboard_stats`, `search_orders`, `get_order`, `get_abandoned_checkouts`, `search_customers`, `get_customer`, `list_customer_segments`, `list_discounts`, `list_upsells`, `list_email_configurations`, `list_email_topics_and_templates`, `list_webhooks`
- **Guarded Write-Staging & DataSync Tools (20):**
  - *Setup, Settings & Handoff:* `stage_store_setup`, `stage_update_store_settings`, `stage_tax_setup`, `stage_warehouse_and_shipping_setup`, `stage_provider_handoff`, `stage_email_configuration`, `stage_discount`, `stage_upsell_rule`
  - *DataSync Staging (Uncommitted):* `stage_product_import`, `patch_datasync_session`, `apply_datasync_autofix`
  - *Catalog & Taxonomy:* `stage_create_product`, `stage_update_product`, `stage_bulk_catalog_update`, `stage_manage_collection`, `stage_manage_product_type`, `stage_manage_filter_group`
  - *Operational Orders:* `stage_create_manual_order`, `stage_add_order_note`, `stage_release_supplier_fulfilment`
- **Resources (`merchello://store/*`, 7):** `overview`, `setup-checklist`, `health-checks`, `providers`, `shipping-and-tax`, `catalog-summary`, `recent-proposals`
- **Guided Prompts (8):** `setup_new_store` (onboarding interview), `import_catalog` (CSV/Shopify DataSync staging), `setup_payment_provider` (zero-secret handoff + safe test), `setup_shipping_and_tax`, `go_live_checklist`, `daily_store_briefing`, `catalog_health_audit`, `promotion_planner`

## Troubleshooting

- **OAuth redirect fails behind proxy/tunnel:** Set **Public Base URL** in **Store Settings → AI & MCP** to your exact public HTTPS origin so `.well-known` metadata and deep links match.
- **Toggles locked in Backoffice:** Check `Merchello:Mcp:AllowEnable` in `appsettings.json` (merchant-facing toggles like `Enabled`, `AllowWriteProposals`, `PublicBaseUrl`, `DailyToolCallQuota`, `DefaultRateLimitPerMinute`, `AllowedScopes` live in Backoffice).
- **`409 proposal_stale` on Apply:** Underlying entity changed since staging; stage a fresh proposal.
- **Coexistence with UCP:** MCP uses path-scoped `.well-known` routes (`/.well-known/oauth-protected-resource/merchello/mcp`, `/.well-known/oauth-authorization-server/merchello/oauth`), avoiding collision with UCP (`/.well-known/ucp`, `/.well-known/oauth-authorization-server`).

## Related Guides

- [Developer Setup with AI](./developer-setup-with-ai.md) · [Umbraco.AI Integration](./umbraco-ai.md) · [Configuration Reference](../getting-started/configuration-reference.md#protocols-ucp-built-in-mcp-server) · [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md) · [Product Import / Export](../products/product-import-export.md)
