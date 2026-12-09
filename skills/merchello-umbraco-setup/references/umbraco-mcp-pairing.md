# Pairing Umbraco Developer MCP + Merchello Built-In MCP

Combine Umbraco's Developer MCP (`@umbraco-cms/mcp-dev`) with Merchello's built-in `/merchello/mcp` server to keep CMS modeling separate from guarded commerce configuration and catalog operations.

## Client Configuration (`.cursor/mcp.json`, Claude Desktop, Claude Code)

```json
{
  "mcpServers": {
    "umbraco-dev": {
      "command": "npx",
      "args": ["-y", "@umbraco-cms/mcp-dev"],
      "env": {
        "UMBRACO_BASE_URL": "https://localhost:44300",
        "UMBRACO_CLIENT_ID": "umbraco-back-office-mcp",
        "UMBRACO_CLIENT_SECRET": "REPLACE_WITH_UMBRACO_API_USER_SECRET"
      }
    },
    "merchello": {
      "url": "https://localhost:44300/merchello/mcp",
      "headers": {
        "Authorization": "Bearer mch_live_REPLACE_WITH_MERCHELLO_SCOPED_KEY"
      }
    }
  }
}
```

> For cloud **Claude.ai** or **ChatGPT**, expose localhost with `devtunnel host -p 44300 --allow-anonymous` (or `cloudflared tunnel --url https://localhost:44300`), paste the tunnel URL into **Merchello → Store Settings → AI & MCP → Public Base URL**, and authenticate with OAuth 2.1 (no static API key required).

## Recommended Tool Workflow

1. **CMS Modeling (`umbraco-dev`):** Create Home/Category/Basket/Policy Document Types & templates, Element Types for product specs (attached to Merchello Product Types in Backoffice), and upload media into Umbraco Media folders.
2. **Audit & Store Setup (`merchello`):** Inspect `get_setup_status`, `get_store_settings`, `list_health_checks`, `list_available_providers`. Stage config via `stage_store_setup`, `stage_tax_setup`, and `stage_warehouse_and_shipping_setup` → hand off the Backoffice diff link (`APPLY SETUP`).
3. **Catalog Import (`merchello`):** Normalize supplier CSVs or Shopify exports and call `stage_product_import`. Resolve validation issues via `get_datasync_session_grid` (`filter: "errors"`), `apply_datasync_autofix`, and `patch_datasync_session` → share the returned `reviewUrl` so the user clicks **Commit** (1-click **Revert** supported).
4. **Zero-Secret Provider Setup (`merchello`):** Call `get_provider_configuration_fields` (check `isSensitive: true`), then `stage_provider_handoff` with non-sensitive fields only (`displayName`, `isTestMode`, public options). Send the user to `reviewUrl` (`?mcpHandoff={proposalId}`) to enter secrets directly in Backoffice, then verify via `test_payment_provider`.
5. **Pre-Launch Audit (`merchello`):** Run the `go_live_checklist` prompt (setup status, all 6 health checks, checkout payment preview, shipping coverage, and email configuration).
