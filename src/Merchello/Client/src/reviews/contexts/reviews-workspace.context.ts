import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_REVIEWS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_REVIEWS_WORKSPACE_ALIAS = "Merchello.Reviews.Workspace";

export class MerchelloReviewsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_REVIEWS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("reviews");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_REVIEWS_ENTITY_TYPE);
    this.#entityContext.setUnique("reviews");

    new MerchelloTreeExpansionController(this, MERCHELLO_REVIEWS_ENTITY_TYPE, "reviews");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/reviews",
        component: () => import("@reviews/components/reviews-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("reviews");
        },
      },
      {
        path: "",
        redirectTo: "edit/reviews",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_REVIEWS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#unique.getValue();
  }
}

export { MerchelloReviewsWorkspaceContext as api };
