import { MERCHELLO_API_KEYS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.ApiKeys.Workspace",
    name: "Merchello API Keys Workspace",
    api: () => import("@api-keys/contexts/api-keys-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_API_KEYS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.ApiKeys.ListView",
    name: "API Keys List View",
    js: () => import("@api-keys/components/api-keys-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_apiKeys",
      pathname: "list",
      icon: "icon-key",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.ApiKeys.Workspace",
      },
    ],
  },
  {
    type: "modal",
    alias: "Merchello.ApiKey.Modal",
    name: "Merchello API Key Modal",
    js: () => import("@api-keys/modals/api-key-modal.element.js"),
  },
];
