import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_INVENTORY_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export const MERCHELLO_INVENTORY_WORKSPACE_ALIAS = "Merchello.Inventory.Workspace";

export class MerchelloInventoryWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_INVENTORY_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState<string | undefined>("inventory");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_INVENTORY_ENTITY_TYPE);
    this.#entityContext.setUnique("inventory");
    new MerchelloTreeExpansionController(this, MERCHELLO_INVENTORY_ENTITY_TYPE, "inventory");

    this.routes = new UmbWorkspaceRouteManager(host);

    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () =>
          import("@inventory/components/inventory-workspace-editor.element.js"),
        setup: (_component, _info) => {
          this.#unique.setValue("inventory");
        },
      },
      {
        path: "",
        redirectTo: "edit/inventory",
      },
      {
        path: "**",
        redirectTo: "edit/inventory",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_INVENTORY_ENTITY_TYPE;
  }

  getUnique(): string {
    return "inventory";
  }
}

export { MerchelloInventoryWorkspaceContext as api };
