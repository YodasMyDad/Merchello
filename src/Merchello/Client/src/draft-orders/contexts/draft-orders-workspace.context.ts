import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_DRAFT_ORDERS_WORKSPACE_ALIAS = "Merchello.DraftOrders.Workspace";

export class MerchelloDraftOrdersWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_DRAFT_ORDERS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("draft-orders");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE);
    this.#entityContext.setUnique("draft-orders");

    new MerchelloTreeExpansionController(this, MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE, "draft-orders");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/draft-orders",
        component: () => import("@draft-orders/components/draft-orders-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("draft-orders");
        },
      },
      {
        path: "",
        redirectTo: "edit/draft-orders",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_DRAFT_ORDERS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#unique.getValue();
  }
}

export { MerchelloDraftOrdersWorkspaceContext as api };
