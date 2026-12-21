import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext, UmbWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbBooleanState, UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_RETURNS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import type { ReturnDetailDto } from "@returns/types/return.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

export const MERCHELLO_RETURNS_WORKSPACE_ALIAS = "Merchello.Returns.Workspace";

/**
 * Unified workspace context for returns (RMAs) - handles list and detail views.
 * Propagates reactive entity identity for Umbraco and Umbraco.AI integration.
 */
export class MerchelloReturnsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_RETURNS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  #returnId?: string;
  #loadRequestId = 0;
  #returnData = new UmbObjectState<ReturnDetailDto | undefined>(undefined);
  readonly returnData = this.#returnData.asObservable();

  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();

  #loadError = new UmbStringState<string | undefined>(undefined);
  readonly loadError = this.#loadError.asObservable();

  #handleStoreChanged = (): void => {
    if (this.#returnId) {
      void this.load(this.#returnId);
    }
  };

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);

    this.#entityContext.setEntityType(MERCHELLO_RETURNS_ENTITY_TYPE);
    this.#entityContext.setUnique("returns");

    new MerchelloTreeExpansionController(this, MERCHELLO_RETURNS_ENTITY_TYPE, "returns");

    this.routes = new UmbWorkspaceRouteManager(host);

    this.routes.setRoutes([
      {
        path: "edit/returns/:id",
        component: () => import("@returns/components/return-detail.element.js"),
        setup: (_component, info) => {
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          void this.load(id);
        },
      },
      {
        path: "edit/returns",
        component: () => import("@returns/components/returns-workspace-editor.element.js"),
        setup: () => {
          this.#loadRequestId++;
          this.#returnId = undefined;
          this.#returnData.setValue(undefined);
          this.#isLoading.setValue(false);
          this.#loadError.setValue(undefined);
          this.#name.setValue(undefined);
          this.#entityContext.setUnique("returns");
          this.#unique.setValue(undefined);
        },
      },
      {
        path: "",
        redirectTo: "edit/returns",
      },
      {
        path: "**",
        redirectTo: "edit/returns",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_RETURNS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#returnId ?? "returns";
  }

  getName(): string {
    const ret = this.#returnData.getValue();
    return ret?.rmaNumber
      ? localizeTerm(this, "merchelloReturns_returnNumberTitle", "Return %0%", ret.rmaNumber)
      : localizeTerm(this, "merchelloReturns_returnSingular", "Return");
  }

  hasActiveReturn(): boolean {
    return Boolean(this.#returnId);
  }

  getData(): ReturnDetailDto | undefined {
    return this.#returnData.getValue();
  }

  async load(unique: string): Promise<void> {
    const requestId = ++this.#loadRequestId;
    const isSwitching = this.#returnData.getValue()?.id !== unique;

    this.#setActiveIdentity(unique);
    this.#loadError.setValue(undefined);

    if (isSwitching) {
      this.#returnData.setValue(undefined);
      this.#isLoading.setValue(true);
    }

    const { data, error } = await MerchelloApi.getReturn(unique);

    if (requestId !== this.#loadRequestId) {
      return;
    }

    if (error || !data) {
      this.#loadError.setValue(
        error?.message || localizeTerm(this, "merchelloReturns_failedToLoadReturn", "Failed to load return"),
      );
      this.#isLoading.setValue(false);
      return;
    }

    this.#returnData.setValue(data);
    this.#loadError.setValue(undefined);
    this.#isLoading.setValue(false);
    this.#name.setValue(
      data.rmaNumber
        ? localizeTerm(this, "merchelloReturns_returnNumberTitle", "Return %0%", data.rmaNumber)
        : localizeTerm(this, "merchelloReturns_returnSingular", "Return"),
    );
  }

  async reload(): Promise<void> {
    if (this.#returnId) {
      await this.load(this.#returnId);
    }
  }

  override destroy(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    super.destroy();
  }

  #setActiveIdentity(id: string): void {
    this.#returnId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }
}

export const MERCHELLO_RETURNS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloReturnsWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloReturnsWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_RETURNS_ENTITY_TYPE,
);

export { MerchelloReturnsWorkspaceContext as api };
