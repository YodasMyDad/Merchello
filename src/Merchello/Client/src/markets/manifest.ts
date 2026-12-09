import { MERCHELLO_MARKETS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Markets.Workspace",
    name: "Merchello Markets & Price Lists Workspace",
    api: () => import("@markets/contexts/markets-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_MARKETS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Markets.ListView",
    name: "Markets & Price Lists View",
    js: () => import("@markets/components/markets-list.element.js"),
    weight: 100,
    meta: {
      label: "Markets & Price Lists",
      pathname: "list",
      icon: "icon-coins",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Markets.Workspace",
      },
    ],
  },
];
