# Merchello Automate

Native [Umbraco Automate](https://docs.umbraco.com/umbraco-automate) integration for **Merchello** on Umbraco 17 LTS, Umbraco 18, and Umbraco 19.

Build visual, event-driven, and scheduled ecommerce workflows inside the Umbraco Backoffice — with human-in-the-loop approvals, conditional branching, single-use discount generation, multi-warehouse stock alerts, B2B payment links, and strict Umbraco RBAC + refund-cap guardrails.

## What's Included

- **45 Store-Aware Event Triggers** (`Merchello` group, optional `StoreId` filter): Orders & Custom Order Sub-Statuses, Returns/RMA (`Requested`, `Approved`, `Received`, `Refunded`), Invoices (including derived `Invoice Paid`, `Invoice Due Soon`, `Invoice Overdue`), Gift Cards (`Created`, `Redeemed`), B2B Draft Orders (`Created`, `Converted`), Subscriptions (`Created`, `Renewed`, `Paused`, `Resumed`, `Cancelled`, `Payment Failed`, `Trial Ending`, `Ended`), Payments & Disputes, Shipments & Fulfilment, Inventory & Low Stock, Products, Customers & **Zero-PII GDPR Erasure**, Abandoned Checkout Recovery, Discounts, Digital Delivery *(zero secret tokens)*, and Exchange-Rate Outage Alerts.
- **32 Store-Scoped Commerce Actions** (`Merchello` group, optional `StoreId` scope) with named branching outcomes (`Found`/`Not Found`, `In Segment`/`Not In Segment`, `In Stock`/`Low Stock`/`Out of Stock`, `Submitted`/`Failed`, `Rebuilt`/`Failed`): order/invoice/customer reads and mutations, custom sub-status updates, gift card issuance, draft order payment links, subscription pause/resume/update quantity/cancel, fulfilment submit/retry, warehouse stock queries & adjustments, single-use discount code generation, bounded invoice search, low-stock & sales summary digests, product feed rebuilds, digital download link regeneration, payment link creation, and invoking server-side `IMerchelloAction` plugins.
- **Zero Raw GUIDs — 22 Native Backoffice Pickers & 7 Searchable Sidebar Modals** (shipped passively in `Umbraco.Community.Merchello` with zero runtime dependency on Automate, plus native Umbraco CMS Member & Date pickers):
  - **Live Lookup Pickers (11):** Store, Warehouse, Customer Segment (with manual-only filtering), Product Feed, Server-Side Action, Order Custom Status, Payment Provider (with payment-link filtering), Fulfilment Provider, Exchange Rate Provider, Currency, and Customer Tag (existing tag dropdown + custom tag input).
  - **Searchable Entity Modals (11):** Product Variant, Product Root, Customer, Supplier, Discount, Invoice, Draft Order, Subscription, plus **2-step Invoice drill-down modals** for Fulfillment Orders, Payments, and Shipments.
  - Every picker integrates cleanly with Umbraco Automate's `${...}` dynamic binding toggle (`ua-bindable-editor`), sets `BindingMustResolve` on optional entity/provider fields, and stores portable GUIDs/keys/ISO codes compatible with `Umbraco.Deploy.Automate`.
- **Enterprise Security & Guardrails:**
  - Every trigger dispatch and action enforces the Workspace Service Account's `Merchello.Section` access and granular `Merchello.*` Umbraco User Group permissions (`MerchelloTriggerDispatchAuthorizer` + `MerchelloAutomateAuthorizationMiddleware`).
  - Money-movement actions (`Capture Payment`, `Void Authorization`, `Process Refund`) are **disabled by default** (`Merchello:Automate:AllowFinancialMutations = false`). When opted in, `Process Refund` enforces store-currency **`MerchelloRefundCap`** limits and cumulative per-invoice anti-split checks via `IRefundAuthorizationService`.
  - Loop protection via Umbraco Automate's `SkipOnCycle` origin-chain tracking plus per-action `SuppressReTrigger` (`MerchelloAutomateRecursionContext`).
  - Zero-overhead notification bridge (`[NotificationHandlerPriority(2250)]`) that short-circuits without DB queries when no workflow subscribes or while seed data installs.

## Version Compatibility

| `Umbraco.Community.Merchello.Automate` | Target Framework | Umbraco CMS | `Umbraco.Automate.Core` |
| --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.6.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.0.0, 19.0.0)` | `[18.6.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` |

## Installation

Install matching major versions alongside `Umbraco.Community.Merchello` and `Umbraco.Automate`:

```bash
# Umbraco 17 LTS (.NET 10, Merchello 2.x)
dotnet add package Umbraco.Automate --version 17.*
dotnet add package Umbraco.Community.Merchello.Automate --version 2.*

# Umbraco 18 (.NET 10, Merchello 3.x)
dotnet add package Umbraco.Automate --version 18.*
dotnet add package Umbraco.Community.Merchello.Automate --version 3.*

# Umbraco 19 (.NET 11, Merchello 4.x)
dotnet add package Umbraco.Automate --version 19.*
dotnet add package Umbraco.Community.Merchello.Automate --version 4.*
```

Configure Umbraco Automate's database connection (e.g., sharing Umbraco's connection string locally in `appsettings.Development.json`):

```json
{
  "Umbraco": {
    "Automate": {
      "UseNamedConnectionString": "umbracoDbDSN"
    }
  }
}
```

Zero `Program.cs` wiring required — `MerchelloAutomateComposer` registers the notification bridge, RBAC middleware, trigger authorizer, and options via `IComposer`, and Umbraco Automate discovers all 45 triggers and 32 actions via `IDiscoverable`.

Full documentation: [Merchello Automation Documentation](https://YodasMyDad.github.io/Merchello/automation/).
