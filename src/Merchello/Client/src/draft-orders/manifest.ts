import { MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.DraftOrders.Workspace",
    name: "Merchello Draft Orders Workspace",
    api: () => import("@draft-orders/contexts/draft-orders-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.DraftOrders.ListView",
    name: "Draft Orders List View",
    js: () => import("@draft-orders/components/draft-orders-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_draftOrders",
      pathname: "list",
      icon: "icon-notepad",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.DraftOrders.Workspace",
      },
    ],
  },
];
