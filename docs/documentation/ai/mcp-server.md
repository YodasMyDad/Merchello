---
description: Connect ChatGPT, Claude.ai, Claude Desktop, Cursor, and Claude Code to Merchello's built-in OAuth 2.1 Streamable HTTP MCP server with 10-layer write guardrails and zero-secret provider handoffs.
---

# Built-In MCP Server

Merchello ships a built-in **Model Context Protocol (MCP)** server (`Streamable HTTP`, JSON-RPC 2.0, negotiating MCP `2025-06-18` and `2025-03-26`) at `/merchello/mcp` with full **OAuth 2.1 + PKCE (`S256`) + Dynamic Client Registration (RFC 7591)** and **Scoped API Keys**.

Merchants and developers can connect **Claude.ai**, **ChatGPT**, **Claude Desktop**, **Cursor**, or **Claude Code** directly to their running Umbraco + Merchello store to inspect store health, run guided onboarding interviews, import messy supplier spreadsheets into DataSync, and stage safe store updates — while keeping every write guarded by Umbraco Backoffice approval and ensuring **no payment or provider secret ever touches an LLM**.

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

## Quick Start

1. Open Umbraco Backoffice → **Merchello → Store Settings → AI & MCP**.
2. Toggle **Enable MCP Server** on.
3. Optionally toggle **Allow AI Write Proposals** on if you want AI assistants to stage setup, catalog, or provider handoff proposals for your review.
4. Click **Save settings**, then click **Test MCP Connection** to verify protocol handshake, tool discovery, and resource availability.

!!! info "Off by default with a host kill-switch"
    The MCP server starts **disabled** (`MerchelloStore.Mcp.Enabled = false`). Administrators can also enforce a deployment-level kill-switch in `appsettings.json` (`"Merchello": { "Mcp": { "AllowEnable": false } }`) which immediately disables MCP endpoints and halts pending proposal execution regardless of database settings.

## Connecting AI Clients

### Claude.ai and ChatGPT (OAuth 2.1 — Recommended)

1. Copy the **MCP Server URL** from **Store Settings → AI & MCP** (e.g., `https://your-store.com/merchello/mcp`).
2. Paste it into:
   - **Claude.ai:** Settings → Connectors → Add Custom Connector
   - **ChatGPT:** Apps / Connectors → Add MCP Server
3. Click **Connect**. The client discovers Merchello's path-scoped OAuth metadata (`/.well-known/oauth-protected-resource/merchello/mcp` and `/.well-known/oauth-authorization-server/merchello/oauth`), registers dynamically, and redirects your browser to Umbraco Backoffice.
4. Sign in to Umbraco Backoffice if prompted, review the requested scopes, and click **Approve Access**.

### Claude Desktop, Cursor, and Claude Code

You can authenticate desktop and IDE clients using either OAuth via `mcp-remote` or a **Scoped API Key** (`mch_live_...`) created in **Store Settings → AI & MCP → Scoped API Keys**:

=== "Claude Desktop (`claude_desktop_config.json`)"

    ```json
    {
      "mcpServers": {
        "merchello": {
          "command": "npx",
          "args": ["-y", "mcp-remote", "https://your-store.com/merchello/mcp"]
        }
      }
    }
    ```

=== "Cursor (`.cursor/mcp.json`)"

    ```json
    {
      "mcpServers": {
        "merchello": {
          "url": "https://your-store.com/merchello/mcp",
          "headers": {
            "Authorization": "Bearer mch_live_YOUR_SCOPED_KEY"
          }
        }
      }
    }
    ```

=== "Claude Code CLI"

    ```bash
    claude mcp add --transport http merchello https://your-store.com/merchello/mcp \
      --header "Authorization: Bearer mch_live_YOUR_SCOPED_KEY"
    ```

### Localhost Development Tunnels

Cloud AI clients (**Claude.ai** and **ChatGPT**) cannot reach `https://localhost:...` directly. During local development, expose your local Umbraco site over a temporary HTTPS tunnel and paste the public tunnel URL into **Store Settings → AI & MCP → Public Base URL**:

```bash
# Visual Studio / Microsoft Dev Tunnels
devtunnel host -p 44300 --allow-anonymous

# Or Cloudflare Quick Tunnel
cloudflared tunnel --url https://localhost:44300
```

## Security Architecture (10 Write Guardrails)

Every MCP call is authorized through the **live intersection** of:

1. The credential's granted MCP scopes (`McpScopes`), **and**
2. The authorizing Umbraco user's **current** active status, `Merchello.Section` access, and granular `Merchello.*` user-group permissions (`IMerchelloPermissionEvaluator`).

Revoking a user's Umbraco permission or disconnecting an app takes effect on the very next request.

### The 10 Guardrail Layers

