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
import { MERCHELLO_DISCOUNTS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import {
  DiscountMethod,
  DiscountStatus,
  DiscountValueType,
  DiscountCategory,
  DiscountRequirementType,
  type DiscountDetailDto,
} from "@discounts/types/discount.types.js";
import type {
  MerchelloFieldChangeHandler,
  MerchelloFieldChangeResult,
  MerchelloSaveHandler,
} from "@shared/types/workspace-ai-bridge.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";

export const MERCHELLO_DISCOUNTS_WORKSPACE_ALIAS = "Merchello.Discounts.Workspace";

/**
 * Unified workspace context for discounts - handles both list and detail views.
 * Propagates reactive entity identity and live edit hooks for Umbraco and Umbraco.AI.
 */
export class MerchelloDiscountsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_DISCOUNTS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  // Discount detail state
  #discountId?: string;
  #isNew = false;
  #category?: DiscountCategory;
  #defaultPriority = 1000;
  #draftDiscount?: DiscountDetailDto;
  #fieldChangeHandler?: MerchelloFieldChangeHandler;
  #saveHandler?: MerchelloSaveHandler;

  #discount = new UmbObjectState<DiscountDetailDto | undefined>(undefined);
  readonly discount = this.#discount.asObservable();

  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();

  #isSaving = new UmbBooleanState(false);
  readonly isSaving = this.#isSaving.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_DISCOUNTS_ENTITY_TYPE);
    this.#entityContext.setUnique("discounts");
    new MerchelloTreeExpansionController(this, MERCHELLO_DISCOUNTS_ENTITY_TYPE, "discounts");

    this.routes = new UmbWorkspaceRouteManager(host);
    this._loadSettings();

    // Routes ordered by specificity (most specific first)
    // All routes nested under "edit/discounts" so tree item path matching works
    // Tree item path: section/merchello/workspace/merchello-discounts/edit/discounts
    this.routes.setRoutes([
      // Create discount route (before :id to avoid matching "create" as an id)
      {
        path: "edit/discounts/create",
        component: () => import("@discounts/components/discount-detail.element.js"),
        setup: () => {
          this.#isNew = true;
          this.#discountId = undefined;
          this.#draftDiscount = undefined;
          // Extract category from query string
          const searchParams = new URLSearchParams(window.location.search);
          const categoryParam = searchParams.get("category") as DiscountCategory | null;
          this.#category = categoryParam ?? DiscountCategory.AmountOffProducts;
          const empty = this._createEmptyDiscount(this.#category);
          this.#discount.setValue(empty);
          this.#name.setValue("New Discount");
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
        },
      },
      // Discount detail route (GUID parameter)
      {
        path: "edit/discounts/:id",
        component: () => import("@discounts/components/discount-detail.element.js"),
        setup: (_component, info) => {
          this.#isNew = false;
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          this.load(id);
        },
      },
      // Discounts list route
      {
        path: "edit/discounts",
        component: () => import("@discounts/components/discounts-workspace-editor.element.js"),
        setup: () => {
          // Reset detail state when viewing list
          this.#discountId = undefined;
          this.#discount.setValue(undefined);
          this.#draftDiscount = undefined;
          this.#isNew = false;
          this.#category = undefined;
          this.#name.setValue(undefined);
          this.#entityContext.setUnique("discounts");
          this.#unique.setValue(undefined);
        },
      },
      // Default redirect
      {
        path: "",
        redirectTo: "edit/discounts",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_DISCOUNTS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    if (this.#discountId) return this.#discountId;
    if (this.#isNew) return "new";
    return "discounts";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  getIsNew(): boolean {
    return this.#isNew;
  }

  get category(): DiscountCategory | undefined {
    return this.#category;
  }

  getName(): string {
    return this.#draftDiscount?.name || this.#discount.getValue()?.name || (this.#isNew ? "New Discount" : "Untitled Discount");
  }

  hasActiveDiscount(): boolean {
    return this.#isNew || Boolean(this.#discount.getValue());
  }

  getData(): DiscountDetailDto | undefined {
    return this.#draftDiscount ?? this.#discount.getValue();
  }

  syncDraft(discount?: DiscountDetailDto): void {
    this.#draftDiscount = discount ? { ...discount } : undefined;
    if (discount) {
      this.#name.setValue(discount.name || (this.#isNew ? "New Discount" : "Untitled Discount"));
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
      return { success: false, error: "No discount is currently open." };
    }

    if (path === "name" || path === "description" || path === "code" || path === "feedPromotionName") {
      const updated = { ...current, [path]: typeof value === "string" ? value : null };
      this.#discount.setValue(updated);
      this.#draftDiscount = updated;
      if (path === "name") {
        this.#name.setValue(updated.name || "Untitled Discount");
      }
      return { success: true };
    }

    if (path === "value") {
      const numeric = typeof value === "number" ? value : Number(value);
      if (Number.isNaN(numeric) || numeric < 0) {
        return { success: false, error: "Discount value must be a non-negative number." };
      }
      const updated = { ...current, value: numeric };
      this.#discount.setValue(updated);
      this.#draftDiscount = updated;
      return { success: true };
    }

    return { success: false, error: `Unsupported discount field "${path}".` };
  }

  async requestSubmit(): Promise<void> {
    if (!this.#saveHandler) {
      throw new Error("Discount editor is not mounted and cannot be saved.");
    }
    await this.#saveHandler();
  }

  // Discount loading and management

  async load(unique: string): Promise<void> {
    this.#setActiveIdentity(unique);
    this.#isLoading.setValue(true);

    const { data, error } = await MerchelloApi.getDiscount(unique);

    if (error) {
      this.#isLoading.setValue(false);
      return;
    }

    this.#draftDiscount = undefined;
    this.#discount.setValue(data);
    this.#name.setValue(data?.name || "Untitled Discount");
    this.#category = data?.category;
    this.#isLoading.setValue(false);
  }

  async reload(): Promise<void> {
    if (this.#discountId) {
      await this.load(this.#discountId);
    }
  }

  updateDiscount(discount: DiscountDetailDto): void {
    this.#discount.setValue(discount);
    this.#draftDiscount = { ...discount };
    this.#name.setValue(discount.name || "Untitled Discount");
    if (discount.id && (this.#isNew || this.#discountId !== discount.id)) {
      this.#isNew = false;
      this.#setActiveIdentity(discount.id);
    }
  }

  getDiscount(): DiscountDetailDto | undefined {
    return this.#discount.getValue();
  }

  setIsSaving(saving: boolean): void {
    this.#isSaving.setValue(saving);
  }

  #setActiveIdentity(id: string): void {
    this.#discountId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  private async _loadSettings(): Promise<void> {
    const settings = await getStoreSettings();
    this.#defaultPriority = settings.defaultDiscountPriority;
  }

  private _createEmptyDiscount(category: DiscountCategory): DiscountDetailDto {
    const now = new Date().toISOString();
    return {
      id: "",
      name: "",
      description: null,
      showInFeed: false,
      feedPromotionName: null,
      status: DiscountStatus.Draft,
      statusLabel: "Draft",
      statusColor: "default",
      category: category,
      categoryLabel: "",
      method: DiscountMethod.Code,
      code: null,
      valueType: DiscountValueType.Percentage,
      value: 0,
      formattedValue: "",
      startsAt: now,
      endsAt: null,
      timezone: null,
      totalUsageLimit: null,
      perCustomerUsageLimit: null,
      perOrderUsageLimit: null,
      currentUsageCount: 0,
      requirementType: DiscountRequirementType.None,
      requirementValue: null,
      canCombineWithProductDiscounts: true,
      canCombineWithOrderDiscounts: true,
      canCombineWithShippingDiscounts: true,
      applyAfterTax: false,
      priority: this.#defaultPriority,
      dateCreated: now,
      dateUpdated: now,
      createdBy: null,
      targetRules: [],
      eligibilityRules: [],
      buyXGetYConfig: null,
      freeShippingConfig: null,
    };
  }
}

export const MERCHELLO_DISCOUNTS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloDiscountsWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloDiscountsWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_DISCOUNTS_ENTITY_TYPE,
);

export { MerchelloDiscountsWorkspaceContext as api };
