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
  MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
  MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
  MERCHELLO_ORDERS_ENTITY_TYPE,
  MERCHELLO_OUTSTANDING_ENTITY_TYPE,
  MERCHELLO_RETURNS_ENTITY_TYPE,
  MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
} from "@tree/types/tree.types.js";

interface OrdersTreeChildDefinition {
  unique: string;
  entityType: string;
  name: string;
  icon: string;
  requiredPermissions: readonly string[];
}

export const ORDERS_TREE_CHILDREN: readonly OrdersTreeChildDefinition[] = [
  {
    unique: "draft-orders",
    entityType: MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
    name: "#merchello_draftOrders",
    icon: "icon-notepad",
    requiredPermissions: [MERCHELLO_PERMISSIONS.ordersRead],
  },
  {
    unique: "returns",
    entityType: MERCHELLO_RETURNS_ENTITY_TYPE,
    name: "#merchello_returns",
    icon: "icon-undo",
    requiredPermissions: [MERCHELLO_PERMISSIONS.ordersRead],
  },
  {
    unique: "outstanding",
    entityType: MERCHELLO_OUTSTANDING_ENTITY_TYPE,
    name: "#merchello_outstanding",
    icon: "icon-timer",
    requiredPermissions: [MERCHELLO_PERMISSIONS.ordersRead],
  },
  {
    unique: "abandoned-checkouts",
    entityType: MERCHELLO_ABANDONED_CHECKOUTS_ENTITY_TYPE,
    name: "#merchello_abandonedCheckouts",
    icon: "icon-shopping-basket-alt-2",
    requiredPermissions: [MERCHELLO_PERMISSIONS.ordersRead],
  },
  {
    unique: "subscriptions",
    entityType: MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
    name: "#merchello_subscriptions",
    icon: "icon-refresh",
    requiredPermissions: [MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.catalogRead],
  },
];

export const ALL_ORDERS_TREE_CHILD_ENTITY_TYPES: readonly string[] = ORDERS_TREE_CHILDREN.map(
  (child) => child.entityType,
);

export class MerchelloOrdersTreeDataSource
  extends UmbControllerBase
  implements UmbTreeDataSource<MerchelloTreeItemModel>
{
  constructor(host: UmbControllerHost) {
    super(host);
  }

  async getRootItems(_args: UmbTreeRootItemsRequestArgs) {
    await getCurrentUserPermissions();

    const items: MerchelloTreeItemModel[] = ORDERS_TREE_CHILDREN.filter((child) =>
      hasAnyPermission(child.requiredPermissions),
    ).map((child) => ({
      unique: child.unique,
      parent: { unique: null, entityType: MERCHELLO_ORDERS_ENTITY_TYPE },
      entityType: child.entityType,
      name: child.name,
      hasChildren: false,
      isFolder: false,
      icon: child.icon,
      ancestors: [{ unique: null, entityType: MERCHELLO_ORDERS_ENTITY_TYPE }],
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
