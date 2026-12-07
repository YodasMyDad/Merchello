# Merchello AI

Native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) integration for **Merchello** on Umbraco v17+.

## What's Included

- **Backend Entity Adapters (`IAIEntityAdapter`)** for Merchello Products (with Product Type subtypes), Orders, Customer Segments, Discounts, Emails, and Upsells, paired automatically with the native frontend `uaiEntityAdapter` manifests shipped in `Umbraco.Community.Merchello`.
- **Permission-Gated Read-Only AI Tools (`AIToolBase`)** for Umbraco.AI Copilot & Agents (store overview, sales analytics, product search/details, stock alerts, order search/details, customer search/details, discounts, and abandoned checkouts). Every tool verifies both `Merchello.Section` access and the matching granular Umbraco User Group permission verb (`Merchello.Catalog.Read`, `Merchello.Orders.Read`, `Merchello.Customers.Read`, `Merchello.Discounts.Read`, `Merchello.Reports.Read`) via `IMerchelloAIToolAuthorizer`.
- **Tool Scopes (`AIToolScopeBase`)** so administrators can grant fine-grained catalog, order, customer, analytics, or discount tool access per agent or prompt.
- **Merchello Commerce Knowledge Set (`AIKnowledgeSetBase`)** providing built-in domain context for Merchello's data model, pricing, multi-currency, variants, options, orders, and SEO conventions.

## Version Compatibility

| `Umbraco.Community.Merchello.AI` | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` | `[17.9.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |

## Installation

Install `Umbraco.Community.Merchello.AI` matching your Merchello major version alongside `Umbraco.Community.Merchello` and `Umbraco.AI` (plus `Umbraco.AI.Prompt` and/or `Umbraco.AI.Agent.Copilot` as desired):

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet add package Umbraco.AI
dotnet add package Umbraco.Community.Merchello.AI --version 2.3.0

# Umbraco 18 (Merchello v3)
dotnet add package Umbraco.AI
dotnet add package Umbraco.Community.Merchello.AI --version 3.3.0
```

No extra startup registration is required. `MerchelloAIComposer` automatically registers the adapters and authorization services via Umbraco's `IComposer` discovery, and Umbraco.AI auto-discovers the tools, scopes, and knowledge set.

Full documentation: [Umbraco.AI Integration](https://YodasMyDad.github.io/Merchello/ai/umbraco-ai/).
