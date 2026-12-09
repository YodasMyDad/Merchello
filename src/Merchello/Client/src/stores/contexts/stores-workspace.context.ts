import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_STORES_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_STORES_WORKSPACE_ALIAS = "Merchello.Stores.Workspace";

export class MerchelloStoresWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_STORES_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("stores");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_STORES_ENTITY_TYPE);
    this.#entityContext.setUnique("stores");

    new MerchelloTreeExpansionController(this, MERCHELLO_STORES_ENTITY_TYPE, "stores");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/stores",
        component: () => import("@stores/components/stores-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("stores");
        },
      },
      {
        path: "",
        redirectTo: "edit/stores",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_STORES_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#unique.getValue();
  }
}

export { MerchelloStoresWorkspaceContext as api };
