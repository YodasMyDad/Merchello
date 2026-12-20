import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MERCHELLO_PROVIDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  // Workspace for providers (when clicking "Providers" in tree)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Providers.Workspace",
    name: "Merchello Providers Workspace",
    api: () => import("@providers/contexts/providers-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
    },
  },

  // Workspace view for search providers (under Providers workspace)
  {
    type: "workspaceView",
    alias: "Merchello.Providers.SearchProviders.View",
    name: "Search Providers View",
    js: () => import("@settings/components/search-providers-tab.element.js"),
    weight: 70,
    meta: {
      label: "#merchelloSettings_tabSearchProviders",
      pathname: "search",
      icon: "icon-search",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Providers.Workspace",
      },
      {
        alias: "Merchello.Condition.Permission",
        matchAny: [
          MERCHELLO_PERMISSIONS.settingsRead,
          MERCHELLO_PERMISSIONS.providersManage,
        ],
      },
    ],
  },
];

