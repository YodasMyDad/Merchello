import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { MERCHELLO_PROVIDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { MerchelloProvidersLegacyRedirectElement } from "@providers/components/providers-legacy-redirect.element.js";

export const MERCHELLO_PROVIDERS_WORKSPACE_ALIAS = "Merchello.Providers.Workspace";

export class MerchelloProvidersWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_PROVIDERS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState("providers");
  readonly unique = this.#unique.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_PROVIDERS_ENTITY_TYPE);
    this.#entityContext.setUnique(null);

    this.routes = new UmbWorkspaceRouteManager(host);

    this.routes.setRoutes([
      // Legacy tab deep-links: /edit/providers/view/:viewPathname -> redirect to child provider workspace
      {
        path: "edit/:unique/view/:viewPathname",
        component: () =>
          import("@providers/components/providers-legacy-redirect.element.js"),
        setup: (component, info) => {
          (component as MerchelloProvidersLegacyRedirectElement).targetView =
            info.match.params.viewPathname ?? "";
        },
      },
      {
        path: "edit/:unique",
        component: () =>
          import("@providers/components/providers-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("providers");
        },
      },
      {
        path: "",
        component: () =>
          import("@providers/components/providers-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue("providers");
        },
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_PROVIDERS_ENTITY_TYPE;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export { MerchelloProvidersWorkspaceContext as api };
