import { MERCHELLO_RETURNS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "modal",
    alias: "Merchello.CreateReturn.Modal",
    name: "Merchello Create Return Modal",
    js: () => import("@returns/modals/create-return-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.ApproveReturn.Modal",
    name: "Merchello Approve Return Modal",
    js: () => import("@returns/modals/approve-return-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.RejectReturn.Modal",
    name: "Merchello Reject Return Modal",
    js: () => import("@returns/modals/reject-return-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.ReceiveReturn.Modal",
    name: "Merchello Receive Return Modal",
    js: () => import("@returns/modals/receive-return-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.ProcessReturnRefund.Modal",
    name: "Merchello Process Return Refund Modal",
    js: () => import("@returns/modals/process-return-refund-modal.element.js"),
  },
  {
    type: "modal",
    alias: "Merchello.RestockReturn.Modal",
    name: "Merchello Restock Return Modal",
    js: () => import("@returns/modals/restock-return-modal.element.js"),
  },
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.Returns.Workspace",
    name: "Merchello Returns Workspace",
    api: () => import("@returns/contexts/returns-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_RETURNS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.Returns.ListView",
    name: "Returns List View",
    js: () => import("@returns/components/returns-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_returns",
      pathname: "list",
      icon: "icon-undo",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.Returns.Workspace",
      },
    ],
  },
];
