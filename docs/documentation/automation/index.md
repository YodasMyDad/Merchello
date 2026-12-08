---
title: Automation Overview
description: Visual no-code/low-code commerce workflow automation for Merchello powered by Umbraco Automate — 36 store-aware triggers, 30 actions, 5 Backoffice pickers, human approvals, scheduled digests, and RBAC-enforced guardrails.
---

# Automation (Umbraco Automate)

**`Umbraco.Community.Merchello.Automate`** connects Merchello to [Umbraco Automate](https://docs.umbraco.com/umbraco-automate) on Umbraco 17 LTS and Umbraco 18, turning Merchello's domain events and commerce services into a visual workflow builder right inside the Umbraco Backoffice—complete with **36 store-aware triggers**, **30 actions**, **branching outcomes**, **human-in-the-loop approvals**, **scheduled digests**, and **5 native Backoffice pickers** (including the **Store Picker** for multi-store workflows).

<div class="grid cards" markdown="1">

-   :material-download-outline:{ .lg .middle .merch-icon } **Install & Configure**

    ---

    Add `Umbraco.Automate` and `Umbraco.Community.Merchello.Automate` to your Umbraco site, share SQLite locally or isolate SQL Server in production, and configure optional safety switches.

    [:octicons-arrow-right-24: Installation & Database Setup](installation.md)

-   :material-shield-account-outline:{ .lg .middle .merch-icon } **Security, RBAC & Refund Caps**

    ---

    Every trigger and action runs under an Umbraco Workspace Service Account enforcing `Merchello.Section`, granular `Merchello.*` verbs, `AllowFinancialMutations = false` by default, and store-currency refund caps.

    [:octicons-arrow-right-24: Workspaces, Security & Permissions](security-and-permissions.md)

-   :material-flash-outline:{ .lg .middle .merch-icon } **36 Triggers & 30 Actions**

    ---

    Browse every store-aware event trigger (orders, custom sub-statuses, gift cards, draft orders, subscriptions, payments, fulfilment, stock, catalog, customers, GDPR, abandoned checkouts, discounts, FX) and action with filters, outcomes, and camelCase `${...}` bindings.

    [:octicons-arrow-right-24: Triggers Reference](triggers.md) &nbsp;&middot;&nbsp; [Actions Reference](actions.md)

-   :material-book-open-variant-outline:{ .lg .middle .merch-icon--emerald } **Recipes & Extending**

    ---

    Build high-value order approval holds, abandoned-cart win-back coupons, overdue B2B payment links, and GDPR erasure propagation—or call your own `IMerchelloAction` plugins and write custom steps.

    [:octicons-arrow-right-24: Workflow Recipes](recipes.md) &nbsp;&middot;&nbsp; [Loops & Custom Extensions](extending-and-loops.md)

</div>

## How Umbraco Automate Fits Alongside Merchello's Built-In Tools

Merchello already includes notifications, transactional emails, outbound webhooks, and custom Backoffice actions. Umbraco Automate complements rather than replaces them by adding visual multi-step orchestration, delays, branching, human approvals, and external connectors:

| Feature | Best Used For | Visual Builder | Multi-Step, Delays & Approvals | Runs When |
| --- | --- | --- | --- | --- |
| **Notification Handlers (C#)** | Transactional invariants, domain validation (`*ing` cancelable events), in-process business logic | No (C#) | No | Synchronous/in-process during domain mutations |
| **Merchello Email System** | Standard customer transactional emails (Order Confirmation, Shipping Update, Abandoned Cart) with Razor/MJML templates | Template editor | Single email per topic | Event-driven at priority `2100` |
| **Merchello Outbound Webhooks** | Simple, signed HTTP push notifications to external systems with retry & HMAC verification | Subscription list | Single HTTP POST | Event-driven at priority `2200` |
| **Merchello Actions (`IMerchelloAction`)** | Custom button-triggered C# tasks, downloads, or sidebar modals on specific entities | Backoffice buttons | Single action | On-demand button click *(or invoked from Automate via `merchello.invokeMerchelloAction`)* |
| **Umbraco Automate (`Merchello.Automate`)** | Multi-step business workflows: order review holds, human approvals, conditional branching, scheduled digests, cross-system Slack/Teams/CRM/ERP orchestration, dynamic win-back coupons | **Yes (Canvas)** | **Yes (Branches, Loops, Wait/Delay, Approvals, Retries, Run History)** | Event-driven (priority `2250`), Scheduled (Cron), or Manual |

## Two-Layer Zero-Coupling Architecture

Following the same design as [`Umbraco.Community.Merchello.AI`](../ai/umbraco-ai.md), core `Umbraco.Community.Merchello` has **zero runtime dependency** on Umbraco Automate:

1. **`Umbraco.Community.Merchello` (Passive Backoffice Pickers):**
   - Ships five lightweight Umbraco `propertyEditorUi` Lit components in `src/Merchello/Client/src/automate/`: `WarehousePicker`, `CustomerSegmentPicker`, `ProductFeedPicker`, `ServerSideActionPicker`, and `StorePicker`.
   - Every picker stores portable GUIDs or action keys (never environment-specific integer IDs), ensuring clean `Umbraco.Deploy.Automate` serialization across environments.
2. **`Umbraco.Community.Merchello.Automate` (Optional Companion NuGet Package):**
   - References only `Umbraco.Automate.Core` contracts and auto-composes via `MerchelloAutomateComposer` (`IDiscoverable` registers all 36 triggers and 30 actions automatically).
   - Bridges Merchello's `MerchelloNotificationPublisher` into Umbraco's `IEventAggregator` at **`[NotificationHandlerPriority(2250)]`**—running after audit/timeline (`2000`), transactional email (`2100`), and outbound webhooks (`2200`).
   - Short-circuits with **zero database queries** whenever `ITriggerSubscriptionRegistry.HasSubscribersAsync(alias)` returns `false`, `ISeedDataInstallationState.IsInstalling` is `true`, or `Merchello:Automate:Enabled` is `false`.
