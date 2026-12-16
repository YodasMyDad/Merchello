
import { MERCHELLO_ROOT_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "modal",
    alias: "Merchello.ReturnReason.Modal",
    name: "Merchello Return Reason Modal",
    js: () => import("@settings/modals/return-reason-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.CustomOrderStatus.Modal",
    name: "Merchello Custom Order Status Modal",
    js: () => import("@settings/modals/custom-order-status-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.DocumentTemplate.Modal",
    name: "Merchello Document Template Customizer Modal",
    js: () => import("@settings/modals/document-template-modal.element.js"),
  },
  // Workspace for root (when clicking "Merchello" in tree)
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Root.Workspace",
    name: "Merchello Root Workspace",
    api: () => import("@settings/contexts/settings-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_ROOT_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Root.Workspace.View",
    name: "Merchello Root View",
    js: () => import("@settings/components/settings-workspace.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_overview",
      pathname: "overview",
      icon: "icon-home",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Root.Workspace",
      },
    ],
  },
];
