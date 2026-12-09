import type { ManifestBase, ManifestElement } from "@umbraco-cms/backoffice/extension-api";

export interface MerchelloAnalyticsTimeframe {
  startDate: string;
  endDate: string;
}

export interface MerchelloAnalyticsWidgetProps {
  storeId?: string | null;
  timeframe: MerchelloAnalyticsTimeframe;
}

/**
 * Formal Umbraco Backoffice extension manifest for custom Analytics KPI/chart widgets (P6.3).
 * Elements auto-receive `storeId` and `timeframe` properties when mounted on the Analytics dashboard.
 */
export interface ManifestMerchelloAnalyticsWidget extends ManifestElement {
  type: "merchelloAnalyticsWidget";
  meta?: {
    label?: string;
    description?: string;
    columnSpan?: 1 | 2;
  };
}

export interface MerchelloOrderLineActionContext {
  invoiceId: string;
  orderId?: string;
  lineItemId: string;
  sku?: string | null;
  name?: string | null;
  quantity: number;
}

/**
 * Formal Umbraco Backoffice extension manifest for custom action buttons rendered on individual order lines (P6.3).
 */
export interface ManifestMerchelloOrderLineAction extends ManifestBase {
  type: "merchelloOrderLineAction";
  meta: {
    label: string;
    icon?: string;
    look?: "default" | "primary" | "secondary" | "outline" | "placeholder";
    color?: "default" | "positive" | "warning" | "danger";
    onExecute?: (context: MerchelloOrderLineActionContext) => void | Promise<void>;
  };
}

/**
 * Formal Umbraco Backoffice extension manifest for custom property editors rendered in Order detail (P6.3).
 * Bound to `ExtendedData` and respects read-only `ProtectedExtendedData` keys.
 */
export interface ManifestMerchelloOrderProperty extends ManifestBase {
  type: "merchelloOrderProperty";
  meta: {
    alias: string;
    label: string;
    description?: string;
    readOnly?: boolean;
    isProtected?: boolean;
  };
}

export type MerchelloBulkActionTarget = "orders" | "products" | "customers" | "gift-cards";

export interface MerchelloBulkActionContext {
  target: MerchelloBulkActionTarget;
  selectedIds: string[];
  storeId?: string | null;
}

/**
 * Formal Umbraco Backoffice extension manifest for pluggable bulk actions across
 * Orders, Products, Customers, and Gift Cards tables (P6.3).
 */
export interface ManifestMerchelloBulkAction extends ManifestBase {
  type: "merchelloBulkAction";
  meta: {
    label: string;
    icon?: string;
    targets: MerchelloBulkActionTarget[];
    color?: "default" | "positive" | "warning" | "danger";
    onExecute?: (context: MerchelloBulkActionContext) => void | Promise<void>;
  };
}

export type MerchelloExtensionManifest =
  | ManifestMerchelloAnalyticsWidget
  | ManifestMerchelloOrderLineAction
  | ManifestMerchelloOrderProperty
  | ManifestMerchelloBulkAction;

export function sortExtensionManifests<T extends ManifestBase>(manifests: readonly T[]): T[] {
  return [...manifests].sort((a, b) => (b.weight ?? 0) - (a.weight ?? 0) || a.alias.localeCompare(b.alias));
}

export function filterBulkActionsForTarget(
  manifests: readonly ManifestMerchelloBulkAction[],
  target: MerchelloBulkActionTarget,
): ManifestMerchelloBulkAction[] {
  return sortExtensionManifests(
    manifests.filter((m) => Array.isArray(m.meta?.targets) && m.meta.targets.includes(target)),
  );
}

export function isProtectedOrderProperty(
  manifest: ManifestMerchelloOrderProperty,
  protectedKeys?: readonly string[] | Record<string, unknown> | null,
): boolean {
  if (manifest.meta.readOnly || manifest.meta.isProtected) {
    return true;
  }

  if (!protectedKeys) {
    return false;
  }

  if (Array.isArray(protectedKeys)) {
    return protectedKeys.some((k) => k.toLowerCase() === manifest.meta.alias.toLowerCase());
  }

  return Object.keys(protectedKeys).some((k) => k.toLowerCase() === manifest.meta.alias.toLowerCase());
}

declare global {
  interface UmbExtensionManifestMap {
    merchelloAnalyticsWidget: ManifestMerchelloAnalyticsWidget;
    merchelloOrderLineAction: ManifestMerchelloOrderLineAction;
    merchelloOrderProperty: ManifestMerchelloOrderProperty;
    merchelloBulkAction: ManifestMerchelloBulkAction;
  }
}