1. **Zero direct destructive mutations in MCP:** MCP exposes only `stage_*` tools (plus uncommitted DataSync session patching/auto-fix). There are zero delete, refund, GDPR erase, RBAC edit, or `commit_datasync_session` tools.
2. **Backoffice-only execution:** Executing or cancelling a staged proposal (`POST /umbraco/api/v1/mcp/proposals/{id}/execute`) requires an authenticated Umbraco Backoffice session; MCP OAuth tokens and API keys are rejected with `401`.
3. **Structured before/after diff preview:** Every staged proposal captures exact field-level before/after diffs, warnings, and affected counts before execution.
4. **Typed human confirmation:** High-impact proposals require an explicit non-autofocused typed confirmation phrase (e.g., `APPLY SETUP`, `SAVE PROVIDER`, `UPDATE N VARIANTS`, `CREATE ORDER`, `RELEASE FULFILMENT`).
5. **Optimistic concurrency (`SnapshotHash`):** Underlying entity state is hashed at staging time and recomputed before commit; any drift returns `409 proposal_stale`.
6. **Atomic single-use execution (CAS):** Execution transitions `Pending → Executing` via an atomic SQL `ExecuteUpdateAsync` compare-and-swap so concurrent double-clicks or replays cannot double-apply.
7. **Short proposal TTL:** Pending proposals automatically expire (`Merchello:Mcp:ProposalTtlMinutes`, default `15` minutes).
8. **Velocity & blast-radius caps:** Per-store hourly execution caps (`MaxExecutionsPerHour`, default `20`), daily record caps (`MaxAffectedRecordsPerDay`, default `500`), explicit variant GUID lists (max 100 variants per bulk update, no wildcards), and 500-row / 5 MB DataSync import staging limits.
9. **Zero-secret provider handoff:** All `stage_*` tools hard-reject sensitive keys (`secretKey`, `apiKey`, `webhookSecret`, `password`, `sk_live_...`, `whsec_...`, etc.). Provider secrets are entered exclusively into password inputs inside Umbraco Backoffice (`POST /umbraco/api/v1/mcp/proposals/{id}/complete-handoff`), encrypted via `IProviderSettingsProtector`, and never echoed back through MCP or audit logs.
10. **Prompt-injection isolation & full auditability:** User-controlled strings (product names, customer names, order notes, CSV cells) returned from MCP tools and resources are wrapped in `<untrusted>` tags with breakout sequences neutralized. Every auth event, tool invocation, and proposal lifecycle transition is logged to `merchelloAuditTrailEntries`.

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

| Scope | Type | Required Umbraco Permission | Capabilities |
| --- | --- | --- | --- |
| `mcp:read` | Read | *(Merchello section access)* | Handshake, capabilities, tool/resource discovery |
| `setup:read` | Read | `Merchello.Settings.Read` | Setup status, settings, tax, shipping, warehouses, suppliers, emails, webhooks, health checks |
| `setup:stage` | Stage | `Merchello.Settings.Write` | Stage initial store setup, settings patches, tax, warehouses/shipping, and email config |
| `providers:read` | Read | `Merchello.Settings.Read` or `Merchello.Providers.Manage` | Inspect available/configured providers (masked secrets) and checkout payment preview |
| `providers:stage` | Stage | `Merchello.Providers.Manage` | Stage zero-secret provider handoffs and run safe test-mode payment/webhook diagnostics |
| `catalog:read` | Read | `Merchello.Catalog.Read` | Search/get products, stock alerts, types, collections, filters, feeds, and DataSync sessions/runs |
| `catalog:stage` | Stage | `Merchello.Catalog.Write` | Stage DataSync product imports, patch/auto-fix uncommitted sessions, stage product & taxonomy edits |
| `discounts:read` | Read | `Merchello.Discounts.Read` | List discounts and upsell rules |
| `discounts:stage` | Stage | `Merchello.Discounts.Write` | Stage discount and upsell rule proposals |
| `orders:read` | Read | `Merchello.Orders.Read` | Search/get orders and abandoned checkouts (PII-minimized) |
| `orders:stage` | Stage | `Merchello.Orders.Write` *(+ `Orders.Fulfil` for release)* | Stage manual orders, order notes, and paid Supplier Direct fulfilment releases |
| `customers:read` | Read | `Merchello.Customers.Read` | Search/get customers and segments (PII-minimized; no bulk exports) |
| `analytics:read` | Read | `Merchello.Reports.Read` | Dashboard KPIs and sales analytics |

## Catalog of Tools, Resources & Guided Prompts

### Read-Only & Diagnostic Tools (43)

