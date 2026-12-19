import { MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Subscriptions.Workspace",
    name: "Merchello Subscriptions Workspace",
    api: () => import("@subscriptions/contexts/subscriptions-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Subscriptions.ListView",
    name: "Subscriptions View",
    js: () => import("@subscriptions/components/subscriptions-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_subscriptions",
      pathname: "list",
      icon: "icon-refresh",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Subscriptions.Workspace",
      },
    ],
  },
  {
    type: "modal",
    alias: "Merchello.Subscriptions.SellingPlanGroup.Modal",
    name: "Merchello Selling Plan Group Modal",
    element: () => import("@subscriptions/modals/selling-plan-group-modal.element.js"),
  },
];
