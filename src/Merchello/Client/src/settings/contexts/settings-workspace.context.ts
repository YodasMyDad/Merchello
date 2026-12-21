import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import { UMB_WORKSPACE_CONTEXT, UmbWorkspaceRouteManager } from "@umbraco-cms/backoffice/workspace";
import { MERCHELLO_ROOT_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const MERCHELLO_ROOT_WORKSPACE_ALIAS = "Merchello.Root.Workspace";

function hasLegacySettingsQueryRedirect(): boolean {
  if (typeof window === "undefined") return false;
  const params = new URLSearchParams(window.location.search);
  return Boolean(params.get("tab")?.trim() || params.get("mcpProposal")?.trim());
}

export class MerchelloSettingsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_ROOT_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;
  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("root");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_ROOT_ENTITY_TYPE);
    this.#entityContext.setUnique(null);

    const resolveRootComponent = () =>
      hasLegacySettingsQueryRedirect()
        ? import("@settings/components/settings-legacy-redirect.element.js")
        : import("@settings/components/settings-workspace-editor.element.js");

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: resolveRootComponent,
        setup: () => {
          this.#unique.setValue("root");
        },
      },
      {
        path: "",
        component: resolveRootComponent,
        setup: () => {
          this.#unique.setValue("root");
        },
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_ROOT_ENTITY_TYPE;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export { MerchelloSettingsWorkspaceContext as api };