- **Setup, Settings & Health:** `get_setup_status`, `get_store_settings`, `list_health_checks`, `run_health_check`, `get_health_check_details`, `get_countries_and_currencies`
- **Providers & Safe Diagnostics:** `list_available_providers`, `list_configured_providers`, `get_provider_configuration_fields`, `get_checkout_payment_preview`, `test_payment_provider`, `simulate_payment_webhook`
- **Catalog, Inventory & Feeds:** `search_products`, `get_product`, `get_stock_alerts`, `list_product_types`, `list_collections`, `list_filter_groups`, `list_product_feeds`
- **DataSync / Import Inspection:** `get_datasync_overview`, `list_datasync_adapters`, `get_datasync_session`, `get_datasync_session_grid`, `list_datasync_runs`, `get_datasync_run_issues`
- **Tax, Warehouses, Suppliers & Shipping:** `list_tax_groups`, `list_shipping_tax_overrides`, `list_warehouses`, `list_suppliers`, `list_shipping_options`
- **Analytics, Orders, Customers & Marketing:** `get_sales_analytics`, `get_dashboard_stats`, `search_orders`, `get_order`, `get_abandoned_checkouts`, `search_customers`, `get_customer`, `list_customer_segments`, `list_discounts`, `list_upsells`, `list_email_configurations`, `list_email_topics_and_templates`, `list_webhooks`

### Guarded Write-Staging & DataSync Tools (20)

- **Onboarding, Settings & Zero-Secret Provider Handoff:** `stage_store_setup`, `stage_update_store_settings`, `stage_tax_setup`, `stage_warehouse_and_shipping_setup`, `stage_provider_handoff`, `stage_email_configuration`, `stage_discount`, `stage_upsell_rule`
- **DataSync Product Import Staging (Uncommitted):** `stage_product_import`, `patch_datasync_session`, `apply_datasync_autofix`
- **Catalog & Taxonomy Staging:** `stage_create_product`, `stage_update_product`, `stage_bulk_catalog_update`, `stage_manage_collection`, `stage_manage_product_type`, `stage_manage_filter_group`
- **Safe Operational Order Staging:** `stage_create_manual_order`, `stage_add_order_note`, `stage_release_supplier_fulfilment`

### Resources (`merchello://store/*`)

- `merchello://store/overview`
- `merchello://store/setup-checklist`
- `merchello://store/health-checks`
- `merchello://store/providers`
- `merchello://store/shipping-and-tax`
- `merchello://store/catalog-summary`
- `merchello://store/recent-proposals`

### Guided Prompts (8)

- `setup_new_store` — Interactive plain-English store onboarding interview
- `import_catalog` — Normalize spreadsheets/Shopify CSVs into a clean DataSync session
- `setup_payment_provider` — Zero-secret payment provider handoff and safe test verification
- `setup_shipping_and_tax` — Audit and stage shipping zones, rates, and tax rules
- `go_live_checklist` — Run health checks, payment preview, shipping, and email launch audit
- `daily_store_briefing` — Executive KPI, order, abandoned cart, and stock alert briefing
- `catalog_health_audit` — Find missing images, missing warehouses, low stock, and unpublished products
- `promotion_planner` — Design and stage discount/upsell campaigns for human approval

## Infrastructure Settings (`appsettings.json`)

Merchant-facing MCP toggles (`Enabled`, `AllowWriteProposals`, `PublicBaseUrl`, `DailyToolCallQuota`, `DefaultRateLimitPerMinute`, `AllowedScopes`) are stored in Backoffice (**Store Settings → AI & MCP**). Deployment-level safety limits and the host kill-switch live under `"Merchello:Mcp"` in `appsettings.json` (see [Configuration Reference](../getting-started/configuration-reference.md#built-in-mcp-server-infrastructure-merchellomcp)):

```json
{
  "Merchello": {
    "Mcp": {
      "AllowEnable": true,
      "ProposalTtlMinutes": 15,
      "AccessTokenTtlMinutes": 60,
      "RefreshTokenTtlDays": 30,
      "MaxExecutionsPerHour": 20,
      "MaxAffectedRecordsPerDay": 500
    }
  }
}
```

## Troubleshooting

- **OAuth redirect fails behind a reverse proxy or localhost tunnel:** Set **Public Base URL** in **Store Settings → AI & MCP** to your exact public HTTPS origin (e.g., `https://abc123.trycloudflare.com`) so `/.well-known/oauth-*` metadata and Backoffice deep links resolve consistently.
- **Toggles are locked in Backoffice:** Check `appsettings.json` for `"Merchello": { "Mcp": { "AllowEnable": false } }`.
- **`409 proposal_stale` on Apply:** The underlying store entity changed after the proposal was staged. Ask your AI assistant to stage a fresh preview.
- **Coexistence with UCP:** Merchello's MCP OAuth discovery uses path-scoped `.well-known` routes (`/.well-known/oauth-protected-resource/merchello/mcp` and `/.well-known/oauth-authorization-server/merchello/oauth`) so it never collides with UCP (`/.well-known/ucp`, `/.well-known/oauth-authorization-server`).

## Related Guides

- [Developer Setup with AI (llms.txt, Agent Skill & Umbraco MCP Pairing)](./developer-setup-with-ai.md)
- [Umbraco.AI Integration](./umbraco-ai.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
- [Product Import / Export (CSV)](../products/product-import-export.md)
