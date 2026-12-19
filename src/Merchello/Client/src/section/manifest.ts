import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_ENTITY_TYPE,
  MERCHELLO_API_KEYS_ENTITY_TYPE,
  MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
  MERCHELLO_COLLECTIONS_ENTITY_TYPE,
  MERCHELLO_CUSTOMERS_ENTITY_TYPE,
  MERCHELLO_DISCOUNTS_ENTITY_TYPE,
  MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
  MERCHELLO_EMAILS_ENTITY_TYPE,
  MERCHELLO_FILTERS_ENTITY_TYPE,
  MERCHELLO_GIFT_CARDS_ENTITY_TYPE,
  MERCHELLO_INVENTORY_ENTITY_TYPE,
  MERCHELLO_MARKETS_ENTITY_TYPE,
  MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
  MERCHELLO_ORDERS_ENTITY_TYPE,
  MERCHELLO_OUTSTANDING_ENTITY_TYPE,
  MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
  MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE,
  MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
  MERCHELLO_RETURNS_ENTITY_TYPE,
  MERCHELLO_REVIEWS_ENTITY_TYPE,
  MERCHELLO_ROOT_ENTITY_TYPE,
  MERCHELLO_SHIPPING_ENTITY_TYPE,
  MERCHELLO_STORES_ENTITY_TYPE,
  MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
  MERCHELLO_SUPPLIERS_ENTITY_TYPE,
  MERCHELLO_UPSELLS_ENTITY_TYPE,
  MERCHELLO_WAREHOUSES_ENTITY_TYPE,
  MERCHELLO_WEBHOOKS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

export const MERCHELLO_MENU_SALES_ALIAS = "Merchello.Menu.Sales";
export const MERCHELLO_MENU_CATALOG_ALIAS = "Merchello.Menu.Catalog";
export const MERCHELLO_MENU_LOGISTICS_ALIAS = "Merchello.Menu.Logistics";
export const MERCHELLO_MENU_CONFIGURATION_ALIAS = "Merchello.Menu.Configuration";

const IMPORT_EXPORT_PERMISSIONS = [
  MERCHELLO_PERMISSIONS.catalogRead,
  MERCHELLO_PERMISSIONS.catalogWrite,
  MERCHELLO_PERMISSIONS.customersExport,
  MERCHELLO_PERMISSIONS.customersWrite,
  MERCHELLO_PERMISSIONS.ordersRead,
  MERCHELLO_PERMISSIONS.ordersWrite,
  MERCHELLO_PERMISSIONS.reviewsRead,
  MERCHELLO_PERMISSIONS.reviewsWrite,
];

