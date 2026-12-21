import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import { MERCHELLO_DEVELOPER_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const MERCHELLO_DEVELOPER_WORKSPACE_ALIAS = "Merchello.Developer.Workspace";

export class MerchelloDeveloperWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_DEVELOPER_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_DEVELOPER_ENTITY_TYPE);
    this.#entityContext.setUnique("developer");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () => import("@developer/components/developer-workspace-editor.element.js"),
      },
      {
        path: "",
        redirectTo: "edit/developer",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_DEVELOPER_ENTITY_TYPE;
  }

  getUnique(): string {
    return "developer";
  }
}

export { MerchelloDeveloperWorkspaceContext as api };
