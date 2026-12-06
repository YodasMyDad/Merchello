# Umbraco.Community.Merchello.AI

Native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) integration for **Merchello** on Umbraco v17+.

## What's Included

- **Backend Entity Adapters (`IAIEntityAdapter`)** for Merchello Products (with Product Type subtypes), Orders, Customer Segments, Discounts, Emails, and Upsells — paired automatically with the native frontend `uaiEntityAdapter` manifests shipped in `Umbraco.Community.Merchello`.
- **Permission-Gated Read-Only AI Tools (`AIToolBase`)** for Umbraco.AI Copilot & Agents (store overview, sales analytics, product search/details, stock alerts, order search/details, customer search/details, discounts, and abandoned checkouts). Every tool verifies that the current backoffice user has access to the `Merchello.Section` section.
- **Tool Scopes (`AIToolScopeBase`)** so administrators can grant fine-grained catalog, order, customer, analytics, or discount tool access per agent or prompt.
- **Merchello Commerce Knowledge Set (`AIKnowledgeSetBase`)** providing built-in domain context for Merchello's data model, pricing, multi-currency, variants, options, orders, and SEO conventions.

## Installation

Install `Umbraco.Community.Merchello.AI` alongside `Umbraco.Community.Merchello` and `Umbraco.AI` (plus `Umbraco.AI.Prompt` and/or `Umbraco.AI.Agent.Copilot` as desired):

```bash
dotnet add package Umbraco.Community.Merchello.AI
```

No extra startup registration is required — `MerchelloAIComposer` automatically registers the adapters and authorization services via Umbraco's `IComposer` discovery, and Umbraco.AI auto-discovers the tools, scopes, and knowledge set.
