import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_SUBSCRIPTIONS_WORKSPACE_ALIAS = "Merchello.Subscriptions.Workspace";

export class MerchelloSubscriptionsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_SUBSCRIPTIONS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("subscriptions");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE);
    this.#entityContext.setUnique("subscriptions");

    new MerchelloTreeExpansionController(this, MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE, "subscriptions");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/subscriptions",
        component: () => import("@subscriptions/components/subscriptions-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("subscriptions");
        },
      },
      {
        path: "",
        redirectTo: "edit/subscriptions",
      },
      {
        path: "**",
        redirectTo: "edit/subscriptions",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#unique.getValue();
  }
}

export { MerchelloSubscriptionsWorkspaceContext as api };
