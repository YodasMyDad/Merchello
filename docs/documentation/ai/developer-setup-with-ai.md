---
description: Go from dotnet new umbraco to a live Merchello ecommerce store in minutes by combining llms.txt, the Merchello Agent Skill, Umbraco's @umbraco-cms/mcp-dev, and Merchello's built-in MCP server.
---

# Developer Setup with AI

Merchello is designed to make both **code-first Umbraco development** and **live store configuration** fast and accurate with AI coding assistants (Claude Code, Cursor, Antigravity, VS Code Copilot, Windsurf, and Codex).

## The Four Building Blocks

| Layer | What It Provides | When You Use It |
| --- | --- | --- |
| **`llms.txt` & `llms-full.txt`** | Machine-readable index and full-text Merchello v2/v3/v4 documentation at `/llms.txt` and `/llms-full.txt` on the docs site | Pre-install & coding: give any LLM authoritative Merchello APIs and invariants in one fetch |
| **Merchello Agent Skill (`skills/merchello-umbraco-setup/`)** | Step-by-step installation, Razor storefront, headless SPA, and custom provider playbook + code templates | Coding inside Claude Code, Cursor, Antigravity, Codex, or Copilot |
| **Umbraco Developer MCP (`@umbraco-cms/mcp-dev`)** | Official Umbraco CMS MCP server for creating Document Types, Data Types, Media, and Content pages | Scaffolding Umbraco CMS content models, home/category/basket pages, and media |
| **Merchello Built-In MCP (`/merchello/mcp`)** | Built-in OAuth 2.1 commerce MCP server (`2025-11-25`) with 91 tools, 9 resources, 5 resource templates, 11 prompts, and Umbraco-style mode/collection/slice filtering | Configuring stores, tax, shipping, markets & price lists, multi-language translations, bundles, DataSync imports, draft orders, gift cards, subscriptions, Config Sync, and zero-secret provider handoffs |

## End-to-End Workflow: From `dotnet new umbraco` to Live Store

### 1. Load the Merchello Context (`llms.txt` or Agent Skill)

Point your AI coding assistant at Merchello's published `llms.txt` or install the repository skill from [`skills/merchello-umbraco-setup/`](https://github.com/YodasMyDad/Merchello/tree/main/skills/merchello-umbraco-setup):

- **Curated docs index:** `https://YodasMyDad.github.io/Merchello/llms.txt`
- **Full key docs bundle:** `https://YodasMyDad.github.io/Merchello/llms-full.txt`
- **Agent Skill:** Copy `skills/merchello-umbraco-setup/` into your agent's skills directory (e.g., `.agents/skills/merchello-umbraco-setup/`, `.claude/skills/merchello-umbraco-setup/`, or `.cursor/skills/merchello-umbraco-setup/`).

### 2. Install Merchello and Boot Umbraco

Ask your coding agent to install the matching Merchello package (`2.x` for Umbraco 17 LTS, `3.x` for Umbraco 18, `4.x` for Umbraco 19 / `.NET 11`) and wire `.AddMerchello()` in `Program.cs`:

```bash
# Umbraco 17 LTS (use 3.* for Umbraco 18, or 4.* for Umbraco 19 / .NET 11)
dotnet add package Umbraco.Community.Merchello --version 2.*
```

```csharp
using Merchello;

var builder = WebApplication.CreateBuilder(args);

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello()
    .Build();

var app = builder.Build();
await app.BootUmbracoAsync();

app.UseUmbraco()
    .WithMiddleware(u => { u.UseBackOffice(); u.UseWebsite(); })
    .WithEndpoints(u => { u.UseBackOfficeEndpoints(); u.UseWebsiteEndpoints(); });

await app.RunAsync();
```

Merchello shares Umbraco's existing SQLite or SQL Server database and applies its own EF Core migrations automatically on startup.

### 3. Pair Umbraco MCP (`@umbraco-cms/mcp-dev`) + Merchello MCP (`/merchello/mcp`)

Running both MCP servers side-by-side gives your AI assistant clean separation of responsibilities:

| Responsibility | MCP Server |
| --- | --- |
| Umbraco Document Types, Element Types (for custom product properties), Data Types, Media folders, Home/Category/Basket CMS nodes | **Umbraco Developer MCP** (`@umbraco-cms/mcp-dev`) |
| Store currency & mode, multi-store discovery, markets & price lists, product/collection translations, bundles, tax & shipping rates, DataSync CSV imports, subscriptions/gift cards/draft orders, Config Sync export & dry-run diff, zero-secret payment provider handoff, health checks | **Merchello Built-In MCP** (`/merchello/mcp`) |

