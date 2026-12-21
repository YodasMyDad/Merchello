import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type {
  UmbTreeAncestorsOfRequestArgs,
  UmbTreeChildrenOfRequestArgs,
  UmbTreeDataSource,
  UmbTreeRootItemsRequestArgs,
} from "@umbraco-cms/backoffice/tree";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasAnyPermission,
} from "@permissions/services/permissions.store.js";
import {
  MERCHELLO_COLLECTIONS_ENTITY_TYPE,
  MERCHELLO_FILTERS_ENTITY_TYPE,
  MERCHELLO_INVENTORY_ENTITY_TYPE,
  MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
  MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
} from "@tree/types/tree.types.js";

interface ProductsTreeChildDefinition {
  unique: string;
  entityType: string;
  name: string;
  icon: string;
  requiredPermissions: readonly string[];
}

export const PRODUCTS_TREE_CHILDREN: readonly ProductsTreeChildDefinition[] = [
  {
    unique: "inventory",
    entityType: MERCHELLO_INVENTORY_ENTITY_TYPE,
    name: "#merchello_inventory",
    icon: "icon-layers",
    requiredPermissions: [MERCHELLO_PERMISSIONS.catalogRead],
  },
  {
    unique: "collections",
    entityType: MERCHELLO_COLLECTIONS_ENTITY_TYPE,
    name: "#merchello_collections",
    icon: "icon-folders",
    requiredPermissions: [MERCHELLO_PERMISSIONS.catalogRead],
  },
  {
    unique: "product-types",
    entityType: MERCHELLO_PRODUCT_TYPES_ENTITY_TYPE,
    name: "#merchello_productTypes",
    icon: "icon-tags",
    requiredPermissions: [MERCHELLO_PERMISSIONS.catalogRead],
  },
  {
    unique: "filters",
    entityType: MERCHELLO_FILTERS_ENTITY_TYPE,
    name: "#merchello_filters",
    icon: "icon-filter",
    requiredPermissions: [MERCHELLO_PERMISSIONS.catalogRead],
  },
  {
    unique: "product-feeds",
    entityType: MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
    name: "#merchello_productFeeds",
    icon: "icon-rss",
    requiredPermissions: [MERCHELLO_PERMISSIONS.catalogRead],
  },
];

export const ALL_PRODUCTS_TREE_CHILD_ENTITY_TYPES: readonly string[] = PRODUCTS_TREE_CHILDREN.map(
  (child) => child.entityType,
);

export class MerchelloProductsTreeDataSource
  extends UmbControllerBase
  implements UmbTreeDataSource<MerchelloTreeItemModel>
{
  constructor(host: UmbControllerHost) {
    super(host);
  }

  async getRootItems(_args: UmbTreeRootItemsRequestArgs) {
    await getCurrentUserPermissions();

    const items: MerchelloTreeItemModel[] = PRODUCTS_TREE_CHILDREN.filter((child) =>
      hasAnyPermission(child.requiredPermissions),
    ).map((child) => ({
      unique: child.unique,
      parent: { unique: null, entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE },
      entityType: child.entityType,
      name: child.name,
      hasChildren: false,
      isFolder: false,
      icon: child.icon,
      ancestors: [{ unique: null, entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE }],
    }));

    return {
      data: {
        items,
        total: items.length,
        totalBefore: 0,
        totalAfter: 0,
      },
    };
  }

  async getChildrenOf(_args: UmbTreeChildrenOfRequestArgs) {
    return {
      data: {
        items: [] as MerchelloTreeItemModel[],
        total: 0,
        totalBefore: 0,
        totalAfter: 0,
      },
    };
  }

  async getAncestorsOf(_args: UmbTreeAncestorsOfRequestArgs) {
    return {
      data: [] as MerchelloTreeItemModel[],
    };
  }
}
