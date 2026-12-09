import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_GIFT_CARDS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_GIFT_CARDS_WORKSPACE_ALIAS = "Merchello.GiftCards.Workspace";

export class MerchelloGiftCardsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_GIFT_CARDS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("gift-cards");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_GIFT_CARDS_ENTITY_TYPE);
    this.#entityContext.setUnique("gift-cards");

    new MerchelloTreeExpansionController(this, MERCHELLO_GIFT_CARDS_ENTITY_TYPE, "gift-cards");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/gift-cards",
        component: () => import("@gift-cards/components/gift-cards-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("gift-cards");
        },
      },
      {
        path: "",
        redirectTo: "edit/gift-cards",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_GIFT_CARDS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#unique.getValue();
  }
}

export { MerchelloGiftCardsWorkspaceContext as api };
