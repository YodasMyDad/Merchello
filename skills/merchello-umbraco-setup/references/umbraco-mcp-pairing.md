# Pairing Umbraco Developer MCP + Merchello Built-In MCP

Combine Umbraco's Developer MCP (`@umbraco-cms/mcp-dev`) with Merchello's built-in `/merchello/mcp` server (MCP `2025-11-25`, 91 tools, 9 resources, 5 resource templates, 11 guided prompts) to keep CMS modeling separate from guarded commerce configuration and catalog operations.

## Client Configuration (`.cursor/mcp.json`, Claude Desktop, Claude Code)

Filter both servers to the exact domain you are working on to keep LLM context windows lean:

```json
{
  "mcpServers": {
    "umbraco-dev": {
      "command": "npx",
      "args": ["-y", "@umbraco-cms/mcp-dev"],
      "env": {
        "UMBRACO_BASE_URL": "https://localhost:44300",
        "UMBRACO_CLIENT_ID": "umbraco-back-office-mcp",
        "UMBRACO_CLIENT_SECRET": "REPLACE_WITH_UMBRACO_API_USER_SECRET",
        "UMBRACO_INCLUDE_TOOL_COLLECTIONS": "document,document-type,data-type,media"
      }
    },
    "merchello": {
      "url": "https://localhost:44300/merchello/mcp?modes=onboarding,catalog",
      "headers": {
        "Authorization": "Bearer mch_live_REPLACE_WITH_MERCHELLO_SCOPED_KEY"
      }
    }
  }
}
```

## VS Code / GitHub Copilot (`.vscode/mcp.json`)

```json
{
  "servers": {
    "merchello": {
      "type": "http",
      "url": "https://localhost:44300/merchello/mcp?modes=onboarding,catalog",
      "headers": {
        "Authorization": "Bearer mch_live_REPLACE_WITH_MERCHELLO_SCOPED_KEY"
      }
    }
  }
}
```

> **Tool Filtering & Multi-Store:** Append `?modes=catalog,localization`, `?collections=orders,draft-orders,subscriptions,gift-cards`, `?slices=read,list,search`, or `?readonly=true` (or matching `X-Merchello-Mcp-*` headers). Each MCP credential is pinned to its issuing store; to target a non-default store, mint a credential for that store and send `X-Merchello-Store: <storeKey>`.
>
> For cloud **Claude.ai** or **ChatGPT**, expose localhost with `devtunnel host -p 44300 --allow-anonymous` (or `cloudflared tunnel --url https://localhost:44300`), paste the tunnel URL into **Merchello → Configuration & Developer → Store Settings → Integrations & Sync → AI & MCP → Public Base URL**, and authenticate with OAuth 2.1 (no static API key required).

## Recommended Tool Workflow

1. **CMS Modeling (`umbraco-dev`):** Create Home/Category/Basket/Policy Document Types & templates, Element Types for product specs (attached to Merchello Product Types in Backoffice), and upload media into Umbraco Media folders.
2. **Audit & Store Setup (`merchello`):** Inspect `get_setup_status`, `get_store_settings`, `list_stores`, `list_health_checks`, `list_available_providers`, `export_store_config`. Stage config via `stage_store_setup`, `stage_tax_setup`, `stage_warehouse_and_shipping_setup`, `stage_manage_market`, and `stage_manage_price_list` → hand off the Backoffice diff link (`APPLY SETUP`) and track approval via `list_proposals` / `get_proposal`.
3. **Catalog Import, Bundles & Localization (`merchello`):** Normalize supplier CSVs or Shopify exports and call `stage_product_import`. Resolve validation issues via `get_datasync_session_grid` (`filter: "errors"`), `apply_datasync_autofix`, and `patch_datasync_session` → share the returned `reviewUrl` so the user clicks **Commit** (1-click **Revert** supported). Configure bundles with `stage_product_bundle` and translate into Umbraco cultures with `list_languages` + `stage_product_translation` (or the `translate_catalog` prompt).
4. **Zero-Secret Provider Setup (`merchello`):** Call `get_provider_configuration_fields` (check `isSensitive: true`), then `stage_provider_handoff` with non-sensitive fields only (`displayName`, `isTestMode`, public options). Send the user to `reviewUrl` (`?mcpHandoff={proposalId}`) to enter secrets directly in Backoffice, then verify via `test_payment_provider`.
5. **Operations & Pre-Launch Audit (`merchello`):** Run `go_live_checklist`, `daily_store_briefing`, or `audit_subscriptions_and_gift_cards` (inspecting orders, draft orders/quotes, subscriptions/MRR, and masked gift cards; stage new quotes/gift cards via `stage_create_draft_order` and `stage_issue_gift_card`).
