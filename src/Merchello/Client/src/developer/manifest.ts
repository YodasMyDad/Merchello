import { MERCHELLO_DEVELOPER_TREE_ALIAS } from "@section/manifest.js";
import { ALL_DEVELOPER_TOOL_ENTITY_TYPES } from "@developer/types/developer-tool.types.js";
import { MERCHELLO_DEVELOPER_ENTITY_TYPE } from "@tree/types/tree.types.js";

const MERCHELLO_DEVELOPER_TREE_REPOSITORY_ALIAS = "Merchello.Developer.Tree.Repository";

export const manifests: Array<UmbExtensionManifest> = [
  // Developer sidebar tree repository, tree, and tree items
  {
    type: "repository",
    alias: MERCHELLO_DEVELOPER_TREE_REPOSITORY_ALIAS,
    name: "Merchello Developer Tree Repository",
    api: () => import("@developer/tree/developer-tree.repository.js"),
  },
  {
    type: "tree",
    kind: "default",
    alias: MERCHELLO_DEVELOPER_TREE_ALIAS,
    name: "Merchello Developer Tree",
    meta: {
      repositoryAlias: MERCHELLO_DEVELOPER_TREE_REPOSITORY_ALIAS,
    },
  },
  {
    type: "treeItem",
    kind: "default",
    alias: "Merchello.Developer.TreeItem",
    name: "Merchello Developer Tree Item",
    forEntityTypes: [MERCHELLO_DEVELOPER_ENTITY_TYPE, ...ALL_DEVELOPER_TOOL_ENTITY_TYPES],
  },

  // Root workspace for Developer (clicking "Developer" opens Developer Hub)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Developer.Workspace",
    name: "Merchello Developer Workspace",
    api: () => import("@developer/contexts/developer-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_DEVELOPER_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Developer.Overview.View",
    name: "Merchello Developer Overview View",
    js: () => import("@developer/components/developer-overview.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_overview",
      pathname: "overview",
      icon: "icon-code",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Developer.Workspace",
      },
    ],
  },
];