export const manifests: Array<UmbExtensionManifest> = [
  // Section
  {
    type: "section",
    alias: "Merchello.Section",
    name: "Merchello Section",
    meta: {
      label: "#merchello_sectionName",
      pathname: "merchello",
    },
    conditions: [
      {
        alias: "Umb.Condition.SectionUserPermission",
        match: "Merchello.Section",
      },
    ],
  },

  // ============================================
  // Grouped Menus & RBAC-Gated Sidebar Apps
  // Every sidebar group is gated on the exact union of its child items'
  // permissions so restricted roles never see empty group headings.
  // ============================================

  // Pinned Multi-Store Switcher (auto-hidden when <= 1 active store exists)
  {
    type: "sectionSidebarApp",
    alias: "Merchello.SidebarApp.StoreSwitcher",
    name: "Merchello Store Switcher",
    weight: 500,
    element: () => import("@stores/components/store-switcher-sidebar.element.js"),
    conditions: [
      { alias: "Umb.Condition.SectionAlias", match: "Merchello.Section" },
      { alias: "Merchello.Condition.MultiStore" },
    ],
  },

  // 1. Sales
  {
    type: "menu",
    alias: MERCHELLO_MENU_SALES_ALIAS,
    name: "Merchello Sales Menu",
  },
  {
    type: "sectionSidebarApp",
    kind: "menu",
    alias: "Merchello.SidebarApp.Sales",
    name: "Merchello Sales Sidebar",
    weight: 400,
    meta: {
      label: "#merchello_sidebarSales",
      menu: MERCHELLO_MENU_SALES_ALIAS,
    },
    conditions: [
      { alias: "Umb.Condition.SectionAlias", match: "Merchello.Section" },
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.ordersRead,
          MERCHELLO_PERMISSIONS.catalogRead,
          MERCHELLO_PERMISSIONS.customersRead,
          MERCHELLO_PERMISSIONS.reportsRead,
        ],
      },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Orders",
    name: "Orders Menu Item",
    weight: 500,
    meta: {
      label: "#merchello_orders",
      icon: "icon-receipt-dollar",
      entityType: MERCHELLO_ORDERS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.ordersRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Returns",
    name: "Returns Menu Item",
    weight: 475,
    meta: {
      label: "#merchello_returns",
      icon: "icon-undo",
      entityType: MERCHELLO_RETURNS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.ordersRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.DraftOrders",
    name: "Draft Orders Menu Item",
    weight: 450,
    meta: {
      label: "#merchello_draftOrders",
      icon: "icon-notepad",
      entityType: MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.ordersRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Subscriptions",
    name: "Subscriptions Menu Item",
    weight: 425,
    meta: {
      label: "#merchello_subscriptions",
      icon: "icon-refresh",
      entityType: MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.ordersRead,
          MERCHELLO_PERMISSIONS.catalogRead,
        ],
      },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Outstanding",
    name: "Outstanding Menu Item",
    weight: 400,
    meta: {
      label: "#merchello_outstanding",
      icon: "icon-timer",
      entityType: MERCHELLO_OUTSTANDING_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.ordersRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.AbandonedCheckouts",
    name: "Abandoned Checkouts Menu Item",
    weight: 300,
    meta: {
      label: "#merchello_abandonedCheckouts",
      icon: "icon-shopping-basket-alt-2",
      entityType: MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.ordersRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Customers",
    name: "Customers Menu Item",
    weight: 200,
    meta: {
      label: "#merchello_customers",
      icon: "icon-users",
      entityType: MERCHELLO_CUSTOMERS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.customersRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Analytics",
    name: "Analytics Menu Item",
    weight: 100,
    meta: {
      label: "#merchello_analytics",
      icon: "icon-chart-curve",
      entityType: MERCHELLO_ANALYTICS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_SALES_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.reportsRead },
    ],
  },

  // 2. Catalog & Marketing
  {
    type: "menu",
    alias: MERCHELLO_MENU_CATALOG_ALIAS,
    name: "Merchello Catalog & Marketing Menu",
  },
  {
    type: "sectionSidebarApp",
    kind: "menu",
    alias: "Merchello.SidebarApp.Catalog",
    name: "Merchello Catalog & Marketing Sidebar",
    weight: 300,
    meta: {
      label: "#merchello_sidebarCatalogMarketing",
      menu: MERCHELLO_MENU_CATALOG_ALIAS,
    },
    conditions: [
      { alias: "Umb.Condition.SectionAlias", match: "Merchello.Section" },
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.catalogRead,
          MERCHELLO_PERMISSIONS.catalogWrite,
          MERCHELLO_PERMISSIONS.discountsRead,
          MERCHELLO_PERMISSIONS.customersExport,
          MERCHELLO_PERMISSIONS.customersWrite,
          MERCHELLO_PERMISSIONS.ordersRead,
          MERCHELLO_PERMISSIONS.ordersWrite,
          MERCHELLO_PERMISSIONS.reviewsRead,
          MERCHELLO_PERMISSIONS.reviewsWrite,
          MERCHELLO_PERMISSIONS.settingsRead,
        ],
      },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Products",
    name: "Products Menu Item",
    weight: 800,
    meta: {
      label: "#merchello_products",
      icon: "icon-box",
      entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.catalogRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Inventory",
    name: "Inventory Menu Item",
    weight: 750,
    meta: {
      label: "#merchello_inventory",
      icon: "icon-layers",
      entityType: MERCHELLO_INVENTORY_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.catalogRead,
          MERCHELLO_PERMISSIONS.settingsRead,
        ],
      },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Collections",
    name: "Collections Menu Item",
    weight: 700,
    meta: {
      label: "#merchello_collections",
      icon: "icon-folders",
      entityType: MERCHELLO_COLLECTIONS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.catalogRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.ProductTypes",
    name: "Product Types Menu Item",
    weight: 600,
    meta: {
      label: "#merchello_productTypes",
      icon: "icon-tags",
      entityType: MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.catalogRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Filters",
    name: "Filters Menu Item",
    weight: 500,
    meta: {
      label: "#merchello_filters",
      icon: "icon-filter",
      entityType: MERCHELLO_FILTERS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.catalogRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Markets",
    name: "Markets & Price Lists Menu Item",
    weight: 450,
    meta: {
      label: "#merchello_markets",
      icon: "icon-coins",
      entityType: MERCHELLO_MARKETS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.catalogRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Discounts",
    name: "Discounts Menu Item",
    weight: 400,
    meta: {
      label: "#merchello_discounts",
      icon: "icon-ticket",
      entityType: MERCHELLO_DISCOUNTS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.discountsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.GiftCards",
    name: "Gift Cards Menu Item",
    weight: 350,
    meta: {
      label: "#merchello_giftCards",
      icon: "icon-gift",
      entityType: MERCHELLO_GIFT_CARDS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.discountsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Upsells",
    name: "Upsells Menu Item",
    weight: 300,
    meta: {
      label: "#merchello_upsells",
      icon: "icon-megaphone",
      entityType: MERCHELLO_UPSELLS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.discountsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Reviews",
    name: "Reviews Menu Item",
    weight: 250,
    meta: {
      label: "#merchello_reviews",
      icon: "icon-rate",
      entityType: MERCHELLO_REVIEWS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.reviewsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.ProductFeeds",
    name: "Product Feeds Menu Item",
    weight: 200,
    meta: {
      label: "#merchello_productFeeds",
      icon: "icon-rss",
      entityType: MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.catalogRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.ImportExport",
    name: "Import & Export Menu Item",
    weight: 100,
    meta: {
      label: "#merchello_importExport",
      icon: "icon-page-up",
      entityType: MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CATALOG_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", matchAny: IMPORT_EXPORT_PERMISSIONS },
    ],
  },

  // 3. Logistics (Simple Mode: Shipping | Enterprise Mode: Warehouses & Suppliers)
  {
    type: "menu",
    alias: MERCHELLO_MENU_LOGISTICS_ALIAS,
    name: "Merchello Logistics Menu",
  },
  {
    type: "sectionSidebarApp",
    kind: "menu",
    alias: "Merchello.SidebarApp.Logistics",
    name: "Merchello Logistics Sidebar",
    weight: 200,
    meta: {
      label: "#merchello_sidebarLogistics",
      menu: MERCHELLO_MENU_LOGISTICS_ALIAS,
    },
    conditions: [
      { alias: "Umb.Condition.SectionAlias", match: "Merchello.Section" },
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Shipping",
    name: "Shipping Menu Item",
    weight: 300,
    meta: {
      label: "#merchello_shipping",
      icon: "icon-truck",
      entityType: MERCHELLO_SHIPPING_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_LOGISTICS_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
      { alias: "Merchello.Condition.StoreMode", match: "simple" },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Warehouses",
    name: "Warehouses Menu Item",
    weight: 200,
    meta: {
      label: "#merchello_warehouses",
      icon: "icon-store",
      entityType: MERCHELLO_WAREHOUSES_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_LOGISTICS_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
      { alias: "Merchello.Condition.StoreMode", match: "advanced" },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Suppliers",
    name: "Suppliers Menu Item",
    weight: 100,
    meta: {
      label: "#merchello_suppliers",
      icon: "icon-shipping-box",
      entityType: MERCHELLO_SUPPLIERS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_LOGISTICS_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
      { alias: "Merchello.Condition.StoreMode", match: "advanced" },
    ],
  },

  // 4. Configuration & Developer
  {
    type: "menu",
    alias: MERCHELLO_MENU_CONFIGURATION_ALIAS,
    name: "Merchello Configuration Menu",
  },
  {
    type: "sectionSidebarApp",
    kind: "menu",
    alias: "Merchello.SidebarApp.Configuration",
    name: "Merchello Configuration Sidebar",
    weight: 100,
    meta: {
      label: "#merchello_sidebarConfiguration",
      menu: MERCHELLO_MENU_CONFIGURATION_ALIAS,
    },
    conditions: [
      { alias: "Umb.Condition.SectionAlias", match: "Merchello.Section" },
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.settingsRead,
          MERCHELLO_PERMISSIONS.providersManage,
        ],
      },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Stores",
    name: "Stores Menu Item",
    weight: 500,
    meta: {
      label: "#merchello_stores",
      icon: "icon-globe-alt",
      entityType: MERCHELLO_STORES_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.StoreSettings",
    name: "Store Settings Menu Item",
    weight: 450,
    meta: {
      label: "#merchello_storeSettings",
      icon: "icon-settings",
      entityType: MERCHELLO_ROOT_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Providers",
    name: "Providers Menu Item",
    weight: 400,
    meta: {
      label: "#merchello_providers",
      icon: "icon-nodes",
      entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.settingsRead,
          MERCHELLO_PERMISSIONS.providersManage,
        ],
      },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Emails",
    name: "Emails Menu Item",
    weight: 300,
    meta: {
      label: "#merchello_emails",
      icon: "icon-mailbox",
      entityType: MERCHELLO_EMAILS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Webhooks",
    name: "Webhooks Menu Item",
    weight: 200,
    meta: {
      label: "#merchello_webhooks",
      icon: "icon-link",
      entityType: MERCHELLO_WEBHOOKS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.ApiKeys",
    name: "API Keys Menu Item",
    weight: 175,
    meta: {
      label: "#merchello_apiKeys",
      icon: "icon-key",
      entityType: MERCHELLO_API_KEYS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.AuditTrail",
    name: "Audit Trail Menu Item",
    weight: 150,
    meta: {
      label: "#merchello_auditTrail",
      icon: "icon-history",
      entityType: MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },
  {
    type: "menuItem",
    alias: "Merchello.MenuItem.Notifications",
    name: "Notification Handlers Menu Item",
    weight: 100,
    meta: {
      label: "#merchello_notificationHandlers",
      icon: "icon-bell",
      entityType: MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
      menus: [MERCHELLO_MENU_CONFIGURATION_ALIAS],
    },
    conditions: [
      { alias: "Merchello.Condition.Permission", match: MERCHELLO_PERMISSIONS.settingsRead },
    ],
  },

  // Overview & First-Run Setup Dashboard (default landing view)
  {
    type: "dashboard",
    alias: "Merchello.Dashboard.Overview",
    name: "Merchello Overview Dashboard",
    weight: 200,
    element: () => import("@section/components/overview-dashboard.element.js"),
    meta: {
      label: "#merchello_overview",
      pathname: "overview",
    },
    conditions: [
      {
        alias: "Umb.Condition.SectionAlias",
        match: "Merchello.Section",
      },
    ],
  },

  // Health Checks Dashboard
  {
    type: "dashboard",
    alias: "Merchello.Dashboard.HealthChecks",
    name: "Merchello Health Checks Dashboard",
    weight: 100,
    element: () => import("@health-checks/components/health-checks-dashboard.element.js"),
    meta: {
      label: "#merchello_healthChecks",
      pathname: "health-checks",
    },
    conditions: [
      {
        alias: "Umb.Condition.SectionAlias",
        match: "Merchello.Section",
      },
      {
        alias: "Merchello.Condition.Permission",
        match: MERCHELLO_PERMISSIONS.settingsRead,
      },
    ],
  },
];
