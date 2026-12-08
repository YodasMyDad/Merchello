import { describe, it, expect, beforeEach, vi } from "vitest";
import type {
  ManifestMerchelloAnalyticsWidget,
  ManifestMerchelloBulkAction,
  ManifestMerchelloOrderLineAction,
  ManifestMerchelloOrderProperty,
} from "@extensions/types/extension.types.js";

const registeredManifests = new Map<string, { type: string; alias: string; name: string; weight?: number; meta?: unknown }>();
const listeners = new Set<() => void>();

function notifyListeners(): void {
  for (const fn of listeners) fn();
}

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: <T extends CustomElementConstructor>(base: T) =>
    class extends base {
      observe<V>(source: { subscribe: (cb: (val: V) => void) => () => void }, cb: (val: V) => void): void {
        source.subscribe(cb);
      }
      consumeContext(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/extension-registry", () => ({
  umbExtensionsRegistry: {
    register(manifest: { type: string; alias: string; name: string; weight?: number; meta?: unknown }) {
      registeredManifests.set(manifest.alias, manifest);
      notifyListeners();
    },
    unregister(alias: string) {
      registeredManifests.delete(alias);
      notifyListeners();
    },
    byType(type: string) {
      return {
        subscribe(cb: (items: unknown[]) => void) {
          const emit = () => cb([...registeredManifests.values()].filter((m) => m.type === type));
          emit();
          listeners.add(emit);
          return () => listeners.delete(emit);
        },
      };
    },
  },
}));

import { umbExtensionsRegistry } from "@umbraco-cms/backoffice/extension-registry";
import {
  filterBulkActionsForTarget,
  isProtectedOrderProperty,
  sortExtensionManifests,
} from "@extensions/types/extension.types.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { formatDiffSummaryText, getDiffBadgeColor } from "@settings/types/config-sync.types.js";

