---
title: Umbraco.AI Overview & Installation
description: Install and configure Umbraco.Community.Merchello.AI for contextual Copilot tools, Prompt editing on products/discounts/emails/upsells, and MerchelloKnowledgeSet on Umbraco 17 LTS and 18.
---

# Umbraco.AI Integration

Merchello integrates natively with [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) on Umbraco 17 LTS and Umbraco 18, allowing editors and merchants to use Umbraco's **Prompts**, **TipTap AI toolbar**, **Contextual Copilot**, and **Knowledge Sets** directly on Merchello products, orders, customer segments, discounts, emails, and upsells—with the exact same UX as native Umbraco CMS content.

## Two-Layer Zero-Coupling Architecture

Integration is split cleanly into two layers so core Merchello has **zero runtime dependency** on Umbraco.AI:

1. **`Umbraco.Community.Merchello` (Built-In Frontend Support):**
   - Ships passive `uaiEntityAdapter` manifests in `src/Merchello/Client/src/ai/` (`Products`, `Orders`, `Customer Segments`, `Discounts`, `Emails`, `Upsells`). When Umbraco.AI is not installed, Umbraco's extension registry safely ignores them.
   - Exposes Umbraco 17.8+ reactive workspace identity (`unique`, `name`, `UmbEntityContext`) and `UMB_CONTENT_WORKSPACE_CONTEXT` / `UMB_PROPERTY_STRUCTURE_WORKSPACE_CONTEXT` primitives on the Product workspace so `Umbraco.AI.Prompt` attaches to product fields, TipTap descriptions, and custom Element Type properties automatically.
   - Provides `en` localization labels and descriptions (`uaiToolScope_*`) for Merchello's AI tool scopes.
2. **`Umbraco.Community.Merchello.AI` (Optional Companion NuGet Package):**
   - Registers 6 backend `IAIEntityAdapter` implementations (including Product Type subtypes for Prompt scoping).
   - Auto-registers **7 `AIToolScopeBase` scopes** and **18 permission-gated `AIToolBase` commerce tools** (15 read-only + 3 guarded Backoffice staging tools sharing Merchello's MCP proposal & DataSync guardrails).
   - Auto-registers **`MerchelloKnowledgeSet`** (`id: "merchello"`), supplying Merchello's domain model, pricing/multi-currency rules, SEO conventions, and zero-secret setup rules to LLMs on demand.

## Version Compatibility

| `Umbraco.Community.Merchello.AI` | Umbraco CMS | `Umbraco.AI.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` *(17.8.2+ recommended)* | `[17.9.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.9.0, 19.0.0)` |

## Installation

Install `Umbraco.Community.Merchello.AI` matching your Merchello major version alongside `Umbraco.Community.Merchello` and the Umbraco.AI packages you want to enable:

=== "Umbraco 17 LTS (Merchello 2.x)"

    ```bash
    dotnet add package Umbraco.AI --version 17.*
    dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0

    # Optional add-ons
    dotnet add package Umbraco.AI.Prompt --version 17.*
    dotnet add package Umbraco.AI.Agent.Copilot --version 17.*
    ```

=== "Umbraco 18 (Merchello 3.x)"

    ```bash
    dotnet add package Umbraco.AI --version 18.*
    dotnet add package Umbraco.Community.Merchello.AI --version 3.4.0

    # Optional add-ons
    dotnet add package Umbraco.AI.Prompt --version 18.*
    dotnet add package Umbraco.AI.Agent.Copilot --version 18.*
    ```

!!! note "Install `Umbraco.AI` alongside `Umbraco.Community.Merchello.AI`"
    `Umbraco.Community.Merchello.AI` references only `Umbraco.AI.Core` contracts so it stays decoupled from specific database or LLM provider packages. Your host site must install `Umbraco.AI` (plus at least one AI provider package such as `Umbraco.AI.OpenAI` or `Umbraco.AI.Anthropic`) to supply runtime services and persistence.

## Automatic Composition & Singleton DI Safety

No manual `Program.cs` registration is required:

- `MerchelloAIComposer` automatically invokes `builder.AddMerchelloAI()` during Umbraco startup to register the 6 backend entity adapters and `IMerchelloAIToolAuthorizer`.
- Umbraco.AI discovers all 18 tools, 7 scopes, and `MerchelloKnowledgeSet` automatically via `IDiscoverable`.
- Because Umbraco.AI registers adapters and tools as **singletons**, every Merchello AI adapter and tool injects `IServiceScopeFactory` and resolves `IMerchelloAIToolAuthorizer` and scoped Merchello services inside a fresh `IServiceScope` per invocation—preventing captive scoped DbContext bugs.

## Deep-Dive Guides

- **[Entity Adapters & Prompts](umbraco-ai-entity-adapters.md):** Supported entities, editable vs read-only properties, Product Type subtypes, TipTap & Element Type editing, and workspace context mechanics.
- **[Copilot Tools, Scopes & Knowledge Set](umbraco-ai-copilot-tools.md):** Complete reference for all 18 tools, 7 permission scopes, RBAC enforcement, guarded setup staging, and `MerchelloKnowledgeSet`.
- **[Built-In MCP Server](mcp-server.md):** Connecting external clients (Claude, ChatGPT, Cursor) over OAuth 2.1 + PKCE.
- **[Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md):** Configuring Umbraco User Group permissions consumed by `IMerchelloAIToolAuthorizer`.
