import type {
  UmbTreeAncestorsOfRequestArgs,
  UmbTreeChildrenOfRequestArgs,
  UmbTreeDataSource,
  UmbTreeRootItemsRequestArgs,
} from "@umbraco-cms/backoffice/tree";
import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import { getStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasAnyPermission,
  hasPermission,
} from "@permissions/services/permissions.store.js";
import type { MerchelloTreeItemModel } from '@tree/types/tree.types.js';
import {
  MERCHELLO_ROOT_ENTITY_TYPE,
  MERCHELLO_ORDERS_ENTITY_TYPE,
  MERCHELLO_OUTSTANDING_ENTITY_TYPE,
  MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_CUSTOMERS_ENTITY_TYPE,
  MERCHELLO_COLLECTIONS_ENTITY_TYPE,
  MERCHELLO_FILTERS_ENTITY_TYPE,
  MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
  MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
  MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE,
  MERCHELLO_ANALYTICS_ENTITY_TYPE,
  MERCHELLO_DISCOUNTS_ENTITY_TYPE,
  MERCHELLO_SUPPLIERS_ENTITY_TYPE,
  MERCHELLO_WAREHOUSES_ENTITY_TYPE,
  MERCHELLO_SHIPPING_ENTITY_TYPE,
  MERCHELLO_EMAILS_ENTITY_TYPE,
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
  MERCHELLO_REVIEWS_ENTITY_TYPE,
  MERCHELLO_WEBHOOKS_ENTITY_TYPE,
  MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
  MERCHELLO_UPSELLS_ENTITY_TYPE,
} from '@tree/types/tree.types.js';

const ORDERS_ANCESTORS: MerchelloTreeItemModel["ancestors"] = [
  { entityType: MERCHELLO_ROOT_ENTITY_TYPE, unique: null },
  { entityType: MERCHELLO_ORDERS_ENTITY_TYPE, unique: "orders" },
];

const PRODUCTS_ANCESTORS: MerchelloTreeItemModel["ancestors"] = [
  { entityType: MERCHELLO_ROOT_ENTITY_TYPE, unique: null },
  { entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE, unique: "products" },
];

export class MerchelloTreeDataSource extends UmbControllerBase implements UmbTreeDataSource<MerchelloTreeItemModel> {
  async getRootItems(_args: UmbTreeRootItemsRequestArgs) {
    const [settings] = await Promise.all([
      getStoreSettings(),
      getCurrentUserPermissions(),
    ]);
    const simpleMode = settings.isSimpleMode;

    const canReadOrders = hasPermission(MERCHELLO_PERMISSIONS.ordersRead);
    const canReadCatalog = hasPermission(MERCHELLO_PERMISSIONS.catalogRead);
    const canReadCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersRead);
    const canReadReports = hasPermission(MERCHELLO_PERMISSIONS.reportsRead);
    const canReadDiscounts = hasPermission(MERCHELLO_PERMISSIONS.discountsRead);
    const canReadSettings = hasPermission(MERCHELLO_PERMISSIONS.settingsRead);
    const canReadReviews = hasPermission(MERCHELLO_PERMISSIONS.reviewsRead);
    const canManageProviders = hasPermission(MERCHELLO_PERMISSIONS.providersManage);
    const canAccessImportExport = hasAnyPermission([
      MERCHELLO_PERMISSIONS.catalogRead,
      MERCHELLO_PERMISSIONS.catalogWrite,
      MERCHELLO_PERMISSIONS.customersExport,
      MERCHELLO_PERMISSIONS.customersWrite,
      MERCHELLO_PERMISSIONS.reviewsRead,
      MERCHELLO_PERMISSIONS.reviewsWrite,
    ]);

    const logisticsItems: Array<MerchelloTreeItemModel> = !canReadSettings
      ? []
      : simpleMode
        ? [
            {
              entityType: MERCHELLO_SHIPPING_ENTITY_TYPE,
              unique: "shipping",
              name: "Shipping",
              hasChildren: false,
              isFolder: false,
              icon: "icon-truck",
              parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
              ancestors: [],
            },
          ]
        : [
            {
              entityType: MERCHELLO_SUPPLIERS_ENTITY_TYPE,
              unique: "suppliers",
              name: "Suppliers",
              hasChildren: false,
              isFolder: false,
              icon: "icon-truck",
              parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
              ancestors: [],
            },
            {
              entityType: MERCHELLO_WAREHOUSES_ENTITY_TYPE,
              unique: "warehouses",
              name: "Warehouses",
              hasChildren: false,
              isFolder: false,
              icon: "icon-store",
              parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
              ancestors: [],
            },
          ];

    const rootItems: Array<MerchelloTreeItemModel> = [];

