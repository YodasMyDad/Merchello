import { MERCHELLO_UPSELLS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Upsells.Workspace",
    name: "Merchello Upsells Workspace",
    api: () => import("@upsells/contexts/upsells-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_UPSELLS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Upsells.Workspace.View",
    name: "Merchello Upsells View",
    js: () => import("@upsells/components/upsells-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_upsells",
      pathname: "upsells",
      icon: "icon-chart-curve",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Upsells.Workspace",
      },
    ],
  },
  {
    type: "modal",
    alias: "Merchello.CreateUpsell.Modal",
    name: "Create Upsell Modal",
    js: () => import("@upsells/modals/create-upsell-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.UpsellStyle.Modal",
    name: "Upsell Style Modal",
    js: () => import("@upsells/modals/upsell-style-modal.element.js"),
  },
];
