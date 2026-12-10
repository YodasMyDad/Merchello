import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext, UmbWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbObjectState, UmbBooleanState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_UPSELLS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import {
  UpsellStatus,
  UpsellDisplayLocation,
  UpsellSortBy,
  CheckoutUpsellMode,
  type UpsellDetailDto,
} from "@upsells/types/upsell.types.js";
import type {
  MerchelloFieldChangeHandler,
  MerchelloFieldChangeResult,
  MerchelloSaveHandler,
} from "@shared/types/workspace-ai-bridge.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

export const MERCHELLO_UPSELLS_WORKSPACE_ALIAS = "Merchello.Upsells.Workspace";

export class MerchelloUpsellsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_UPSELLS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  #upsellId?: string;
  #isNew = false;
  #draftUpsell?: UpsellDetailDto;
  #fieldChangeHandler?: MerchelloFieldChangeHandler;
  #saveHandler?: MerchelloSaveHandler;
  #loadRequestId = 0;

  #upsell = new UmbObjectState<UpsellDetailDto | undefined>(undefined);
  readonly upsell = this.#upsell.asObservable();

  #isNewState = new UmbBooleanState(false);
  readonly isNewObservable = this.#isNewState.asObservable();

  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();

  #error = new UmbStringState<string | null>(null);
  readonly error = this.#error.asObservable();

  #isSaving = new UmbBooleanState(false);
  readonly isSaving = this.#isSaving.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_UPSELLS_ENTITY_TYPE);
    this.#entityContext.setUnique("upsells");

    new MerchelloTreeExpansionController(this, MERCHELLO_UPSELLS_ENTITY_TYPE, "upsells");

    this.routes = new UmbWorkspaceRouteManager(host);

    this.routes.setRoutes([
      {
        path: "edit/upsells/create",
        component: () => import("@upsells/components/upsell-detail.element.js"),
        setup: () => {
          this.#loadRequestId++;
          this.#isNew = true;
          this.#isNewState.setValue(true);
          this.#upsellId = undefined;
          this.#draftUpsell = undefined;
          this.#error.setValue(null);
          this.#isLoading.setValue(false);
          const empty = this._createEmptyUpsell();
          this.#upsell.setValue(empty);
          this.#name.setValue(localizeTerm(this, "merchelloUpsells_newUpsell", "New Upsell"));
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
        },
      },
      {
        path: "edit/upsells/:id",
        component: () => import("@upsells/components/upsell-detail.element.js"),
        setup: (_component, info) => {
          this.#isNew = false;
          this.#isNewState.setValue(false);
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          void this.load(id);
        },
      },
      {
        path: "edit/upsells",
        component: () => import("@upsells/components/upsells-workspace-editor.element.js"),
        setup: () => {
          this.#loadRequestId++;
          this.#upsellId = undefined;
          this.#upsell.setValue(undefined);
          this.#draftUpsell = undefined;
          this.#isNew = false;
          this.#isNewState.setValue(false);
          this.#error.setValue(null);
          this.#isLoading.setValue(false);
          this.#name.setValue(undefined);
          this.#entityContext.setUnique("upsells");
          this.#unique.setValue(undefined);
        },
      },
      {
        path: "",
        redirectTo: "edit/upsells",
      },
      {
        path: "**",
        redirectTo: "edit/upsells",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_UPSELLS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    if (this.#upsellId) return this.#upsellId;
    if (this.#isNew) return "new";
    return "upsells";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  getIsNew(): boolean {
    return this.#isNew;
  }

  getName(): string {
    return (
      this.#draftUpsell?.name ||
      this.#upsell.getValue()?.name ||
      (this.#isNew
        ? localizeTerm(this, "merchelloUpsells_newUpsell", "New Upsell")
        : localizeTerm(this, "merchelloUpsells_untitledUpsell", "Untitled Upsell"))
    );
  }

  hasActiveUpsell(): boolean {
    return this.#isNew || Boolean(this.#upsell.getValue());
  }

  getData(): UpsellDetailDto | undefined {
    return this.#draftUpsell ?? this.#upsell.getValue();
  }

  syncDraft(upsell?: UpsellDetailDto): void {
    this.#draftUpsell = upsell ? { ...upsell } : undefined;
    if (upsell) {
      this.#name.setValue(
        upsell.name ||
          (this.#isNew
            ? localizeTerm(this, "merchelloUpsells_newUpsell", "New Upsell")
            : localizeTerm(this, "merchelloUpsells_untitledUpsell", "Untitled Upsell")),
      );
    }
  }

  registerEditorBridge(fieldHandler: MerchelloFieldChangeHandler, saveHandler: MerchelloSaveHandler): void {
    this.#fieldChangeHandler = fieldHandler;
    this.#saveHandler = saveHandler;
  }

  unregisterEditorBridge(): void {
    this.#fieldChangeHandler = undefined;
    this.#saveHandler = undefined;
  }

  async applyFieldChange(path: string, value: unknown): Promise<MerchelloFieldChangeResult> {
    if (this.#fieldChangeHandler) {
      return await this.#fieldChangeHandler(path, value);
    }

    const current = this.getData();
    if (!current) {
      return { success: false, error: "No upsell is currently open." };
    }

    if (path === "name" || path === "description" || path === "heading" || path === "message") {
      const updated = { ...current, [path]: typeof value === "string" ? value : "" };
      this.#upsell.setValue(updated);
      this.#draftUpsell = updated;
      if (path === "name") {
        this.#name.setValue(updated.name || localizeTerm(this, "merchelloUpsells_untitledUpsell", "Untitled Upsell"));
      }
      return { success: true };
    }

    return { success: false, error: `Unsupported upsell field "${path}".` };
  }

  async requestSubmit(): Promise<void> {
    if (!this.#saveHandler) {
      throw new Error("Upsell editor is not mounted and cannot be saved.");
    }
    await this.#saveHandler();
  }

  async load(unique: string): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this.#setActiveIdentity(unique);
    this.#isLoading.setValue(true);
    this.#error.setValue(null);

    const { data, error } = await MerchelloApi.getUpsell(unique);

    if (requestId !== this.#loadRequestId) {
      return;
    }

    if (error) {
      this.#upsell.setValue(undefined);
      this.#draftUpsell = undefined;
      this.#error.setValue(error.message || localizeTerm(this, "merchelloUpsells_failedToLoad", "Failed to load upsell."));
      this.#isLoading.setValue(false);
      return;
    }

    this.#draftUpsell = undefined;
    this.#upsell.setValue(data);
    this.#name.setValue(data?.name || localizeTerm(this, "merchelloUpsells_untitledUpsell", "Untitled Upsell"));
    this.#error.setValue(null);
    this.#isLoading.setValue(false);
  }

  async reload(): Promise<void> {
    if (this.#upsellId) {
      await this.load(this.#upsellId);
    }
  }

  updateUpsell(upsell: UpsellDetailDto): void {
    this.#upsell.setValue(upsell);
    this.#draftUpsell = { ...upsell };
    this.#name.setValue(
      upsell.name ||
        (this.#isNew
          ? localizeTerm(this, "merchelloUpsells_newUpsell", "New Upsell")
          : localizeTerm(this, "merchelloUpsells_untitledUpsell", "Untitled Upsell")),
    );
    if (upsell.id && (this.#isNew || this.#upsellId !== upsell.id)) {
      this.#isNew = false;
      this.#isNewState.setValue(false);
      this.#setActiveIdentity(upsell.id);
    }
  }

  getUpsell(): UpsellDetailDto | undefined {
    return this.#upsell.getValue();
  }

  setIsSaving(saving: boolean): void {
    this.#isSaving.setValue(saving);
  }

  #setActiveIdentity(id: string): void {
    this.#upsellId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  private _createEmptyUpsell(): UpsellDetailDto {
    const now = new Date().toISOString();
    return {
      id: "",
      name: "",
      description: undefined,
      heading: "",
      message: undefined,
      status: UpsellStatus.Draft,
      statusLabel: "Draft",
      statusColor: "default",
      displayLocation: UpsellDisplayLocation.Checkout,
      checkoutMode: CheckoutUpsellMode.Inline,
      defaultChecked: false,
      autoAddToBasket: false,
      sortBy: UpsellSortBy.BestSeller,
      maxProducts: 4,
      suppressIfInCart: true,
      priority: 1000,
      startsAt: now,
      endsAt: undefined,
      timezone: undefined,
      dateCreated: now,
      dateUpdated: now,
      triggerRules: [],
      recommendationRules: [],
      eligibilityRules: [],
    };
  }
}

export const MERCHELLO_UPSELLS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloUpsellsWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloUpsellsWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_UPSELLS_ENTITY_TYPE,
);

export { MerchelloUpsellsWorkspaceContext as api };
