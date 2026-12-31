---
title: Automation (Umbraco Automate)
description: Visual no-code/low-code commerce workflow automation for Merchello powered by Umbraco Automate — installation, database setup, RBAC & refund caps, 45 store-aware triggers, 32 actions, and 22 native Backoffice pickers.
---

# Automation (Umbraco Automate)

**`Umbraco.Community.Merchello.Automate`** connects Merchello to [Umbraco Automate](https://docs.umbraco.com/umbraco-automate) on Umbraco 17 LTS, Umbraco 18, and Umbraco 19, turning Merchello's domain events and commerce services into a visual workflow builder inside Umbraco Backoffice—complete with **45 store-aware triggers**, **32 actions**, branching outcomes, human-in-the-loop approvals, scheduled digests, and **22 native Backoffice pickers** (plus Umbraco CMS Member and Date pickers) so merchants never have to hunt for or paste raw GUIDs or provider aliases.

<div class="grid cards" markdown="1">

-   :material-flash-outline:{ .lg .middle .merch-icon } **45 Triggers & 32 Actions**

    ---

    Store-aware triggers (orders, returns, custom statuses, gift cards, draft orders, subscriptions, payments, disputes, fulfilment, stock, catalog, customers, GDPR, abandoned checkouts, discounts, FX) and actions with filters, outcomes, and `${...}` bindings.

    [:octicons-arrow-right-24: Triggers Reference](triggers.md) &nbsp;&middot;&nbsp; [Actions Reference](actions.md)

-   :material-book-open-variant-outline:{ .lg .middle .merch-icon--emerald } **Recipes, Extending & Loops**

    ---

    High-value order approval holds, VIP win-back coupons, overdue B2B payment links, GDPR erasure propagation, loop prevention, custom actions, and Backoffice pickers.

    [:octicons-arrow-right-24: Recipes, Extending & Loop Prevention](extending-and-loops.md)

</div>

## How Umbraco Automate Fits Alongside Merchello's Built-In Tools

| Feature | Best Used For | Visual Builder | Multi-Step, Delays & Approvals | Runs When |
| --- | --- | --- | --- | --- |
| **Notification Handlers (C#)** | Transactional invariants, cancelable `*ing` validation, in-process logic | No (C#) | No | Synchronous/in-process during mutations |
| **Merchello Email System** | Customer transactional emails (Razor/MJML templates) | Template editor | Single email per topic | Event-driven (priority `2100`) |
| **Merchello Outbound Webhooks** | Signed HTTP push events with retries & HMAC | Subscription list | Single HTTP POST | Event-driven (priority `2200`) |
| **Merchello Actions (`IMerchelloAction`)** | Custom button-triggered C# tasks, downloads, or sidebar modals | Backoffice buttons | Single action | On-demand *(or from Automate via `merchello.invokeMerchelloAction`)* |
| **Umbraco Automate (`Merchello.Automate`)** | Order review holds, approvals, branching, scheduled digests, Slack/CRM/ERP orchestration, win-back coupons | **Yes (Canvas)** | **Yes (Branches, Loops, Delays, Approvals, Retries, History)** | Event-driven (`2250`), Scheduled (Cron), or Manual |

## Two-Layer Zero-Coupling Architecture

Core `Umbraco.Community.Merchello` has **zero runtime dependency** on Umbraco Automate:

1. **`Umbraco.Community.Merchello` (Passive Backoffice Pickers & Modals):** Ships **21** `propertyEditorUi` Lit pickers and **7** searchable sidebar modals in `src/Merchello/Client/src/automate/` (plus `Merchello.PropertyEditorUi.ProductPicker` from core property editors) covering Stores, Warehouses, Customer Segments, Product Feeds, Server-Side Actions, Order Custom Statuses, Payment/Fulfilment/Exchange-Rate Providers, Currencies, Customer Tags, Products (Variants & Roots), Customers, Suppliers, Discounts, Invoices, Draft Orders, Subscriptions, and **2-step Invoice drill-down modals** for Fulfillment Orders, Payments, and Shipments. Every picker works seamlessly with Umbraco Automate's `${...}` dynamic binding toggle (`ua-bindable-editor`) and stores portable GUIDs, keys, or ISO codes compatible with `Umbraco.Deploy.Automate`.
2. **`Umbraco.Community.Merchello.Automate` (Optional Companion Package):** References only `Umbraco.Automate.Core` contracts, auto-composes via `MerchelloAutomateComposer` (`builder.AddMerchelloAutomate()` with idempotency guard; `IDiscoverable` registers all **45 triggers** and **32 actions** with zero `Program.cs` wiring), and bridges `MerchelloNotificationPublisher` → `IEventAggregator` at **`[NotificationHandlerPriority(2250)]`** (after timeline `2000`, email `2100`, and webhooks `2200`). Short-circuits with **zero DB queries** when `ITriggerSubscriptionRegistry.HasSubscribersAsync(alias)` is `false`, `ISeedDataInstallationState.IsInstalling` is `true`, or `Merchello:Automate:Enabled` is `false`.

---

## Installation & Database Setup

| `Umbraco.Community.Merchello.Automate` | Target | Umbraco CMS | `Umbraco.Automate.Core` |
| --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.6.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.1.0, 19.0.0)` | `[18.6.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` |

=== "Umbraco 17 LTS (Merchello 2.x)"

    ```bash
    dotnet add package Umbraco.Automate --version 17.*
    dotnet add package Umbraco.Community.Merchello.Automate --version 2.*
    ```

=== "Umbraco 18 (Merchello 3.x)"

    ```bash
    dotnet add package Umbraco.Automate --version 18.*
    dotnet add package Umbraco.Community.Merchello.Automate --version 3.*
    ```

=== "Umbraco 19 (Merchello 4.x / .NET 11)"

    ```bash
    dotnet add package Umbraco.Automate --version 19.*
    dotnet add package Umbraco.Community.Merchello.Automate --version 4.*
    ```

!!! note "Required picker settings on Umbraco Automate 19"
    Umbraco Automate 19 no longer treats a picker's `min` count as "required" on its own — required Merchello action fields enforce explicit required validation in both the workflow editor and server-side action execution.

### Persistence (`appsettings.json`)

- **Local Development (Shared SQLite):** Point Umbraco Automate at `umbracoDbDSN`:
  ```json
  { "Umbraco": { "Automate": { "UseNamedConnectionString": "umbracoDbDSN" } } }
  ```
- **Production (SQL Server Recommended):** Use a dedicated SQL Server connection string (`umbracoAutomateDSN`) or shared SQL Server DB so run logs never contend with SQLite single-writer locks:
  ```json
  {
    "ConnectionStrings": { "umbracoDbDSN": "Server=...;Database=MyStore;...", "umbracoAutomateDSN": "Server=...;Database=MyStoreAutomate;..." },
    "Umbraco": { "Automate": { "UseNamedConnectionString": "umbracoAutomateDSN" } }
  }
  ```

### `Merchello:Automate` Options

| Setting | Type | Default | Description |
| --- | --- | --- | --- |
| `Enabled` | `bool` | `true` | Master kill-switch for bridging Merchello notifications into Automate triggers (disable during bulk migrations/maintenance). |
| `AllowFinancialMutations` | `bool` | `false` | Host-level opt-in switch governing money-movement actions (`Capture Payment`, `Void Authorization`, `Process Refund`). Even when `true`, Service Account RBAC and refund caps still apply. |
| `MaxSearchResults` | `int` | `50` | Upper bound (clamped `1..100`) for list/search actions (`Search Invoices`, `Get Low Stock Products`) to protect run payload sizes. |

### First-Run Backoffice Setup

1. Create an **Umbraco API User (Service Account)** in **Users** assigned to a User Group with **Merchello** section access and only the granular `Merchello.*` verbs your workflows require.
2. Create an **Automation Workspace** in **Automation → Workspaces** (e.g., `Merchello Store`) bound to that Service Account.
3. Open an automation in that workspace and verify the **Merchello** group shows all **45 triggers** and **32 actions**.

---

## Workspaces, Security & Permissions

Workflows execute in the background without an interactive human login. `Umbraco.Community.Merchello.Automate` enforces defense-in-depth at every step:

### 1. Workspace Service Accounts & Live RBAC

Every Workspace's bound Umbraco API User is evaluated live on every trigger dispatch and action call:

- **Trigger Dispatch (`MerchelloTriggerDispatchAuthorizer` / `ITriggerDispatchAuthorizer`):** Verifies `Merchello.Section` and the trigger's required read permission before dispatching a run.
- **Action Execution (`MerchelloAutomateAuthorizationMiddleware` / `IActionMiddleware`):** Inspects `[MerchelloRequiredPermission]` and verifies `IMerchelloPermissionEvaluator.HasSectionAccess` + `HasPermission` for every required verb. Missing permissions fail with `StepRunErrorCategory.Authentication` naming the exact missing verb(s).

**Recommended Workspace Isolation:**

| Workspace | Service Account Group Permissions | Example Workflows |
| --- | --- | --- |
| **Store Operations** | `Orders.Read`, `Orders.Write`, `Orders.Fulfil`, `Customers.Read`, `Customers.Write` | Order review holds, VIP tagging, fulfilment retries, shipment alerts |
| **Marketing & Growth** | `Orders.Read`, `Customers.Read`, `Customers.Write`, `Discounts.Read`, `Discounts.Write` | Abandoned checkout win-back coupons, segment promotion. Add `GiftCards.Manage` if a workflow issues gift cards |
| **Inventory & Catalog** | `Catalog.Read`, `Catalog.Write`, `Reports.Read` | Low-stock alerts, stock adjustments, product feed rebuilds |
| **Finance & Refunds** | `Orders.Read`, `Payments.Refund` + **Refund Cap** (e.g., `$50` cumulative/invoice) | Courtesy refunds up to cap *(requires `AllowFinancialMutations = true`)* |

### 2. Opt-In Financial Mutations & Store-Currency Refund Caps

- **`merchello.capturePayment`** (`Orders.Write`), **`merchello.voidAuthorization`** (`Orders.Write`), and **`merchello.processRefund`** (`Payments.Refund`) declare `RequiresFinancialMutation = true` and are **blocked by default** until `"Merchello:Automate:AllowFinancialMutations": true` is explicitly configured in `appsettings.json` (otherwise failing with `StepRunErrorCategory.Authentication` before touching `IPaymentService`).
- **`Process Refund`** additionally calls `IMerchelloAutomateAuthorizer.AuthorizeRefundAsync(...)` → **`IRefundAuthorizationService`**, evaluating the Service Account's `MerchelloRefundCap` in **canonical store currency** (via the invoice's locked `PricingExchangeRate`) with **per-invoice cumulative anti-split enforcement**.
- Refund and capture actions automatically generate deterministic idempotency keys (`automate-refund-{runId}-{stepId}` / `automate-capture-{runId}-{stepId}`, with a code for the round added in every round but the first) unless overridden, preventing duplicate refunds and captures on retries. See [Payments Inside a Loop](extending-and-loops.md#payments-inside-a-loop).

### 3. Dynamic `IMerchelloAction` Authorization

`merchello.invokeMerchelloAction` permits only `ActionBehavior.ServerSide` actions (rejecting Sidebar UI and Download actions) and checks the target action's `ActionMetadata.RequiredPermission` (or category default) against the Workspace Service Account before execution.

### 4. Personal Data in Run History

Umbraco Automate stores what each trigger and action returned, and you can see it in Run History. **Some of it is personal data**, such as the email address, name or phone number of the buyer:

- **Triggers** about orders, invoices, payments, returns, shipments, checkouts, customers, draft orders, gift cards, digital products and fulfilment.
- **Actions** *Get Customer*, *Get Invoice* and *Issue Gift Card*.

Merchello cannot remove a customer from these runs. Exports and erasures [say so](../customers/gdpr-and-privacy.md#what-you-have-to-do-yourself), and Automate deletes the runs when they are old. By default it keeps a run for 90 days, and at most 1,000 runs per automation. A shorter time is better for privacy:

```json
{
  "Umbraco": { "Automate": { "RunCleanup": { "Enabled": true, "RetentionDays": 30, "MaxRunsPerAutomation": 1000 } } }
}
```

What is never stored there:

- **`Customer Erased (GDPR)` (`merchello.customerErased`):** Emits **strictly zero PII** (`customerId`, `anonymizedAtUtc`, `anonymizedBy`, `linkedMemberDeleted`, `invoicesPreservedAndScrubbed` only).
- **Anonymized Customer Suppression:** `MerchelloAutomateNotificationBridgeHandler` skips `CustomerSavedNotification` when `customer.IsAnonymized == true` so erasure never fires `Customer Updated`.
- **No Password Reset Triggers:** `CustomerPasswordResetRequestedNotification` is excluded so reset tokens never enter run logs.
- **No Signed Download Tokens:** `Digital Product Delivered` and `Regenerate Download Links` emit safe metadata (`linkCount`, `fileNames`, `earliestExpiryUtc`), never raw HMAC `Token`/`DownloadUrl` strings.
- **No Gateway Secrets:** Payment/carrier API keys and webhook secrets never appear in trigger or action payloads.

## Related Guides

- [Triggers Reference (45 Triggers)](triggers.md) · [Actions Reference (32 Actions)](actions.md) · [Recipes, Extending & Loop Prevention](extending-and-loops.md)
- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md) · [Refunds & Refund Caps](../payments/refunds.md) · [GDPR, Privacy & Merging](../customers/gdpr-and-privacy.md)
