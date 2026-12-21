import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MERCHELLO_PROVIDERS_TREE_ALIAS } from "@section/manifest.js";
import {
  ALL_PROVIDER_CATEGORY_ENTITY_TYPES,
  MERCHELLO_PROVIDER_SEARCH_WORKSPACE_ALIAS,
} from "@providers/types/provider-category.types.js";
import {
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
  MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

const MERCHELLO_PROVIDERS_TREE_REPOSITORY_ALIAS = "Merchello.Providers.Tree.Repository";

export const manifests: Array<UmbExtensionManifest> = [
  // Providers sidebar tree repository, tree, and tree items
  {
    type: "repository",
    alias: MERCHELLO_PROVIDERS_TREE_REPOSITORY_ALIAS,
    name: "Merchello Providers Tree Repository",
    api: () => import("@providers/tree/providers-tree.repository.js"),
  },
  {
    type: "tree",
    kind: "default",
    alias: MERCHELLO_PROVIDERS_TREE_ALIAS,
    name: "Merchello Providers Tree",
    meta: {
      repositoryAlias: MERCHELLO_PROVIDERS_TREE_REPOSITORY_ALIAS,
    },
  },
  {
    type: "treeItem",
    kind: "default",
    alias: "Merchello.Providers.TreeItem",
    name: "Merchello Providers Tree Item",
    forEntityTypes: [MERCHELLO_PROVIDERS_ENTITY_TYPE, ...ALL_PROVIDER_CATEGORY_ENTITY_TYPES],
  },

  // Root workspace for Providers (clicking "Providers" in sidebar -> Overview hub)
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
  {
    type: "workspaceView",
    alias: "Merchello.Providers.Overview.View",
    name: "Providers Overview View",
    js: () => import("@providers/components/providers-overview.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_overview",
      pathname: "overview",
      icon: "icon-nodes",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Providers.Workspace",
      },
    ],
  },

  // Child workspace for Search Providers (under Providers subtree)
  {
    type: "workspace",
    kind: "routable",
    alias: MERCHELLO_PROVIDER_SEARCH_WORKSPACE_ALIAS,
    name: "Merchello Search Providers Workspace",
    api: () =>
      import("@providers/contexts/provider-category-workspaces.js").then((m) => ({
        api: m.MerchelloSearchProvidersWorkspaceContext,
      })),
    meta: {
      entityType: MERCHELLO_PROVIDER_SEARCH_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Providers.SearchProviders.View",
    name: "Search Providers View",
    js: () => import("@settings/components/search-providers-tab.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_search",
      pathname: "search",
      icon: "icon-search",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: MERCHELLO_PROVIDER_SEARCH_WORKSPACE_ALIAS,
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
