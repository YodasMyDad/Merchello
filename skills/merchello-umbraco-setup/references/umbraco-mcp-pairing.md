# Pairing Umbraco Developer MCP + Merchello Built-In MCP

Combining Umbraco's official Developer MCP (`@umbraco-cms/mcp-dev`) with Merchello's built-in MCP server (`/merchello/mcp`) separates CMS schema/content creation from commerce configuration and catalog operations.

## Recommended Client Configuration

Example `.cursor/mcp.json` (or Claude Desktop / Claude Code MCP config):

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

> For cloud **Claude.ai** or **ChatGPT**, expose your local site via `devtunnel host -p 44300 --allow-anonymous` (or `cloudflared tunnel --url https://localhost:44300`), paste the tunnel URL into **Merchello → Store Settings → AI & MCP → Public Base URL**, and connect with OAuth 2.1 (no static API key needed).

## Clean Division of Responsibilities

1. **CMS Modeling (`umbraco-dev`):**
   - Create Home, Category, Basket, and Policy Document Types & templates.
   - Create Umbraco Element Types for rich product specifications (attached to Merchello Product Types in Backoffice).
   - Upload storefront banners and product media into Umbraco Media folders.
2. **Store Onboarding & Diagnostics (`merchello`):**
   - Inspect current state: `get_setup_status`, `get_store_settings`, `list_health_checks`, `list_available_providers`.
   - Stage initial store setup: `stage_store_setup` (merchant approves via Backoffice diff + `APPLY SETUP`).
   - Stage additional tax/shipping rules: `stage_tax_setup`, `stage_warehouse_and_shipping_setup`.
3. **Catalog Import (`merchello`):**
   - Normalize messy supplier CSVs, spreadsheets, or Shopify exports and call `stage_product_import`.
   - Inspect errors via `get_datasync_session_grid` (`filter: "errors"`), fix iteratively with `apply_datasync_autofix` / `patch_datasync_session`.
   - Direct the developer/merchant to the returned Backoffice `reviewUrl` to click **Commit** (supports 1-click **Revert**).
4. **Zero-Secret Provider Setup (`merchello`):**
   - Inspect fields with `get_provider_configuration_fields` (note which keys have `isSensitive: true`).
   - Call `stage_provider_handoff` with ONLY non-sensitive fields (`displayName`, `isTestMode`, non-secret options).
   - Direct the developer/merchant to the returned Backoffice `reviewUrl` (`?mcpHandoff={proposalId}`) to enter secret keys directly in Umbraco Backoffice and run `test_payment_provider`.
5. **Pre-Launch Audit (`merchello`):**
   - Run `go_live_checklist` prompt (executes setup status, all health checks, checkout payment preview, shipping coverage, and email configuration checks).