describe("Milestone P6 Backoffice UI Extension Manifests & Config Sync", () => {
  beforeEach(() => {
    registeredManifests.clear();
  });

  it("sorts extension manifests by weight descending then alias ascending", () => {
    const items: ManifestMerchelloAnalyticsWidget[] = [
      { type: "merchelloAnalyticsWidget", alias: "b.widget", name: "B", weight: 10 },
      { type: "merchelloAnalyticsWidget", alias: "a.widget", name: "A", weight: 10 },
      { type: "merchelloAnalyticsWidget", alias: "c.widget", name: "C", weight: 50 },
    ];

    const sorted = sortExtensionManifests(items);
    expect(sorted.map((x) => x.alias)).toEqual(["c.widget", "a.widget", "b.widget"]);
  });

  it("filters merchelloBulkAction manifests accurately by target table", () => {
    const actions: ManifestMerchelloBulkAction[] = [
      {
        type: "merchelloBulkAction",
        alias: "test.p6.bulkAction.orders",
        name: "Export Orders to ERP",
        meta: { label: "Export to ERP", targets: ["orders", "gift-cards"] },
      },
      {
        type: "merchelloBulkAction",
        alias: "test.p6.bulkAction.products",
        name: "Bulk Tag Products",
        meta: { label: "Bulk Tag", targets: ["products"] },
      },
    ];

    expect(filterBulkActionsForTarget(actions, "orders").map((a) => a.alias)).toEqual(["test.p6.bulkAction.orders"]);
    expect(filterBulkActionsForTarget(actions, "gift-cards").map((a) => a.alias)).toEqual(["test.p6.bulkAction.orders"]);
    expect(filterBulkActionsForTarget(actions, "products").map((a) => a.alias)).toEqual(["test.p6.bulkAction.products"]);
    expect(filterBulkActionsForTarget(actions, "customers")).toEqual([]);
  });

  it("enforces read-only protection on ProtectedExtendedData keys", () => {
    const editableProp: ManifestMerchelloOrderProperty = {
      type: "merchelloOrderProperty",
      alias: "test.p6.orderProperty.editable",
      name: "Delivery Instructions",
      meta: { alias: "deliveryInstructions", label: "Delivery Instructions" },
    };

    const explicitProtectedProp: ManifestMerchelloOrderProperty = {
      type: "merchelloOrderProperty",
      alias: "test.p6.orderProperty.protected",
      name: "Fraud Score",
      meta: { alias: "fraudScore", label: "Fraud Score", isProtected: true },
    };

    expect(isProtectedOrderProperty(editableProp, { erpOrderId: "ERP-99" })).toBe(false);
    expect(isProtectedOrderProperty(editableProp, { deliveryInstructions: "Locked by server" })).toBe(true);
    expect(isProtectedOrderProperty(explicitProtectedProp, {})).toBe(true);
  });

  it("renders registered merchelloAnalyticsWidget and merchelloOrderLineAction slots dynamically", async () => {
    const widgetManifest: ManifestMerchelloAnalyticsWidget = {
      type: "merchelloAnalyticsWidget",
      alias: "test.p6.analyticsWidget",
      name: "Custom Margin Widget",
      elementName: "div",
      meta: { label: "Gross Margin %", description: "Live margin breakdown" },
    };
    const lineActionManifest: ManifestMerchelloOrderLineAction = {
      type: "merchelloOrderLineAction",
      alias: "test.p6.orderLineAction",
      name: "Print Label",
      meta: { label: "Print Line Label" },
    };

    umbExtensionsRegistry.register(widgetManifest);
    umbExtensionsRegistry.register(lineActionManifest);

    const analyticsSlot = document.createElement("merchello-analytics-widgets-slot");
    analyticsSlot.storeId = "store-uk";
    analyticsSlot.timeframe = { startDate: "2026-01-01", endDate: "2026-01-31" };
    document.body.appendChild(analyticsSlot);
    await analyticsSlot.updateComplete;
    await new Promise((r) => setTimeout(r, 0));

    expect(analyticsSlot.shadowRoot?.querySelector('[data-extension-alias="test.p6.analyticsWidget"]')).not.toBeNull();
    const mountedWidget = analyticsSlot.shadowRoot?.querySelector<HTMLElement & { storeId?: string; timeframe?: { startDate: string } }>(
      '.widget-host[data-widget-alias="test.p6.analyticsWidget"] > div',
    );
    expect(mountedWidget).not.toBeNull();
    expect(mountedWidget?.storeId).toBe("store-uk");
    expect(mountedWidget?.timeframe?.startDate).toBe("2026-01-01");

    const lineSlot = document.createElement("merchello-order-line-actions-slot");
    lineSlot.invoiceId = "inv-1";
    lineSlot.lineItemId = "line-1";
    lineSlot.quantity = 2;
    document.body.appendChild(lineSlot);
    await lineSlot.updateComplete;

    expect(lineSlot.shadowRoot?.querySelector('[data-extension-alias="test.p6.orderLineAction"]')).not.toBeNull();

    analyticsSlot.remove();
    lineSlot.remove();
  });

  it("formats Config Sync diff badges and dry-run/applied summaries cleanly", () => {
    expect(getDiffBadgeColor("Create")).toBe("positive");
    expect(getDiffBadgeColor("Update")).toBe("warning");
    expect(getDiffBadgeColor("Unchanged")).toBe("default");

    const previewText = formatDiffSummaryText({
      dryRun: true,
      createCount: 2,
      updateCount: 1,
      unchangedCount: 4,
      items: [],
    });
    expect(previewText).toBe("Dry-run preview: 2 to create, 1 to update, 4 unchanged.");

    const appliedText = formatDiffSummaryText({
      dryRun: false,
      createCount: 1,
      updateCount: 0,
      unchangedCount: 3,
      items: [],
    });
    expect(appliedText).toBe("Applied: 1 to create, 0 to update, 3 unchanged.");
  });
});
