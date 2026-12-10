import { MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.ProductImportExport.Workspace",
    name: "Merchello Store Migration & Import Studio Workspace",
    api: () => import("@product-import-export/contexts/product-import-export-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_PRODUCT_IMPORT_EXPORT_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.DataSync.Workspace.View.Migration",
    name: "Merchello Store Migration View",
    js: () => import("@product-import-export/components/data-sync-migration-hub.element.js"),
    weight: 400,
    meta: {
      label: "#merchello_storeMigration",
      pathname: "migration",
      icon: "icon-globe",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.ProductImportExport.Workspace",
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.DataSync.Workspace.View.Workbench",
    name: "Merchello Import Workbench View",
    js: () => import("@product-import-export/components/data-sync-import-workbench.element.js"),
    weight: 300,
    meta: {
      label: "#merchello_importWorkbench",
      pathname: "workbench",
      icon: "icon-page-up",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.ProductImportExport.Workspace",
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.DataSync.Workspace.View.Export",
    name: "Merchello Data Export View",
    js: () => import("@product-import-export/components/data-sync-export-view.element.js"),
    weight: 200,
    meta: {
      label: "#merchello_exportTab",
      pathname: "export",
      icon: "icon-page-down",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.ProductImportExport.Workspace",
      },
    ],
  },
  {
    type: "workspaceView",
    alias: "Merchello.DataSync.Workspace.View.History",
    name: "Merchello Sync Run History View",
    js: () => import("@product-import-export/components/data-sync-history-view.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_runHistory",
      pathname: "history",
      icon: "icon-time",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.ProductImportExport.Workspace",
      },
    ],
  },
];
