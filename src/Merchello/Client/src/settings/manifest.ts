import { MERCHELLO_STORE_SETTINGS_TREE_ALIAS } from "@section/manifest.js";
import {
  ALL_SETTINGS_AREA_ENTITY_TYPES,
  MERCHELLO_CONFIG_SYNC_WORKSPACE_ALIAS,
  MERCHELLO_SETTINGS_CHECKOUT_WORKSPACE_ALIAS,
  MERCHELLO_SETTINGS_EMAIL_WORKSPACE_ALIAS,
  MERCHELLO_SETTINGS_GENERAL_WORKSPACE_ALIAS,
  MERCHELLO_SETTINGS_INTEGRATIONS_WORKSPACE_ALIAS,
  MERCHELLO_SETTINGS_ORDERS_WORKSPACE_ALIAS,
  MERCHELLO_SETTINGS_RETURNS_REVIEWS_WORKSPACE_ALIAS,
  SAVEABLE_SETTINGS_WORKSPACE_ALIASES,
} from "@settings/types/settings-area.types.js";
import {
  MERCHELLO_CONFIG_SYNC_ENTITY_TYPE,
  MERCHELLO_ROOT_ENTITY_TYPE,
  MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE,
  MERCHELLO_SETTINGS_EMAIL_ENTITY_TYPE,
  MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE,
  MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE,
  MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE,
  MERCHELLO_SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

const MERCHELLO_STORE_SETTINGS_TREE_REPOSITORY_ALIAS =
  "Merchello.StoreSettings.Tree.Repository";

export const manifests: Array<UmbExtensionManifest> = [
  // Modals
  {
    type: "modal",
    alias: "Merchello.ReturnReason.Modal",
    name: "Merchello Return Reason Modal",
    js: () => import("@settings/modals/return-reason-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.CustomOrderStatus.Modal",
    name: "Merchello Custom Order Status Modal",
    js: () => import("@settings/modals/custom-order-status-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.DocumentTemplate.Modal",
    name: "Merchello Document Template Customizer Modal",
    js: () => import("@settings/modals/document-template-modal.element.js"),
  },

  // Store Settings sidebar tree repository, tree, and tree items
  {
    type: "repository",
    alias: MERCHELLO_STORE_SETTINGS_TREE_REPOSITORY_ALIAS,
    name: "Merchello Store Settings Tree Repository",
    api: () => import("@settings/tree/store-settings-tree.repository.js"),
  },
  {
    type: "tree",
    kind: "default",
    alias: MERCHELLO_STORE_SETTINGS_TREE_ALIAS,
    name: "Merchello Store Settings Tree",
    meta: {
      repositoryAlias: MERCHELLO_STORE_SETTINGS_TREE_REPOSITORY_ALIAS,
    },
  },
  {
    type: "treeItem",
    kind: "default",
    alias: "Merchello.StoreSettings.TreeItem",
    name: "Merchello Store Settings Tree Item",
    forEntityTypes: [MERCHELLO_ROOT_ENTITY_TYPE, ...ALL_SETTINGS_AREA_ENTITY_TYPES],
  },

  // Root workspace for Store Settings (clicking "Store Settings" -> Overview hub)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Root.Workspace",
    name: "Merchello Store Settings Root Workspace",
    api: () => import("@settings/contexts/settings-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_ROOT_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Root.Workspace.View",
    name: "Store Settings Overview View",
    js: () => import("@settings/components/settings-overview.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_overview",
      pathname: "overview",
      icon: "icon-settings",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Root.Workspace",
      },
    ],
  },

  // 1. General & Policies (2 tabs: Store & Currency | Policies & Legal)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_SETTINGS_GENERAL_WORKSPACE_ALIAS,
    name: "Merchello General & Policies Settings Workspace",
    api: () =>
      import("@settings/contexts/store-settings-area-workspaces.js").then((m) => ({
        api: m.MerchelloSettingsGeneralWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_SETTINGS_GENERAL_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.General.StoreView",
    name: "Store & Currency Settings View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 200,
    meta: {
      label: "#merchelloSettings_navStoreCurrency",
      pathname: "store",
      icon: "icon-store",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_GENERAL_WORKSPACE_ALIAS,
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.General.PoliciesView",
    name: "Policies & Legal Settings View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_navPoliciesLegal",
      pathname: "policies",
      icon: "icon-document",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_GENERAL_WORKSPACE_ALIAS,
      },
    ],
  },

  // 2. Orders & Documents (2 instant-save tabs: Order Statuses | Document Templates)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_SETTINGS_ORDERS_WORKSPACE_ALIAS,
    name: "Merchello Orders & Documents Settings Workspace",
    api: () =>
      import("@settings/contexts/store-settings-area-workspaces.js").then((m) => ({
        api: m.MerchelloSettingsOrdersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_SETTINGS_ORDERS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Orders.OrderStatusesView",
    name: "Order Statuses View",
    js: () => import("@settings/components/settings-orders-view.element.js"),
    weight: 200,
    meta: {
      label: "#merchelloSettings_tabOrderStatuses",
      pathname: "order-statuses",
      icon: "icon-tag",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_ORDERS_WORKSPACE_ALIAS,
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Orders.DocumentTemplatesView",
    name: "Document Templates View",
    js: () => import("@settings/components/settings-orders-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_tabDocumentTemplates",
      pathname: "document-templates",
      icon: "icon-bill",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_ORDERS_WORKSPACE_ALIAS,
      },
    ],
  },

  // 3. Checkout (2 tabs: Appearance | Flow & Recovery)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_SETTINGS_CHECKOUT_WORKSPACE_ALIAS,
    name: "Merchello Checkout Settings Workspace",
    api: () =>
      import("@settings/contexts/store-settings-area-workspaces.js").then((m) => ({
        api: m.MerchelloSettingsCheckoutWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_SETTINGS_CHECKOUT_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Checkout.AppearanceView",
    name: "Checkout Appearance View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 200,
    meta: {
      label: "#merchelloSettings_tabCheckoutAppearance",
      pathname: "appearance",
      icon: "icon-brush",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_CHECKOUT_WORKSPACE_ALIAS,
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Checkout.FlowView",
    name: "Checkout Flow & Recovery View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_tabCheckoutFlowRecovery",
      pathname: "flow",
      icon: "icon-shopping-basket-alt-2",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_CHECKOUT_WORKSPACE_ALIAS,
      },
    ],
  },

  // 4. Returns & Reviews (2 tabs: Returns & RMA | Product Reviews)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_SETTINGS_RETURNS_REVIEWS_WORKSPACE_ALIAS,
    name: "Merchello Returns & Reviews Settings Workspace",
    api: () =>
      import("@settings/contexts/store-settings-area-workspaces.js").then((m) => ({
        api: m.MerchelloSettingsReturnsReviewsWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_SETTINGS_RETURNS_REVIEWS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.ReturnsReviews.ReturnsView",
    name: "Returns & RMA Settings View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 200,
    meta: {
      label: "#merchelloSettings_navReturnsRma",
      pathname: "returns",
      icon: "icon-undo",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_RETURNS_REVIEWS_WORKSPACE_ALIAS,
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.ReturnsReviews.ReviewsView",
    name: "Product Reviews Settings View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_navProductReviews",
      pathname: "reviews",
      icon: "icon-rate",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_RETURNS_REVIEWS_WORKSPACE_ALIAS,
      },
    ],
  },

  // 5. Email Branding (1 view: Email Branding & Theme)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_SETTINGS_EMAIL_WORKSPACE_ALIAS,
    name: "Merchello Email Branding Settings Workspace",
    api: () =>
      import("@settings/contexts/store-settings-area-workspaces.js").then((m) => ({
        api: m.MerchelloSettingsEmailWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_SETTINGS_EMAIL_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Email.BrandingView",
    name: "Email Branding & Theme View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_navEmailBranding",
      pathname: "email",
      icon: "icon-message",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_EMAIL_WORKSPACE_ALIAS,
      },
    ],
  },

  // 6. Integrations (2 tabs: Universal Commerce (UCP) | AI & MCP)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_SETTINGS_INTEGRATIONS_WORKSPACE_ALIAS,
    name: "Merchello Integrations Settings Workspace",
    api: () =>
      import("@settings/contexts/store-settings-area-workspaces.js").then((m) => ({
        api: m.MerchelloSettingsIntegrationsWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_SETTINGS_INTEGRATIONS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Integrations.UcpView",
    name: "Universal Commerce (UCP) View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 200,
    meta: {
      label: "#merchelloSettings_navUniversalCommerce",
      pathname: "ucp",
      icon: "icon-globe",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_INTEGRATIONS_WORKSPACE_ALIAS,
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.Settings.Integrations.McpView",
    name: "AI & MCP View",
    js: () => import("@settings/components/settings-section-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_tabMcp",
      pathname: "mcp",
      icon: "icon-wand",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_SETTINGS_INTEGRATIONS_WORKSPACE_ALIAS,
      },
    ],
  },

  // Native Umbraco footer breadcrumb on all form-saved Store Settings child workspaces
  {
    type: "workspaceFooterApp",
    kind: "menuBreadcrumb",
    alias: "Merchello.WorkspaceFooterApp.StoreSettings.Breadcrumb",
    name: "Store Settings Breadcrumb Workspace Footer App",
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        oneOf: [...SAVEABLE_SETTINGS_WORKSPACE_ALIASES],
      },
    ],
  },

  // Standalone Configuration & Developer workspace: Config Sync
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_CONFIG_SYNC_WORKSPACE_ALIAS,
    name: "Merchello Config Sync Workspace",
    api: () => import("@settings/contexts/config-sync-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_CONFIG_SYNC_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.ConfigSync.View",
    name: "Config Sync View",
    js: () => import("@settings/components/config-sync-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchelloSettings_tabConfigSync",
      pathname: "config-sync",
      icon: "icon-sync",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_CONFIG_SYNC_WORKSPACE_ALIAS,
      },
    ],
  },
];
