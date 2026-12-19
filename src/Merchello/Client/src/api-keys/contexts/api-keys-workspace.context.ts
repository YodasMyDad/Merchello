import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_API_KEYS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_API_KEYS_WORKSPACE_ALIAS = "Merchello.ApiKeys.Workspace";

export class MerchelloApiKeysWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_API_KEYS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("api-keys");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_API_KEYS_ENTITY_TYPE);
    this.#entityContext.setUnique("api-keys");
    new MerchelloTreeExpansionController(this, MERCHELLO_API_KEYS_ENTITY_TYPE, "api-keys");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/api-keys",
        component: () => import("@api-keys/components/api-keys-workspace-editor.element.js"),
      },
      {
        path: "",
        redirectTo: "edit/api-keys",
      },
      {
        path: "**",
        redirectTo: "edit/api-keys",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_API_KEYS_ENTITY_TYPE;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export { MerchelloApiKeysWorkspaceContext as api };
