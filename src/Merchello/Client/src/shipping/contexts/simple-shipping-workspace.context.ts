import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_SHIPPING_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_SIMPLE_SHIPPING_WORKSPACE_ALIAS = "Merchello.SimpleShipping.Workspace";

export class MerchelloSimpleShippingWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_SIMPLE_SHIPPING_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState<string | undefined>("shipping");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_SHIPPING_ENTITY_TYPE);
    this.#entityContext.setUnique("shipping");
    new MerchelloTreeExpansionController(this, MERCHELLO_SHIPPING_ENTITY_TYPE, "shipping");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () => import("@shipping/components/simple-shipping-workspace.element.js"),
        setup: () => {
          this.#entityContext.setUnique("shipping");
          this.#unique.setValue("shipping");
        },
      },
      {
        path: "",
        redirectTo: "edit/shipping",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_SHIPPING_ENTITY_TYPE;
  }

  getUnique(): string {
    return "shipping";
  }
}

export { MerchelloSimpleShippingWorkspaceContext as api };
