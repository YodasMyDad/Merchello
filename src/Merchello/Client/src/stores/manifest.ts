import { MERCHELLO_STORES_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "condition",
    name: "Merchello Multi-Store Condition",
    alias: "Merchello.Condition.MultiStore",
    api: () => import("@stores/conditions/multi-store.condition.js"),
  },
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Stores.Workspace",
    name: "Merchello Stores Workspace",
    api: () => import("@stores/contexts/stores-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_STORES_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Stores.ListView",
    name: "Stores List View",
    js: () => import("@stores/components/stores-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_stores",
      pathname: "list",
      icon: "icon-globe-alt",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Stores.Workspace",
      },
    ],
  },
];
