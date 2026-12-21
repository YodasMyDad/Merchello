import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import { MERCHELLO_CONFIG_SYNC_WORKSPACE_ALIAS } from "@settings/types/settings-area.types.js";
import { MERCHELLO_CONFIG_SYNC_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";

export class MerchelloConfigSyncWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_CONFIG_SYNC_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("config-sync");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_CONFIG_SYNC_ENTITY_TYPE);
    this.#entityContext.setUnique("config-sync");
    new MerchelloTreeExpansionController(this, MERCHELLO_CONFIG_SYNC_ENTITY_TYPE, "config-sync");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () => import("@settings/components/config-sync-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("config-sync");
        },
      },
      {
        path: "",
        redirectTo: "edit/config-sync",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_CONFIG_SYNC_ENTITY_TYPE;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export { MerchelloConfigSyncWorkspaceContext as api };
