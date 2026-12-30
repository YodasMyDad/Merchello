---
title: Backoffice UI Extension Manifests
description: Extend the Merchello Backoffice cleanly using formal Umbraco extension manifests for Analytics widgets, Order line actions, Order properties, and Table bulk actions.
---

# Backoffice UI Extension Manifests

Agencies frequently need to embed client-specific ERP status cards on the Analytics dashboard, add custom "Print Courier Label" buttons directly onto individual order lines, display custom order metadata fields, or add bulk actions across Orders, Products, Customers, and Gift Cards—without forking Merchello's source code.

Merchello exports **4 formal Umbraco Backoffice extension manifest types** (`src/extensions/`) that plug directly into Umbraco's `umbExtensionsRegistry` and render zero overhead until registered.

## Extension Slots Across the Backoffice

```mermaid
flowchart LR
    Reg["umbExtensionsRegistry\nYour umbraco-package.json / manifests.ts"] --> W["merchelloAnalyticsWidget\nAnalytics Dashboard (merchello-analytics-widgets-slot)\nReceives storeId & timeframe"]
    Reg --> L["merchelloOrderLineAction\nOrder Detail Line Items (merchello-order-line-actions-slot)\nReceives invoiceId, lineItemId, quantity (+ optional orderId, sku, name)"]
    Reg --> P["merchelloOrderProperty\nOrder Detail Sidebar (merchello-order-properties-slot)\nBound to ExtendedData; respects ProtectedExtendedData"]
    Reg --> B["merchelloBulkAction\nOrders / Products / Customers / Gift Cards\nReceives target, selectedIds, storeId"]
```

## Available Extension Types

| Extension Type | Where It Renders | Key `meta` Fields |
| --- | --- | --- |
| **`merchelloAnalyticsWidget`** | Bottom grid of **Merchello → Sales → Analytics** | `label`, `description`, `columnSpan` (`1` or `2`); mounts custom `element`/`js`/`elementName` web components with live `storeId` & `timeframe` properties |
| **`merchelloOrderLineAction`** | Inline next to every line item on **Order Detail** | `label`, `icon`, `look`, `color`, `onExecute(context)` (caught errors display a Backoffice notification toast) |
| **`merchelloOrderProperty`** | Sidebar card on **Order Detail** | `alias`, `label`, `description`, `readOnly`, `isProtected`; editable values persist via `PUT /umbraco/api/v1/orders/{invoiceId}/extended-data` (`OrdersWrite`), while keys in `ProtectedExtendedData` are locked read-only in both UI and API. Choose an alias of your own: the API refuses the names Merchello uses for its own records on the invoice, such as payments, refunds, links and tax |
| **`merchelloBulkAction`** | Toolbar slot on target list tables | `label`, `icon`, `targets` (`"orders" \| "products" \| "customers" \| "gift-cards"`), `color`, `onExecute(context)` |

## Developer Example (Umbraco Backoffice Extension Manifest)

Register manifests in your Umbraco Backoffice plugin bundle (`umbraco-package.json` or an Umbraco `entryPoint` module calling `umbExtensionsRegistry.registerMany(...)`) using the standard Umbraco `ManifestBase` shape:

```typescript
import type { UmbEntryPointOnInit } from "@umbraco-cms/backoffice/extension-api";

export const onInit: UmbEntryPointOnInit = (_host, extensionRegistry) => {
  extensionRegistry.registerMany([
    {
      type: "merchelloAnalyticsWidget",
      alias: "MyAgency.Analytics.GrossMarginWidget",
      name: "Gross Margin Widget",
      weight: 100,
      js: () => import("./gross-margin-widget.element.js"),
      meta: {
        label: "Net Contribution Margin",
        description: "Live margin breakdown synced from ERP",
        columnSpan: 2,
      },
    },
    {
      type: "merchelloOrderLineAction",
      alias: "MyAgency.OrderLine.PrintEngravingTicket",
      name: "Print Engraving Ticket",
      meta: {
        label: "Engraving Ticket",
        icon: "icon-print",
        onExecute: async ({ invoiceId, lineItemId, sku }: { invoiceId: string; lineItemId: string; sku?: string | null }) => {
          window.open(`/api/my-erp/engraving/${invoiceId}/${lineItemId}?sku=${encodeURIComponent(sku ?? "")}`, "_blank");
        },
      },
    },
    {
      type: "merchelloOrderProperty",
      alias: "MyAgency.OrderProperty.ErpReference",
      name: "ERP Reference",
      meta: {
        alias: "erpOrderReference",
        label: "ERP Sales Order #",
        isProtected: true, // Always rendered read-only
      },
    },
    {
      type: "merchelloBulkAction",
      alias: "MyAgency.Bulk.ExportToWarehouse",
      name: "Export Selected Orders",
      meta: {
        label: "Push to WMS",
        icon: "icon-truck",
        targets: ["orders"],
        onExecute: async ({ selectedIds }: { selectedIds: string[] }) => {
          await fetch("/api/my-wms/push", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ ids: selectedIds }),
          });
        },
      },
    },
  ]);
};
```

!!! warning "Protected Order Properties Stay Server-Only"
    Any key present in `ProtectedExtendedData` (or marked `isProtected: true` / `readOnly: true` in the manifest) is automatically locked as read-only in the UI and is never exposed on public storefront/checkout APIs.

## Related Guides

- [Backoffice UI Development](../backoffice/backoffice-overview.md)
- [Actions System](../advanced/actions-system.md)
- [Config Sync, uSync & Deploy](config-sync-and-devops.md)