    if (canReadOrders) {
      rootItems.push({
        entityType: MERCHELLO_ORDERS_ENTITY_TYPE,
        unique: "orders",
        name: "Orders",
        hasChildren: true,
        isFolder: false,
        icon: "icon-receipt-dollar",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadCatalog) {
      rootItems.push({
        entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
        unique: "products",
        name: "Products",
        hasChildren: canReadDiscounts,
        isFolder: false,
        icon: "icon-box",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadCustomers) {
      rootItems.push({
        entityType: MERCHELLO_CUSTOMERS_ENTITY_TYPE,
        unique: "customers",
        name: "Customers",
        hasChildren: false,
        isFolder: false,
        icon: "icon-users",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadCatalog) {
      rootItems.push(
        {
          entityType: MERCHELLO_COLLECTIONS_ENTITY_TYPE,
          unique: "collections",
          name: "Collections",
          hasChildren: false,
          isFolder: false,
          icon: "icon-tag",
          parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
          ancestors: [],
        },
        {
          entityType: MERCHELLO_FILTERS_ENTITY_TYPE,
          unique: "filters",
          name: "Filters",
          hasChildren: false,
          isFolder: false,
          icon: "icon-filter",
          parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
          ancestors: [],
        },
        {
          entityType: MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
          unique: "product-types",
          name: "Product Types",
          hasChildren: false,
          isFolder: false,
          icon: "icon-tags",
          parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
          ancestors: [],
        },
        {
          entityType: MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
          unique: "product-feeds",
          name: "Product Feed",
          hasChildren: false,
          isFolder: false,
          icon: "icon-rss",
          parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
          ancestors: [],
        },
      );
    }

    if (canReadReports) {
      rootItems.push({
        entityType: MERCHELLO_ANALYTICS_ENTITY_TYPE,
        unique: "analytics",
        name: "Analytics",
        hasChildren: false,
        isFolder: false,
        icon: "icon-chart-curve",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canAccessImportExport) {
      rootItems.push({
        entityType: MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE,
        unique: "import-export",
        name: "Import & Export",
        hasChildren: false,
        isFolder: false,
        icon: "icon-page-up",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadDiscounts) {
      rootItems.push({
        entityType: MERCHELLO_DISCOUNTS_ENTITY_TYPE,
        unique: "discounts",
        name: "Discounts",
        hasChildren: false,
        isFolder: false,
        icon: "icon-megaphone",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadReviews) {
      rootItems.push({
        entityType: MERCHELLO_REVIEWS_ENTITY_TYPE,
        unique: "reviews",
        name: "Reviews",
        hasChildren: false,
        isFolder: false,
        icon: "icon-rate",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    rootItems.push(...logisticsItems);

    if (canReadSettings) {
      rootItems.push({
        entityType: MERCHELLO_EMAILS_ENTITY_TYPE,
        unique: "emails",
        name: "Emails",
        hasChildren: false,
        isFolder: false,
        icon: "icon-mailbox",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadSettings || canManageProviders) {
      rootItems.push({
        entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
        unique: "providers",
        name: "Providers",
        hasChildren: false,
        isFolder: false,
        icon: "icon-nodes",
        parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
        ancestors: [],
      });
    }

    if (canReadSettings) {
      rootItems.push(
        {
          entityType: MERCHELLO_WEBHOOKS_ENTITY_TYPE,
          unique: "webhooks",
          name: "Webhooks",
          hasChildren: false,
          isFolder: false,
          icon: "icon-link",
          parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
          ancestors: [],
        },
        {
          entityType: MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
          unique: "notifications",
          name: "Notifications",
          hasChildren: false,
          isFolder: false,
          icon: "icon-bell",
          parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
          ancestors: [],
        },
      );
    }

    return { data: { items: rootItems, total: rootItems.length, totalBefore: 0, totalAfter: 0 } };
  }

  async getChildrenOf(args: UmbTreeChildrenOfRequestArgs) {
    await getCurrentUserPermissions();

    if (args.parent.unique === "orders") {
      if (!hasPermission(MERCHELLO_PERMISSIONS.ordersRead)) {
        return { data: { items: [], total: 0, totalBefore: 0, totalAfter: 0 } };
      }

      const children: MerchelloTreeItemModel[] = [
        {
          entityType: MERCHELLO_OUTSTANDING_ENTITY_TYPE,
          unique: "outstanding",
          name: "Outstanding",
          hasChildren: false,
          isFolder: false,
          icon: "icon-timer",
          parent: { unique: "orders", entityType: MERCHELLO_ORDERS_ENTITY_TYPE },
          ancestors: ORDERS_ANCESTORS,
        },
        {
          entityType: MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
          unique: "abandoned-checkouts",
          name: "Abandoned Checkouts",
          hasChildren: false,
          isFolder: false,
          icon: "icon-shopping-basket-alt-2",
          parent: { unique: "orders", entityType: MERCHELLO_ORDERS_ENTITY_TYPE },
          ancestors: ORDERS_ANCESTORS,
        },
      ];
      return { data: { items: children, total: children.length, totalBefore: 0, totalAfter: 0 } };
    }
    if (args.parent.unique === "products") {
      if (!hasPermission(MERCHELLO_PERMISSIONS.discountsRead)) {
        return { data: { items: [], total: 0, totalBefore: 0, totalAfter: 0 } };
      }

      const children: MerchelloTreeItemModel[] = [
        {
          entityType: MERCHELLO_UPSELLS_ENTITY_TYPE,
          unique: "upsells",
          name: "Upsells",
          hasChildren: false,
          isFolder: false,
          icon: "icon-chart-curve",
          parent: { unique: "products", entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE },
          ancestors: PRODUCTS_ANCESTORS,
        },
      ];
      return { data: { items: children, total: children.length, totalBefore: 0, totalAfter: 0 } };
    }
    return { data: { items: [], total: 0, totalBefore: 0, totalAfter: 0 } };
  }

  async getAncestorsOf(args: UmbTreeAncestorsOfRequestArgs) {
    const unique = args.treeItem.unique;

    // Child items under Orders
    if (unique === "outstanding" || unique === "abandoned-checkouts") {
      return {
        data: [
          {
            entityType: MERCHELLO_ORDERS_ENTITY_TYPE,
            unique: "orders",
            name: "Orders",
            hasChildren: true,
            isFolder: false,
            parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
            ancestors: [],
          },
        ],
      };
    }

    // Child items under Products
    if (unique === "upsells") {
      return {
        data: [
          {
            entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
            unique: "products",
            name: "Products",
            hasChildren: true,
            isFolder: false,
            parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
            ancestors: [],
          },
        ],
      };
    }

    // Root-level items have no ancestors
    return { data: [] };
  }
}
