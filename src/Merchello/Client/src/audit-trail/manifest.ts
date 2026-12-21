import { MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.AuditTrail.Workspace",
    name: "Merchello Audit Trail Workspace",
    api: () => import("@audit-trail/contexts/audit-trail-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.AuditTrail.ListView",
    name: "Audit Trail List View",
    js: () => import("@audit-trail/components/audit-trail-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_auditTrail",
      pathname: "list",
      icon: "icon-history",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.AuditTrail.Workspace",
      },
    ],
  },
  {
    type: "modal",
    alias: "Merchello.AuditEntryDetail.Modal",
    name: "Merchello Audit Entry Detail Modal",
    js: () => import("@audit-trail/modals/audit-entry-detail-modal.element.js"),
  },
];
