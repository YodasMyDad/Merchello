import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_AUDIT_TRAIL_WORKSPACE_ALIAS = "Merchello.AuditTrail.Workspace";

export class MerchelloAuditTrailWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_AUDIT_TRAIL_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("audit-trail");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE);
    this.#entityContext.setUnique("audit-trail");
    new MerchelloTreeExpansionController(this, MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE, "audit-trail");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/audit-trail",
        component: () => import("@audit-trail/components/audit-trail-workspace-editor.element.js"),
      },
      {
        path: "",
        redirectTo: "edit/audit-trail",
      },
      {
        path: "**",
        redirectTo: "edit/audit-trail",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export { MerchelloAuditTrailWorkspaceContext as api };
