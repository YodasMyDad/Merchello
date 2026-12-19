import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MERCHELLO_INVENTORY_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Inventory.Workspace",
    name: "Merchello Inventory Workspace",
    api: () => import("@inventory/contexts/inventory-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_INVENTORY_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Inventory.Workspace.View",
    name: "Merchello Inventory View",
    js: () => import("@inventory/components/inventory-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_inventory",
      pathname: "inventory",
      icon: "icon-layers",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Inventory.Workspace",
      },
      {
        alias: "Merchello.Condition.Permission",
        match: MERCHELLO_PERMISSIONS.catalogRead,
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.Inventory.Waitlist.View",
    name: "Merchello Back-in-Stock Waitlist View",
    js: () => import("@inventory/components/back-in-stock-list.element.js"),
    weight: 90,
    meta: {
      label: "#merchelloWarehouses_waitlistTab",
      pathname: "waitlist",
      icon: "icon-bell",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Inventory.Workspace",
      },
      {
        alias: "Merchello.Condition.Permission",
        match: MERCHELLO_PERMISSIONS.catalogRead,
      },
    ],
  },
];
