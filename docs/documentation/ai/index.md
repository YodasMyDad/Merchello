---
title: AI & Agents Overview
description: Native Umbraco.AI integration, Built-In OAuth 2.1 MCP Server with guarded setup proposals, and Universal Commerce Protocol (UCP) in Merchello.
---

# AI & Agents

Merchello provides a complete, security-first AI stack across three complementary capabilities—covering backoffice editorial productivity, external AI assistants, and autonomous shopping agents:

<div class="grid cards" markdown="1">

-   :material-auto-fix:{ .lg .middle .merch-icon } **Umbraco.AI Companion Package**

    ---

    Use Umbraco's native **Prompts**, **TipTap AI toolbar**, **Contextual Copilot**, and **Knowledge Sets** directly inside Merchello products, orders, returns, subscriptions, customer segments, discounts, emails, and upsells—backed by 8 entity adapters, 3 Context Resource Types, 28 permission-gated tools (25 read + 3 staging), and 7 scopes.

    [:octicons-arrow-right-24: Overview, Adapters & Copilot Tools](umbraco-ai.md) &nbsp;&middot;&nbsp; [Entity Adapters](umbraco-ai.md#entity-adapters-prompts) &nbsp;&middot;&nbsp; [Copilot Tools & Knowledge Set](umbraco-ai.md#copilot-tools-scopes-knowledge-set)

-   :material-shield-lock-outline:{ .lg .middle .merch-icon } **Built-In OAuth 2.1 MCP Server**

    ---

    Connect Claude.ai, ChatGPT, Claude Desktop, Cursor, VS Code Copilot, or Claude Code directly to your running store at `/merchello/mcp` with 91 tools, 9 resources, 5 resource templates, 11 guided prompts, mode/collection/slice filtering, diff-previewed Backoffice proposals, and zero-secret provider handoffs.

    [:octicons-arrow-right-24: MCP Server & Guardrails](mcp-server.md) &nbsp;&middot;&nbsp; [Developer Setup with AI](developer-setup-with-ai.md)

-   :material-cart-arrow-right:{ .lg .middle .merch-icon--emerald } **Agentic Commerce (UCP)**

    ---

    Expose your catalog, checkout sessions, discounts, and order updates to external AI shopping agents over the open **Universal Commerce Protocol** with cryptographic signing, idempotency, and per-capability toggles.

    [:octicons-arrow-right-24: Universal Commerce Protocol (UCP)](../ucp/ucp-overview.md)

</div>

## Choosing the Right Integration

| Capability | Primary Audience | Runs Inside | Security & Write Model | Package Required |
| --- | --- | --- | --- | --- |
| **Umbraco.AI Package** | Backoffice editors, merchandisers, store managers | Umbraco Backoffice (`Umbraco.AI.Prompt`, `Umbraco.AI.Agent.Copilot`) | Live Backoffice user session + `Merchello.Section` + granular `Merchello.*` verbs + per-store RBAC; 25 read tools + 3 guarded proposal-staging tools *(gated by store MCP write-proposal policy or explicit `Merchello:Mcp:AllowCopilotWriteProposals: true`)* | `Umbraco.AI` + `Umbraco.Community.Merchello.AI` |
| **Built-In MCP Server** | External AI clients (Claude, ChatGPT, Cursor, VS Code Copilot, Claude Code) | Streamable HTTP JSON-RPC 2.0 (`2025-11-25`) at `/merchello/mcp` | Off by default (`MerchelloStore.Mcp.Enabled = false`, plus optional `Merchello:Mcp:AllowEnable = false` host kill-switch); OAuth 2.1 + PKCE (`S256`) or Scoped API Keys; 65 read + 26 `stage_*` tools with mode/collection/slice/readonly filtering; Backoffice human approval with typed confirmation; hard secret rejection | Built into `Umbraco.Community.Merchello` |
| **Universal Commerce Protocol (UCP)** | Autonomous shopping agents & third-party marketplaces | REST protocol endpoints + `/.well-known/ucp` | Request signing, allowed-agent policy, idempotency store, and `Invoice.Source = "ucp"` attribution | Built into `Umbraco.Community.Merchello` |

## Shared Security & Zero-Secret Philosophy

Both **`Umbraco.Community.Merchello.AI`** and Merchello's **Built-In MCP Server** share the exact same guardrail engine:

1. **Secrets Never Touch LLMs:** Payment API keys, webhook signing secrets, carrier tokens, and SMTP/SFTP credentials are masked on read (`"********"`) and hard-rejected on write (`McpOutputFilter.ContainsSensitiveKeyOrSecret`). Instead, AI tools stage non-sensitive settings and generate a secure **Backoffice Provider Handoff** link where a human enters secrets directly into encrypted storage (`IProviderSettingsProtector`).
2. **Staged Proposals, Never Blind Mutations:** Setup changes and catalog imports create short-lived `Pending` proposals or uncommitted `DataSyncSession`s with deterministic before/after diffs, optimistic concurrency (`SnapshotHash`), and explicit human confirmation inside Umbraco Backoffice.
3. **Live Umbraco RBAC Intersection:** Every AI tool call checks both `Merchello.Section` access and the matching granular `Merchello.*` permission verb from the acting user's live Umbraco User Groups—never bypassing backoffice security.

!!! tip "Looking for event-driven workflow automation?"
    AI tools excel at interactive authoring, analysis, and guided setup. For deterministic, event-driven background workflows with human approvals, scheduled digests, and Slack/ERP orchestration, see the dedicated **[Automation](../automation/index.md)** section powered by `Umbraco.Community.Merchello.Automate`.