Example `.cursor/mcp.json` pairing both servers with lean tool filtering so neither server bloats your LLM context window:

```json
{
  "mcpServers": {
    "umbraco-dev": {
      "command": "npx",
      "args": ["-y", "@umbraco-cms/mcp-dev"],
      "env": {
        "UMBRACO_BASE_URL": "https://localhost:44300",
        "UMBRACO_CLIENT_ID": "umbraco-back-office-mcp",
        "UMBRACO_CLIENT_SECRET": "your-umbraco-api-user-secret",
        "UMBRACO_INCLUDE_TOOL_COLLECTIONS": "document,document-type,data-type,media"
      }
    },
    "merchello": {
      "url": "https://localhost:44300/merchello/mcp?modes=onboarding,catalog",
      "headers": {
        "Authorization": "Bearer mch_live_YOUR_MERCHELLO_KEY"
      }
    }
  }
}
```

Example **VS Code / GitHub Copilot** (`.vscode/mcp.json`):

```json
{
  "servers": {
    "merchello": {
      "type": "http",
      "url": "https://localhost:44300/merchello/mcp?modes=onboarding,catalog",
      "headers": {
        "Authorization": "Bearer mch_live_YOUR_MERCHELLO_KEY"
      }
    }
  }
}
```

Swap `?modes=...` to match your current task (`onboarding`, `catalog`, `operations`, `marketing`, `localization`, `devops`, or `readonly`), or pass `X-Merchello-Store: <storeKey>` in multi-store installations.

### 4. Configure the Store and Import Products via Guarded AI Proposals

1. Enable MCP in Umbraco Backoffice (**Merchello → Store Settings → Integrations → AI & MCP**), optionally enable **Allow AI Write Proposals**, and mint a scoped API key (or sign in via OAuth 2.1).
2. Ask your AI assistant to run the `setup_new_store` prompt — it interviews you for currency, country, tax, and shipping, then returns a Backoffice review link where you inspect the diff and type `APPLY SETUP`.
3. Paste or attach a supplier CSV, Shopify export, or plain-English product list and run `import_catalog` — Merchello stages a validated `DataSyncSession`, iterates any validation issues down to zero, and gives you a direct link to review the DataSync grid and start the import. For existing products, fields that the assistant does not send stay as they are, and clearing values needs your confirmation in step 4.
4. Ask to configure Stripe/PayPal/Braintree via `setup_payment_provider` — Merchello stages non-sensitive settings and opens a Backoffice **Secure Provider Handoff** modal where you paste secret keys directly into Umbraco without ever sharing them with the LLM.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-product-import-export/edit/import-export/view/workbench?sessionId=...</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![AI-Staged Product Import in DataSync Workbench](../assets/screenshots/backoffice-mcp-datasync-workbench.png){ loading=lazy }

<figcaption><strong>AI-Staged DataSync Imports:</strong> <code>stage_product_import</code> converts structured catalog drafts or messy CSVs into a validated Backoffice session ready for the dry-run preview and import.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-providers/edit/providers?mcpHandoff=...</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Zero-Secret Payment Provider Handoff](../assets/screenshots/backoffice-mcp-provider-handoff.png){ loading=lazy }

<figcaption><strong>Zero-Secret Payment Setup:</strong> AI stages provider config and webhook URLs while merchants enter Stripe/PayPal/Braintree credentials directly inside Umbraco Backoffice.</figcaption>
</figure>
</div>

### 5. Scaffold Storefront Views or Headless SPA

Use the Agent Skill templates (or `llms-full.txt`) to scaffold `Views/Products/Default.cshtml`, basket/mini-cart UI, and currency/country switchers backed by Merchello's single-source-of-truth services (`IStorefrontContextService`, `ICheckoutService`, `/api/merchello/storefront/*`, `/api/merchello/checkout/*`, and Umbraco Content Delivery API value converters).

## Related Guides

- [Built-In MCP Server](./mcp-server.md)
- [Umbraco.AI Integration](./umbraco-ai.md)
- [Installing Merchello](../getting-started/installation.md)
- [Building Product Views](../products/product-views.md)
- [Headless & SPA Guide](../getting-started/headless-spa-guide.md)
