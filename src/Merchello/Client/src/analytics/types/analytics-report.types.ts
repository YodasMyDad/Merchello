import type { AnalyticsReportTab } from "@analytics/types/analytics.types.js";
import {
  MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

export type AnalyticsChildReportKey = Exclude<AnalyticsReportTab, "overview">;

export interface AnalyticsReportDefinition {
  key: AnalyticsChildReportKey;
  entityType: string;
  workspaceAlias: string;
  labelKey: string;
  fallbackLabel: string;
  icon: string;
}

export const MERCHELLO_ANALYTICS_TAX_WORKSPACE_ALIAS = "Merchello.Analytics.Tax.Workspace";
export const MERCHELLO_ANALYTICS_PRODUCTS_WORKSPACE_ALIAS = "Merchello.Analytics.Products.Workspace";
export const MERCHELLO_ANALYTICS_DIMENSIONS_WORKSPACE_ALIAS = "Merchello.Analytics.Dimensions.Workspace";
export const MERCHELLO_ANALYTICS_PAYMENTS_WORKSPACE_ALIAS = "Merchello.Analytics.Payments.Workspace";
export const MERCHELLO_ANALYTICS_INVENTORY_WORKSPACE_ALIAS = "Merchello.Analytics.Inventory.Workspace";
export const MERCHELLO_ANALYTICS_COHORTS_WORKSPACE_ALIAS = "Merchello.Analytics.Cohorts.Workspace";

export const ANALYTICS_CHILD_REPORTS: readonly AnalyticsReportDefinition[] = [
  {
    key: "tax",
    entityType: MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_ANALYTICS_TAX_WORKSPACE_ALIAS,
    labelKey: "merchelloAnalytics_tabTaxLiability",
    fallbackLabel: "Tax liability",
    icon: "icon-calculator",
  },
  {
    key: "products",
    entityType: MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_ANALYTICS_PRODUCTS_WORKSPACE_ALIAS,
    labelKey: "merchelloAnalytics_tabProducts",
    fallbackLabel: "Products & SKUs",
    icon: "icon-box",
  },
  {
    key: "dimensions",
    entityType: MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_ANALYTICS_DIMENSIONS_WORKSPACE_ALIAS,
    labelKey: "merchelloAnalytics_tabSalesDimensions",
    fallbackLabel: "Sales breakdown",
    icon: "icon-bar-chart",
  },
  {
    key: "payments",
    entityType: MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_ANALYTICS_PAYMENTS_WORKSPACE_ALIAS,
    labelKey: "merchelloAnalytics_tabPaymentsFx",
    fallbackLabel: "Payments & FX",
    icon: "icon-coins",
  },
  {
    key: "inventory",
    entityType: MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_ANALYTICS_INVENTORY_WORKSPACE_ALIAS,
    labelKey: "merchelloAnalytics_tabInventory",
    fallbackLabel: "Inventory",
    icon: "icon-layers",
  },
  {
    key: "cohorts",
    entityType: MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE,
    workspaceAlias: MERCHELLO_ANALYTICS_COHORTS_WORKSPACE_ALIAS,
    labelKey: "merchelloAnalytics_tabCustomersCohorts",
    fallbackLabel: "Customers & cohorts",
    icon: "icon-users",
  },
];

export function getAnalyticsReportByKey(key: AnalyticsChildReportKey): AnalyticsReportDefinition {
  const match = ANALYTICS_CHILD_REPORTS.find((report) => report.key === key);
  if (!match) {
    throw new Error(`Unknown analytics report key: ${key}`);
  }
  return match;
}

export function isAnalyticsChildReportKey(
  value: string | null | undefined,
): value is AnalyticsChildReportKey {
  if (!value) return false;
  return ANALYTICS_CHILD_REPORTS.some((report) => report.key === value);
}

export const ALL_ANALYTICS_CHILD_REPORT_ENTITY_TYPES: readonly string[] =
  ANALYTICS_CHILD_REPORTS.map((report) => report.entityType);
