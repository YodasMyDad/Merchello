# Merchello Automate

Native [Umbraco Automate](https://docs.umbraco.com/umbraco-automate) integration for **Merchello** on Umbraco 17 LTS and Umbraco 18.

Build visual, event-driven, and scheduled ecommerce workflows right inside the Umbraco Backoffice—with human-in-the-loop approvals, conditional branching, single-use discount generation, multi-warehouse stock alerts, B2B payment links, and strict Umbraco RBAC + refund-cap guardrails.

## What's Included

- **36 Store-Aware Event-Driven Commerce Triggers** (`Merchello` group) with optional `StoreId` filtering (empty = all stores), covering Orders & Custom Order Sub-Statuses, Invoices (including derived `Invoice Paid`, `Invoice Due Soon`, and `Invoice Overdue`), Gift Cards (`Created`, `Redeemed`), B2B Draft Orders (`Created`, `Converted`), Subscriptions (`Created`, `Renewed`, `Cancelled`), Payments & Disputes, Shipments & Fulfilment, Inventory & Low Stock, Catalog Products, Customers & **Zero-PII GDPR Erasure**, Abandoned Checkout Recovery, Discounts, Digital Product Delivery *(zero secret tokens)*, and Exchange-Rate Outage Alerts.
- **30 Store-Scoped Commerce Actions** (`Merchello` group) with optional `StoreId` scoping and rich named branching outcomes (`Found`/`Not Found`, `In Segment`/`Not In Segment`, `In Stock`/`Low Stock`/`Out of Stock`, `Submitted`/`Failed`, `Rebuilt`/`Failed`), covering order/invoice/customer reads and mutations, custom sub-status updates, gift card issuance, draft order payment links, subscription pause/cancel, fulfilment submission/retry, warehouse stock queries & adjustments, single-use discount code generation, bounded invoice search, low-stock & sales summary digests, product feed rebuilds, digital download link regeneration, payment link creation, and calling existing server-side `IMerchelloAction` plugins.
- **5 Zero-Dependency Backoffice Pickers** (shipped passively in `Umbraco.Community.Merchello`): Store Picker, Warehouse Picker, Customer Segment Picker (including manual-only filtering), Product Feed Picker, and Server-Side Action Picker—storing portable GUIDs/keys compatible with `Umbraco.Deploy.Automate` while retaining full `${...}` dynamic binding support.
- **Enterprise Security & Guardrails:**
  - Every trigger dispatch and action execution enforces the Workspace Service Account's `Merchello.Section` access and granular `Merchello.*` Umbraco User Group permissions (`MerchelloTriggerDispatchAuthorizer` + `MerchelloAutomateAuthorizationMiddleware`).
  - Money-movement actions (`Capture Payment`, `Void Authorization`, `Process Refund`) are **disabled by default** (`Merchello:Automate:AllowFinancialMutations = false`). Even when explicitly opted in, `Process Refund` enforces native store-currency **`MerchelloRefundCap`** limits and per-invoice cumulative anti-split checks via `IRefundAuthorizationService`.
  - Built-in loop protection via Umbraco Automate's `SkipOnCycle` origin-chain tracking plus per-action `SuppressReTrigger` (`MerchelloAutomateRecursionContext`).
  - Zero-overhead notification bridge (`[NotificationHandlerPriority(2250)]`) that short-circuits without querying the database when no automation subscribes to a trigger or while seed data is installing.

## Version Compatibility

| `Umbraco.Community.Merchello.Automate` | Umbraco CMS | `Umbraco.Automate.Core` |
| --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` | `[18.6.0, 19.0.0)` |

## Installation

Install `Umbraco.Community.Merchello.Automate` matching your Merchello major version alongside `Umbraco.Community.Merchello` and `Umbraco.Automate`:

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet add package Umbraco.Automate --version 17.*
dotnet add package Umbraco.Community.Merchello.Automate --version 2.4.0

# Umbraco 18 (Merchello v3)
dotnet add package Umbraco.Automate --version 18.*
dotnet add package Umbraco.Community.Merchello.Automate --version 3.4.0
```

Configure Umbraco Automate's database connection (for example sharing Umbraco's connection string locally in `appsettings.Development.json`):

```json
{
  "Umbraco": {
    "Automate": {
      "UseNamedConnectionString": "umbracoDbDSN"
    }
  }
}
```

No extra `Program.cs` wiring is required. `MerchelloAutomateComposer` automatically registers the notification bridge, RBAC middleware, trigger authorizer, and options via Umbraco's `IComposer` discovery, and Umbraco Automate discovers all 36 triggers and 30 actions automatically via `IDiscoverable`.

Full documentation: [Merchello Automation Documentation](https://YodasMyDad.github.io/Merchello/automation/).
