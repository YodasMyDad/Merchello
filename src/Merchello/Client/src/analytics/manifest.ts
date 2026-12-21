import { MERCHELLO_ANALYTICS_TREE_ALIAS } from "@section/manifest.js";
import {
  ALL_ANALYTICS_CHILD_REPORT_ENTITY_TYPES,
  MERCHELLO_ANALYTICS_COHORTS_WORKSPACE_ALIAS,
  MERCHELLO_ANALYTICS_DIMENSIONS_WORKSPACE_ALIAS,
  MERCHELLO_ANALYTICS_INVENTORY_WORKSPACE_ALIAS,
  MERCHELLO_ANALYTICS_PAYMENTS_WORKSPACE_ALIAS,
  MERCHELLO_ANALYTICS_PRODUCTS_WORKSPACE_ALIAS,
  MERCHELLO_ANALYTICS_TAX_WORKSPACE_ALIAS,
} from "@analytics/types/analytics-report.types.js";
import {
  MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

const MERCHELLO_ANALYTICS_TREE_REPOSITORY_ALIAS = "Merchello.Analytics.Tree.Repository";

const createAnalyticsChildViewManifest = (
  alias: string,
  name: string,
  workspaceAlias: string,
  label: string,
  pathname: string,
  icon: string,
): UmbExtensionManifest => ({
  type: "workspaceView",
  alias,
  name,
  js: () => import("@analytics/components/analytics-workspace.element.js"),
  weight: 100,
  meta: {
    label,
    pathname,
    icon,
  },
  conditions: [
    {
      alias: "Umb.Condition.WorkspaceAlias",
      match: workspaceAlias,
    },
  ],
});

export const manifests: Array<UmbExtensionManifest> = [
  // Analytics sidebar tree repository, tree, and tree items
  {
    type: "repository",
    alias: MERCHELLO_ANALYTICS_TREE_REPOSITORY_ALIAS,
    name: "Merchello Analytics Tree Repository",
    api: () => import("@analytics/tree/analytics-tree.repository.js"),
  },
  {
    type: "tree",
    kind: "default",
    alias: MERCHELLO_ANALYTICS_TREE_ALIAS,
    name: "Merchello Analytics Tree",
    meta: {
      repositoryAlias: MERCHELLO_ANALYTICS_TREE_REPOSITORY_ALIAS,
    },
  },
  {
    type: "treeItem",
    kind: "default",
    alias: "Merchello.Analytics.TreeItem",
    name: "Merchello Analytics Tree Item",
    forEntityTypes: [MERCHELLO_ANALYTICS_ENTITY_TYPE, ...ALL_ANALYTICS_CHILD_REPORT_ENTITY_TYPES],
  },

  // Root workspace for analytics (clicking "Analytics" opens Overview immediately)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Analytics.Workspace",
    name: "Merchello Analytics Workspace",
    api: () => import("@analytics/contexts/analytics-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_ANALYTICS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Analytics.Workspace.View",
    name: "Merchello Analytics View",
    js: () => import("@analytics/components/analytics-workspace.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_analytics",
      pathname: "analytics",
      icon: "icon-chart-curve",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Analytics.Workspace",
      },
    ],
  },

  // Specialist report child workspaces under Analytics subtree
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_ANALYTICS_TAX_WORKSPACE_ALIAS,
    name: "Merchello Tax Liability Analytics Workspace",
    api: () =>
      import("@analytics/contexts/analytics-report-workspaces.js").then((m) => ({
        api: m.MerchelloAnalyticsTaxWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_ANALYTICS_TAX_ENTITY_TYPE,
    },
  },
  createAnalyticsChildViewManifest(
    "Merchello.Analytics.Tax.View",
    "Merchello Tax Liability Analytics View",
    MERCHELLO_ANALYTICS_TAX_WORKSPACE_ALIAS,
    "#merchelloAnalytics_tabTaxLiability",
    "tax",
    "icon-calculator",
  ),

  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_ANALYTICS_PRODUCTS_WORKSPACE_ALIAS,
    name: "Merchello Products & SKUs Analytics Workspace",
    api: () =>
      import("@analytics/contexts/analytics-report-workspaces.js").then((m) => ({
        api: m.MerchelloAnalyticsProductsWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_ANALYTICS_PRODUCTS_ENTITY_TYPE,
    },
  },
  createAnalyticsChildViewManifest(
    "Merchello.Analytics.Products.View",
    "Merchello Products & SKUs Analytics View",
    MERCHELLO_ANALYTICS_PRODUCTS_WORKSPACE_ALIAS,
    "#merchelloAnalytics_tabProducts",
    "products",
    "icon-box",
  ),

  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_ANALYTICS_DIMENSIONS_WORKSPACE_ALIAS,
    name: "Merchello Sales Breakdown Analytics Workspace",
    api: () =>
      import("@analytics/contexts/analytics-report-workspaces.js").then((m) => ({
        api: m.MerchelloAnalyticsDimensionsWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_ANALYTICS_DIMENSIONS_ENTITY_TYPE,
    },
  },
  createAnalyticsChildViewManifest(
    "Merchello.Analytics.Dimensions.View",
    "Merchello Sales Breakdown Analytics View",
    MERCHELLO_ANALYTICS_DIMENSIONS_WORKSPACE_ALIAS,
    "#merchelloAnalytics_tabSalesDimensions",
    "dimensions",
    "icon-bar-chart",
  ),

  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_ANALYTICS_PAYMENTS_WORKSPACE_ALIAS,
    name: "Merchello Payments & FX Analytics Workspace",
    api: () =>
      import("@analytics/contexts/analytics-report-workspaces.js").then((m) => ({
        api: m.MerchelloAnalyticsPaymentsWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_ANALYTICS_PAYMENTS_ENTITY_TYPE,
    },
  },
  createAnalyticsChildViewManifest(
    "Merchello.Analytics.Payments.View",
    "Merchello Payments & FX Analytics View",
    MERCHELLO_ANALYTICS_PAYMENTS_WORKSPACE_ALIAS,
    "#merchelloAnalytics_tabPaymentsFx",
    "payments",
    "icon-coins",
  ),

  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_ANALYTICS_INVENTORY_WORKSPACE_ALIAS,
    name: "Merchello Inventory Analytics Workspace",
    api: () =>
      import("@analytics/contexts/analytics-report-workspaces.js").then((m) => ({
        api: m.MerchelloAnalyticsInventoryWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_ANALYTICS_INVENTORY_ENTITY_TYPE,
    },
  },
  createAnalyticsChildViewManifest(
    "Merchello.Analytics.Inventory.View",
    "Merchello Inventory Analytics View",
    MERCHELLO_ANALYTICS_INVENTORY_WORKSPACE_ALIAS,
    "#merchelloAnalytics_tabInventory",
    "inventory",
    "icon-layers",
  ),

  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_ANALYTICS_COHORTS_WORKSPACE_ALIAS,
    name: "Merchello Customers & Cohorts Analytics Workspace",
    api: () =>
      import("@analytics/contexts/analytics-report-workspaces.js").then((m) => ({
        api: m.MerchelloAnalyticsCohortsWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_ANALYTICS_COHORTS_ENTITY_TYPE,
    },
  },
  createAnalyticsChildViewManifest(
    "Merchello.Analytics.Cohorts.View",
    "Merchello Customers & Cohorts Analytics View",
    MERCHELLO_ANALYTICS_COHORTS_WORKSPACE_ALIAS,
    "#merchelloAnalytics_tabCustomersCohorts",
    "cohorts",
    "icon-users",
  ),
];
