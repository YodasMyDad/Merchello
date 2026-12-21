import type { SettingsTabKey } from "@settings/types/store-configuration.types.js";

export interface SettingsNavItemDefinition {
  tab: SettingsTabKey;
  labelKey: string;
  fallbackLabel: string;
  icon: string;
  instantSave?: boolean;
}

export interface SettingsNavCategoryDefinition {
  id: string;
  labelKey: string;
  fallbackLabel: string;
  items: readonly SettingsNavItemDefinition[];
}

export const SELF_SAVING_TABS: ReadonlySet<SettingsTabKey> = new Set([
  "order-statuses",
  "document-templates",
  "config-sync",
]);

export const SETTINGS_NAV_CATEGORIES: readonly SettingsNavCategoryDefinition[] = [
  {
    id: "store-operations",
    labelKey: "merchelloSettings_navCategoryStoreOperations",
    fallbackLabel: "Store & Operations",
    items: [
      {
        tab: "store",
        labelKey: "merchelloSettings_navStoreCurrency",
        fallbackLabel: "Store & Currency",
        icon: "icon-store",
      },
      {
        tab: "policies",
        labelKey: "merchelloSettings_navPoliciesLegal",
        fallbackLabel: "Policies & Legal",
        icon: "icon-document",
      },
    ],
  },
  {
    id: "orders-documents",
    labelKey: "merchelloSettings_navCategoryOrdersDocuments",
    fallbackLabel: "Orders & Documents",
    items: [
      {
        tab: "order-statuses",
        labelKey: "merchelloSettings_tabOrderStatuses",
        fallbackLabel: "Order Statuses",
        icon: "icon-tag",
        instantSave: true,
      },
      {
        tab: "document-templates",
        labelKey: "merchelloSettings_tabDocumentTemplates",
        fallbackLabel: "Document Templates",
        icon: "icon-bill",
        instantSave: true,
      },
    ],
  },
  {
    id: "checkout-branding",
    labelKey: "merchelloSettings_navCategoryCheckoutBranding",
    fallbackLabel: "Checkout & Branding",
    items: [
      {
        tab: "checkout",
        labelKey: "merchelloSettings_navCheckoutAppearance",
        fallbackLabel: "Checkout & Appearance",
        icon: "icon-shopping-basket-alt-2",
      },
    ],
  },
  {
    id: "returns-reviews",
    labelKey: "merchelloSettings_navCategoryReturnsReviews",
    fallbackLabel: "Returns & Reviews",
    items: [
      {
        tab: "returns",
        labelKey: "merchelloSettings_navReturnsRma",
        fallbackLabel: "Returns & RMA",
        icon: "icon-undo",
      },
      {
        tab: "reviews",
        labelKey: "merchelloSettings_navProductReviews",
        fallbackLabel: "Product Reviews",
        icon: "icon-rate",
      },
    ],
  },
  {
    id: "communications",
    labelKey: "merchelloSettings_navCategoryCommunications",
    fallbackLabel: "Communications",
    items: [
      {
        tab: "email",
        labelKey: "merchelloSettings_navEmailBranding",
        fallbackLabel: "Email Branding & Theme",
        icon: "icon-message",
      },
    ],
  },
  {
    id: "integrations-sync",
    labelKey: "merchelloSettings_navCategoryIntegrationsSync",
    fallbackLabel: "Integrations & Sync",
    items: [
      {
        tab: "ucp",
        labelKey: "merchelloSettings_navUniversalCommerce",
        fallbackLabel: "Universal Commerce (UCP)",
        icon: "icon-globe",
      },
      {
        tab: "mcp",
        labelKey: "merchelloSettings_tabMcp",
        fallbackLabel: "AI & MCP",
        icon: "icon-wand",
      },
      {
        tab: "config-sync",
        labelKey: "merchelloSettings_tabConfigSync",
        fallbackLabel: "Config Sync",
        icon: "icon-sync",
        instantSave: true,
      },
    ],
  },
];

export interface ParsedTabParamResult {
  tab: SettingsTabKey | null;
  redirectToSearchProviders: boolean;
}

export function resolveSettingsTabParam(tabParam: string | null | undefined): ParsedTabParamResult {
  const normalized = tabParam?.trim().toLowerCase();
  if (!normalized) {
    return { tab: null, redirectToSearchProviders: false };
  }

  switch (normalized) {
    case "store":
    case "policies":
    case "order-statuses":
    case "document-templates":
    case "checkout":
    case "checkout-appearance":
    case "checkout-flow":
    case "returns":
    case "reviews":
    case "email":
    case "ucp":
    case "mcp":
    case "config-sync":
      return { tab: normalized, redirectToSearchProviders: false };
    case "general":
      return { tab: "store", redirectToSearchProviders: false };
    case "appearance":
      return { tab: "checkout-appearance", redirectToSearchProviders: false };
    case "flow":
      return { tab: "checkout-flow", redirectToSearchProviders: false };
    case "return-reasons":
      return { tab: "returns", redirectToSearchProviders: false };
    case "search":
      return { tab: null, redirectToSearchProviders: true };
    default:
      return { tab: null, redirectToSearchProviders: false };
  }
}

export interface NumericValidationResult {
  valid: boolean;
  value?: number;
}

export function parseIntegerInRange(
  raw: string,
  min: number,
  max?: number,
): NumericValidationResult {
  const trimmed = raw.trim();
  if (!/^\d+$/.test(trimmed)) {
    return { valid: false };
  }
  const parsed = Number.parseInt(trimmed, 10);
  if (!Number.isFinite(parsed) || parsed < min) {
    return { valid: false };
  }
  if (max !== undefined && parsed > max) {
    return { valid: false };
  }
  return { valid: true, value: parsed };
}

export function parseDecimalInRange(
  raw: string,
  min: number,
  max: number,
): NumericValidationResult {
  const trimmed = raw.trim();
  if (!/^\d+(\.\d+)?$/.test(trimmed)) {
    return { valid: false };
  }
  const parsed = Number.parseFloat(trimmed);
  if (!Number.isFinite(parsed) || parsed < min || parsed > max) {
    return { valid: false };
  }
  return { valid: true, value: parsed };
}

export function isValidHttpsUrl(raw: string | null | undefined): boolean {
  const trimmed = raw?.trim() ?? "";
  if (!trimmed) return false;
  try {
    const parsed = new URL(trimmed);
    return parsed.protocol === "https:" && parsed.hostname.length > 0;
  } catch {
    return false;
  }
}
