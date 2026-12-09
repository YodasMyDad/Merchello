import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import type { MerchelloDiscountsWorkspaceContext } from "@discounts/contexts/discounts-workspace.context.js";
import type {
  DiscountDetailDto,
  CreateDiscountDto,
  UpdateDiscountDto,
  DiscountTargetRuleDto,
  DiscountEligibilityRuleDto,
  DiscountBuyXGetYConfigDto,
  DiscountFreeShippingConfigDto,
} from "@discounts/types/discount.types.js";
import {
  BuyXGetYSelectionMethod,
  BuyXTriggerType,
  DiscountCategory,
  DiscountMethod,
  DiscountTargetType,
  DiscountValueType,
  DiscountRequirementType,
  DiscountStatus,
  FreeShippingCountryScope,
  DISCOUNT_CATEGORIES,
} from "@discounts/types/discount.types.js";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import type { ShippingOptionDto } from "@shipping/types/shipping.types.js";
import { getCurrencyStep } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings, isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import { navigateToDiscountsList, getDiscountsListHref, replaceToDiscountDetail } from "@shared/utils/navigation.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { MERCHELLO_COLLECTION_PICKER_MODAL } from "@collections/modals/collection-picker-modal.token.js";
import { MERCHELLO_PRODUCT_TYPE_PICKER_MODAL } from "@product-types/modals/product-type-picker-modal.token.js";
import { MERCHELLO_SUPPLIER_PICKER_MODAL } from "@suppliers/modals/supplier-picker-modal.token.js";
import { MERCHELLO_WAREHOUSE_PICKER_MODAL } from "@warehouses/modals/warehouse-picker-modal.token.js";
import { MERCHELLO_FILTER_PICKER_MODAL } from "@filters/modals/filter-picker-modal.token.js";
import "@discounts/components/discount-summary-card.element.js";
import "@discounts/components/discount-performance.element.js";
import "@discounts/components/eligibility-rule-builder.element.js";
import "@discounts/components/target-rule-builder.element.js";
import "@discounts/components/discount-advanced-rules.element.js";
import type { DiscountAdvancedPatch } from "@discounts/components/discount-advanced-rules.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";

function normalizeUtcIsoString(isoString: string): string {
  const trimmed = isoString.trim();
  return /Z$|[+-]\d{2}:\d{2}$/i.test(trimmed) ? trimmed : `${trimmed}Z`;
}

@customElement("merchello-discount-detail")
export class MerchelloDiscountDetailElement extends UmbElementMixin(LitElement) {
  @state() private _discount?: DiscountDetailDto;
  @state() private _isNew = true;
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _isSaving = false;
  @state() private _isTogglingStatus = false;
  @state() private _isDirty = false;
  @state() private _validationErrors: Map<string, string> = new Map();
  @state() private _codeAvailable: boolean | null = null;
  @state() private _isGeneratingCode = false;
  @state() private _targetRules: DiscountTargetRuleDto[] = [];
  @state() private _eligibilityRules: DiscountEligibilityRuleDto[] = [];
  @state() private _discountCodeLength = 8;
  @state() private _currencyCode = getCurrencyCode();
  @state() private _currencySymbol = getCurrencySymbol();
  @state() private _countries: CountryDto[] = [];
  @state() private _shippingOptions: ShippingOptionDto[] = [];
  @state() private _selectedCountryToAdd = "";

  // Router state for URL-based tab navigation
  @state() private _routes: UmbRoute[] = [];
  @state() private _routerPath?: string;
  @state() private _activePath = "";

  #workspaceContext?: MerchelloDiscountsWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #codeCheckDebounce?: ReturnType<typeof setTimeout>;
  #codeCheckRequestId = 0;
  #unsubscribeSettings?: () => void;
  #loadedFreeShippingLookups = false;

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => { void this._handleSave(); },
      canSave: () =>
        !this._isLoading &&
        !this._isSaving &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite),
      isDirty: () => this._isDirty,
      sameWorkspacePrefix: () =>
        this._discount?.id ? `edit/discounts/${this._discount.id}` : "edit/discounts/create",
    });
    this._initRoutes();
    this._loadSettings();

    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloDiscountsWorkspaceContext;
      if (!this.#workspaceContext) return;
      this.#workspaceContext.registerEditorBridge(
        (path, value) => this._applyAiFieldChange(path, value),
        () => this._handleWorkspaceSubmit(),
      );
      this._isNew = this.#workspaceContext.isNew;

      this.observe(this.#workspaceContext.isNewObservable, (isNew) => {
        this._isNew = isNew;
      }, "_isNew");

      this.observe(this.#workspaceContext.discount, (discount) => {
        const isDifferentEntity = discount?.id !== this._discount?.id;
        this._discount = discount;
        this._targetRules = discount?.targetRules ?? [];
        this._eligibilityRules = discount?.eligibilityRules ?? [];
        if (isDifferentEntity) {
          this._isDirty = false;
          this._validationErrors.clear();
          this._codeAvailable = null;
        }
        if (discount?.category === DiscountCategory.FreeShipping && !this.#loadedFreeShippingLookups) {
          this._loadFreeShippingLookups();
        }
        this._isLoading = false;
      }, "_discount");

      this.observe(this.#workspaceContext.isLoading, (isLoading) => {
        this._isLoading = isLoading;
      }, "_isLoading");

      this.observe(this.#workspaceContext.error, (error) => {
        this._loadError = error;
      }, "_error");

      this.observe(this.#workspaceContext.isSaving, (isSaving) => {
        this._isSaving = isSaving;
      }, "_isSaving");
    });

    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });

    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
      this._discountCodeLength = settings.discountCodeLength;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribeSettings?.();
    this.#unsubscribeSettings = undefined;
    this.#workspaceContext?.unregisterEditorBridge();
    this.#codeCheckRequestId++;
    if (this.#codeCheckDebounce) {
      clearTimeout(this.#codeCheckDebounce);
      this.#codeCheckDebounce = undefined;
    }
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("_discount")) {
      this.#workspaceContext?.syncDraft(this._discount);
    }
  }

  private _applyAiFieldChange(path: string, value: unknown): { success: boolean; error?: string } {
    if (!this._discount) {
      return { success: false, error: "No discount is loaded." };
    }
    const normalized = path.trim();
    switch (normalized) {
      case "name":
        this._discount = { ...this._discount, name: typeof value === "string" ? value : "" };
        return { success: true };
      case "description":
        this._discount = { ...this._discount, description: typeof value === "string" ? value : null };
        return { success: true };
      case "code":
        this._discount = { ...this._discount, code: typeof value === "string" ? value.trim() : null };
        return { success: true };
      case "feedPromotionName":
        this._discount = { ...this._discount, feedPromotionName: typeof value === "string" ? value : null };
        return { success: true };
      case "value": {
        const numeric = typeof value === "number" ? value : Number(value);
        if (Number.isNaN(numeric) || numeric < 0) {
          return { success: false, error: "Discount value must be a non-negative number." };
        }
        this._discount = { ...this._discount, value: numeric };
        return { success: true };
      }
      default:
        return { success: false, error: `Unsupported discount field "${normalized}".` };
    }
  }

  private async _handleWorkspaceSubmit(): Promise<void> {
    if (!this._discount || !this._validate()) {
      const errors = Array.from(this._validationErrors.values());
      throw new Error(errors.join("; ") || "Discount validation failed.");
    }
    const saveError = await this._handleSave();
    if (saveError) {
      throw new Error(saveError);
    }
  }

  private async _loadSettings(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.isConnected) return;
    this._discountCodeLength = settings.discountCodeLength;
    this._currencyCode = settings.currencyCode;
    this._currencySymbol = settings.currencySymbol;
  }

  private async _loadFreeShippingLookups(): Promise<void> {
    this.#loadedFreeShippingLookups = true;
    const [countriesRes, shippingRes] = await Promise.all([
      MerchelloApi.getCountries(),
      MerchelloApi.getShippingOptions(),
    ]);
    if (!this.isConnected) return;
    if (countriesRes.data) {
      this._countries = countriesRes.data;
    }
    if (shippingRes.data) {
      this._shippingOptions = shippingRes.data;
    }
  }

  // ============================================
  // Router Methods
  // ============================================

  /**
   * Initialize routes for URL-based tab navigation
   */
  private _initRoutes(): void {
    const stubComponent = (): HTMLElement => document.createElement("div");

    this._routes = [
      { path: "tab/details", component: stubComponent },
      { path: "tab/targets", component: stubComponent },
      { path: "tab/requirements", component: stubComponent },
      { path: "tab/eligibility", component: stubComponent },
      { path: "tab/combinations", component: stubComponent },
      { path: "tab/schedule", component: stubComponent },
      { path: "tab/advanced", component: stubComponent },
      { path: "tab/performance", component: stubComponent },
      { path: "", redirectTo: "tab/details" },
      { path: "**", redirectTo: "tab/details" },
    ];
  }

  /**
   * Get the currently active tab from the router path
   */
  private _getActiveTab(): string {
    if (this._activePath.includes("tab/targets") && this._showTargetsTab()) return "targets";
    if (this._activePath.includes("tab/requirements")) return "requirements";
    if (this._activePath.includes("tab/eligibility")) return "eligibility";
    if (this._activePath.includes("tab/combinations")) return "combinations";
    if (this._activePath.includes("tab/schedule")) return "schedule";
    if (this._activePath.includes("tab/advanced")) return "advanced";
    if (this._activePath.includes("tab/performance") && !this._isNew) return "performance";
    return "details";
  }

  private _showTargetsTab(): boolean {
    const cat = this._discount?.category;
    return cat === DiscountCategory.AmountOffProducts || cat === DiscountCategory.BuyXGetY;
  }

  private _getTabHref(tabName: string): string {
    let basePath = this._routerPath?.replace(/\/$/, "") ?? "";
    // After creation, replaceToDiscountDetail updates the URL, but _routerPath may still reflect /create
    if (!this._isNew && this._discount?.id && basePath.endsWith("/create")) {
      basePath = basePath.replace(/\/create$/, `/${this._discount.id}`);
    }
    return basePath ? `${basePath}/tab/${tabName}` : `tab/${tabName}`;
  }

  private _navigateToTab(tabName: string): void {
    const href = this._getTabHref(tabName);
    window.history.pushState(null, "", href);
    window.dispatchEvent(new PopStateEvent("popstate"));
    this._activePath = `tab/${tabName}`;
  }

  /**
   * Handle router slot initialization
   */
  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath;
  }

  /**
   * Handle router slot path changes
   */
  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
  }

  private _getCategoryInfo(category: DiscountCategory): typeof DISCOUNT_CATEGORIES[number] | undefined {
    return DISCOUNT_CATEGORIES.find((c) => c.category === category);
  }

  private _getMethodOptions(): Array<{ name: string; value: string; selected: boolean }> {
    return [
      { name: "Discount code", value: DiscountMethod.Code, selected: this._discount?.method === DiscountMethod.Code },
      { name: "Automatic discount", value: DiscountMethod.Automatic, selected: this._discount?.method === DiscountMethod.Automatic },
    ];
  }

  private _getValueTypeOptions(): Array<{ name: string; value: string; selected: boolean }> {
    const options: Array<{ name: string; value: string; selected: boolean }> = [
      { name: "Percentage", value: DiscountValueType.Percentage, selected: this._discount?.valueType === DiscountValueType.Percentage },
      { name: "Fixed amount", value: DiscountValueType.FixedAmount, selected: this._discount?.valueType === DiscountValueType.FixedAmount },
    ];
    if (this._discount?.category === DiscountCategory.BuyXGetY) {
      options.push({ name: "Free", value: DiscountValueType.Free, selected: this._discount?.valueType === DiscountValueType.Free });
    }
    return options;
  }

  private _getRequirementTypeOptions(): Array<{ name: string; value: string; selected: boolean }> {
    return [
      { name: "No minimum requirements", value: DiscountRequirementType.None, selected: this._discount?.requirementType === DiscountRequirementType.None },
      { name: "Minimum purchase amount", value: DiscountRequirementType.MinimumPurchaseAmount, selected: this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount },
      { name: "Minimum quantity of items", value: DiscountRequirementType.MinimumQuantity, selected: this._discount?.requirementType === DiscountRequirementType.MinimumQuantity },
    ];
  }

  private _getHeadline(): string {
    if (this._isNew) {
      const categoryInfo = this._getCategoryInfo(this._discount?.category ?? DiscountCategory.AmountOffProducts);
      return `Create ${categoryInfo?.label ?? "discount"}`;
    }
    return this._discount?.name ?? "Edit discount";
  }

  private _handleInputChange(field: keyof DiscountDetailDto, value: unknown): void {
    if (!this._discount) return;

    this._isDirty = true;
    const updated = { ...this._discount, [field]: value };
    this.#workspaceContext?.updateDiscount(updated);
    this._validationErrors.delete(field);
    this.requestUpdate();
  }

  private _getBuyXGetYConfig(): DiscountBuyXGetYConfigDto {
    return (
      this._discount?.buyXGetYConfig ?? {
        buyTriggerType: BuyXTriggerType.MinimumQuantity,
        buyTriggerValue: 1,
        buyTargetType: DiscountTargetType.AllProducts,
        buyTargetIds: null,
        buyTargetNames: null,
        getQuantity: 1,
        getTargetType: DiscountTargetType.AllProducts,
        getTargetIds: null,
        getTargetNames: null,
        getValueType: DiscountValueType.Free,
        getValue: 0,
        selectionMethod: BuyXGetYSelectionMethod.Cheapest,
      }
    );
  }

  private _updateBuyXGetYConfig(updates: Partial<DiscountBuyXGetYConfigDto>): void {
    const nextConfig: DiscountBuyXGetYConfigDto = { ...this._getBuyXGetYConfig(), ...updates };
    this._validationErrors.delete("buyXGetYConfig");
    this._handleInputChange("buyXGetYConfig", nextConfig);
  }

  private _getFreeShippingConfig(): DiscountFreeShippingConfigDto {
    return (
      this._discount?.freeShippingConfig ?? {
        countryScope: FreeShippingCountryScope.AllCountries,
        countryCodes: null,
        excludeRatesOverAmount: false,
        excludeRatesOverValue: null,
        allowedShippingOptionIds: null,
      }
    );
  }

  private _updateFreeShippingConfig(updates: Partial<DiscountFreeShippingConfigDto>): void {
    const nextConfig: DiscountFreeShippingConfigDto = { ...this._getFreeShippingConfig(), ...updates };
    this._validationErrors.delete("freeShippingConfig");
    this._handleInputChange("freeShippingConfig", nextConfig);
  }

  private async _openBuyXGetYTargetPicker(side: "buy" | "get"): Promise<void> {
    if (!this.#modalManager) return;
    const config = this._getBuyXGetYConfig();
    const targetType = side === "buy" ? config.buyTargetType : config.getTargetType;
    const existingIds = (side === "buy" ? config.buyTargetIds : config.getTargetIds) ?? [];
    const existingNames = existingIds.map(
      (id, idx) => (side === "buy" ? config.buyTargetNames?.[idx] : config.getTargetNames?.[idx]) ?? id,
    );

    let pickedIds: string[] = [];
    let pickedNames: string[] = [];

    if (targetType === DiscountTargetType.SpecificProducts) {
      const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
        data: {
          config: {
            currencySymbol: this._currencySymbol,
            currencyCode: this._currencyCode,
            excludeProductIds: existingIds,
            propertyEditorMode: true,
            showAddons: false,
          },
        },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selections?.length) return;
      pickedIds = result.selections.map((s) => s.productId);
      pickedNames = result.selections.map((s) => s.name);
    } else if (targetType === DiscountTargetType.Collections) {
      const modal = this.#modalManager.open(this, MERCHELLO_COLLECTION_PICKER_MODAL, {
        data: { excludeIds: existingIds, multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedIds?.length) return;
      pickedIds = result.selectedIds;
      pickedNames = result.selectedNames ?? [];
    } else if (targetType === DiscountTargetType.ProductFilters) {
      const modal = this.#modalManager.open(this, MERCHELLO_FILTER_PICKER_MODAL, {
        data: { excludeFilterIds: existingIds, multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedFilterIds?.length) return;
      pickedIds = result.selectedFilterIds;
      pickedNames = result.selectedFilterNames ?? [];
    } else if (targetType === DiscountTargetType.ProductTypes) {
      const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_TYPE_PICKER_MODAL, {
        data: { excludeIds: existingIds, multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedIds?.length) return;
      pickedIds = result.selectedIds;
      pickedNames = result.selectedNames ?? [];
    } else if (targetType === DiscountTargetType.Suppliers) {
      const modal = this.#modalManager.open(this, MERCHELLO_SUPPLIER_PICKER_MODAL, {
        data: { excludeIds: existingIds, multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedIds?.length) return;
      pickedIds = result.selectedIds;
      pickedNames = result.selectedNames ?? [];
    } else if (targetType === DiscountTargetType.Warehouses) {
      const modal = this.#modalManager.open(this, MERCHELLO_WAREHOUSE_PICKER_MODAL, {
        data: { excludeIds: existingIds, multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedIds?.length) return;
      pickedIds = result.selectedIds;
      pickedNames = result.selectedNames ?? [];
    } else {
      return;
    }

    const seen = new Set(existingIds);
    const nextIds = [...existingIds];
    const nextNames = [...existingNames];
    pickedIds.forEach((id, i) => {
      if (!seen.has(id)) {
        seen.add(id);
        nextIds.push(id);
        nextNames.push(pickedNames[i] ?? id);
      }
    });

    if (side === "buy") {
      this._updateBuyXGetYConfig({ buyTargetIds: nextIds, buyTargetNames: nextNames });
    } else {
      this._updateBuyXGetYConfig({ getTargetIds: nextIds, getTargetNames: nextNames });
    }
  }

  private _removeBuyXGetYTarget(side: "buy" | "get", idToRemove: string): void {
    const config = this._getBuyXGetYConfig();
    const existingIds = (side === "buy" ? config.buyTargetIds : config.getTargetIds) ?? [];
    const existingNames = existingIds.map(
      (id, idx) => (side === "buy" ? config.buyTargetNames?.[idx] : config.getTargetNames?.[idx]) ?? id,
    );
    const removeIdx = existingIds.indexOf(idToRemove);
    if (removeIdx === -1) return;

    const nextIds = existingIds.filter((_, i) => i !== removeIdx);
    const nextNames = existingNames.filter((_, i) => i !== removeIdx);

    if (side === "buy") {
      this._updateBuyXGetYConfig({ buyTargetIds: nextIds, buyTargetNames: nextNames });
    } else {
      this._updateBuyXGetYConfig({ getTargetIds: nextIds, getTargetNames: nextNames });
    }
  }

  private _handleCodeInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    // Allow uppercase letters, numbers, hyphens, and underscores (matches backend DiscountService regex)
    const code = input.value.toUpperCase().replace(/[^A-Z0-9_-]/g, "");
    this._handleInputChange("code", code || null);

    // Debounce code availability check with stale-request guard
    if (this.#codeCheckDebounce) {
      clearTimeout(this.#codeCheckDebounce);
      this.#codeCheckDebounce = undefined;
    }

    const requestId = ++this.#codeCheckRequestId;
    if (code) {
      this.#codeCheckDebounce = setTimeout(() => {
        this._checkCodeAvailability(code, requestId);
      }, 500);
    } else {
      this._codeAvailable = null;
    }
  }

  private async _checkCodeAvailability(code: string, requestId: number): Promise<void> {
    const { data, error } = await MerchelloApi.checkDiscountCodeAvailable(
      code,
      this._isNew ? undefined : this._discount?.id
    );
    if (!this.isConnected || requestId !== this.#codeCheckRequestId) return;

    if (!error && data) {
      this._codeAvailable = data.isAvailable ?? data.available ?? null;
    }
  }

  private async _handleGenerateCode(): Promise<void> {
    // Cancel any pending availability check so it cannot overwrite the generated code state
    if (this.#codeCheckDebounce) {
      clearTimeout(this.#codeCheckDebounce);
      this.#codeCheckDebounce = undefined;
    }
    this.#codeCheckRequestId++;

    this._isGeneratingCode = true;
    const { data, error } = await MerchelloApi.generateDiscountCode(this._discountCodeLength);
    if (!this.isConnected) return;
    this._isGeneratingCode = false;

    if (!error && data) {
      this._handleInputChange("code", data.code);
      this._codeAvailable = true;
    }
  }

  private _handleTargetRulesChange(e: CustomEvent<{ rules: DiscountTargetRuleDto[] }>): void {
    this._targetRules = e.detail.rules;
    if (this._discount) {
      this._isDirty = true;
      this.#workspaceContext?.updateDiscount({
        ...this._discount,
        targetRules: e.detail.rules,
      });
    }
  }

  private _handleEligibilityRulesChange(e: CustomEvent<{ rules: DiscountEligibilityRuleDto[] }>): void {
    this._eligibilityRules = e.detail.rules;
    if (this._discount) {
      this._isDirty = true;
      this.#workspaceContext?.updateDiscount({
        ...this._discount,
        eligibilityRules: e.detail.rules,
      });
    }
  }

  private _handleAdvancedChange(e: CustomEvent<DiscountAdvancedPatch>): void {
    if (!this._discount) return;
    this._isDirty = true;
    const updated = { ...this._discount, ...e.detail };
    this._discount = updated;
    this.#workspaceContext?.updateDiscount(updated);
  }

  /**
   * UX validation only - checks for required fields to provide immediate feedback.
   * Business rule validation (value ranges, percentages) is handled by backend.
   */
  private _validate(): boolean {
    this._validationErrors.clear();

    if (!this._discount?.name?.trim()) {
      this._validationErrors.set("name", "Name is required");
    }

    if (
      this._discount?.method === DiscountMethod.Code &&
      !this._discount.isBulkCodePool &&
      !this._discount.code?.trim()
    ) {
      this._validationErrors.set("code", "Code is required for code-based discounts");
    }

    const hasDynamicValues =
      (this._discount?.tiers?.length ?? 0) > 0 ||
      Object.keys(this._discount?.currencyValues ?? {}).length > 0;
    if (
      this._discount &&
      !hasDynamicValues &&
      this._discount.category !== DiscountCategory.FreeShipping &&
      this._discount.category !== DiscountCategory.BuyXGetY &&
      this._discount.valueType !== DiscountValueType.Free
    ) {
      if (!Number.isFinite(this._discount.value) || this._discount.value <= 0) {
        this._validationErrors.set("value", "Value must be greater than 0");
      } else if (this._discount.valueType === DiscountValueType.Percentage && this._discount.value > 100) {
        this._validationErrors.set("value", "Percentage cannot exceed 100%");
      }
    }

    if (this._discount?.category === DiscountCategory.BuyXGetY) {
      const cfg = this._getBuyXGetYConfig();
      if (!Number.isFinite(cfg.buyTriggerValue) || cfg.buyTriggerValue <= 0) {
        this._validationErrors.set("buyXGetYConfig", "Customer buys value must be greater than 0");
      } else if (!Number.isFinite(cfg.getQuantity) || cfg.getQuantity < 1) {
        this._validationErrors.set("buyXGetYConfig", "Customer gets quantity must be at least 1");
      } else if (cfg.getValueType !== DiscountValueType.Free && (!Number.isFinite(cfg.getValue) || cfg.getValue <= 0)) {
        this._validationErrors.set("buyXGetYConfig", "Reward discount value must be greater than 0");
      } else if (cfg.getValueType === DiscountValueType.Percentage && cfg.getValue > 100) {
        this._validationErrors.set("buyXGetYConfig", "Reward percentage cannot exceed 100%");
      } else if (cfg.buyTargetType !== DiscountTargetType.AllProducts && !(cfg.buyTargetIds?.length)) {
        this._validationErrors.set("buyXGetYConfig", "Select at least one target for Customer Buys");
      } else if (cfg.getTargetType !== DiscountTargetType.AllProducts && !(cfg.getTargetIds?.length)) {
        this._validationErrors.set("buyXGetYConfig", "Select at least one target for Customer Gets");
      }
    }

    if (this._discount?.category === DiscountCategory.FreeShipping) {
      const cfg = this._getFreeShippingConfig();
      if (
        cfg.countryScope !== FreeShippingCountryScope.AllCountries &&
        !(cfg.countryCodes?.length)
      ) {
        this._validationErrors.set("freeShippingConfig", "Select at least one country");
      } else if (
        cfg.excludeRatesOverAmount &&
        (cfg.excludeRatesOverValue === null || cfg.excludeRatesOverValue === undefined || cfg.excludeRatesOverValue < 0)
      ) {
        this._validationErrors.set("freeShippingConfig", "Enter a valid maximum shipping rate amount");
      }
    }

    if (
      this._discount?.requirementType !== DiscountRequirementType.None &&
      (this._discount?.requirementValue === null ||
        this._discount?.requirementValue === undefined ||
        this._discount.requirementValue <= 0)
    ) {
      this._validationErrors.set("requirementValue", "Minimum requirement value must be greater than 0");
    }

    if (this._discount?.startsAt && this._discount?.endsAt) {
      const startDate = new Date(normalizeUtcIsoString(this._discount.startsAt));
      const endDate = new Date(normalizeUtcIsoString(this._discount.endsAt));
      if (!Number.isNaN(startDate.getTime()) && !Number.isNaN(endDate.getTime()) && endDate <= startDate) {
        this._validationErrors.set("endsAt", "End date must be after start date");
      }
    }

    this.requestUpdate();

    if (this._validationErrors.size > 0) {
      if (
        this._validationErrors.has("name") ||
        this._validationErrors.has("code") ||
        this._validationErrors.has("value") ||
        this._validationErrors.has("buyXGetYConfig") ||
        this._validationErrors.has("freeShippingConfig")
      ) {
        this._navigateToTab("details");
      } else if (this._validationErrors.has("requirementValue")) {
        this._navigateToTab("requirements");
      } else if (this._validationErrors.has("endsAt")) {
        this._navigateToTab("schedule");
      }
      return false;
    }

    return true;
  }

  private _buildBuyXGetYPayload(): CreateDiscountDto["buyXGetYConfig"] {
    if (this._discount?.category !== DiscountCategory.BuyXGetY) return null;
    const cfg = this._getBuyXGetYConfig();
    return {
      buyTriggerType: cfg.buyTriggerType,
      buyTriggerValue: cfg.buyTriggerValue,
      buyTargetType: cfg.buyTargetType,
      buyTargetIds: cfg.buyTargetType === DiscountTargetType.AllProducts ? null : (cfg.buyTargetIds ?? []),
      getQuantity: cfg.getQuantity,
      getTargetType: cfg.getTargetType,
      getTargetIds: cfg.getTargetType === DiscountTargetType.AllProducts ? null : (cfg.getTargetIds ?? []),
      getValueType: cfg.getValueType,
      getValue: cfg.getValueType === DiscountValueType.Free ? 0 : cfg.getValue,
      selectionMethod: cfg.selectionMethod,
    };
  }

  private _buildFreeShippingPayload(): CreateDiscountDto["freeShippingConfig"] {
    if (this._discount?.category !== DiscountCategory.FreeShipping) return null;
    const cfg = this._getFreeShippingConfig();
    return {
      countryScope: cfg.countryScope,
      countryCodes: cfg.countryScope === FreeShippingCountryScope.AllCountries ? null : (cfg.countryCodes ?? []),
      excludeRatesOverAmount: cfg.excludeRatesOverAmount,
      excludeRatesOverValue: cfg.excludeRatesOverAmount ? (cfg.excludeRatesOverValue ?? 0) : null,
      allowedShippingOptionIds: cfg.allowedShippingOptionIds?.length ? cfg.allowedShippingOptionIds : null,
    };
  }

  private async _handleSave(): Promise<string | null> {
    if (this._isSaving) return null;

    if (!this._discount || !this._validate()) {
      const firstError = Array.from(this._validationErrors.values())[0] ?? "Please fix the errors before saving";
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation failed", message: firstError },
      });
      return firstError;
    }

    this.#workspaceContext?.setIsSaving(true);

    const buyXGetYConfig = this._buildBuyXGetYPayload();
    const freeShippingConfig = this._buildFreeShippingPayload();
    const effectiveValueType =
      this._discount.category === DiscountCategory.FreeShipping
        ? DiscountValueType.Free
        : this._discount.category === DiscountCategory.BuyXGetY
          ? (buyXGetYConfig?.getValueType ?? DiscountValueType.Free)
          : this._discount.valueType;
    const effectiveValue =
      this._discount.category === DiscountCategory.FreeShipping
        ? 0
        : this._discount.category === DiscountCategory.BuyXGetY
          ? (buyXGetYConfig?.getValue ?? 0)
          : this._discount.valueType === DiscountValueType.Free
            ? 0
            : this._discount.value;

    if (this._isNew) {
      const createDto: CreateDiscountDto = {
        name: this._discount.name,
        description: this._discount.description,
        showInFeed: this._discount.showInFeed,
        feedPromotionName: this._discount.feedPromotionName,
        category: this._discount.category,
        method: this._discount.method,
        code: this._discount.code,
        valueType: effectiveValueType,
        value: effectiveValue,
        startsAt: this._discount.startsAt,
        endsAt: this._discount.endsAt,
        timezone: this._discount.timezone,
        totalUsageLimit: this._discount.totalUsageLimit,
        perCustomerUsageLimit: this._discount.perCustomerUsageLimit,
        perOrderUsageLimit: this._discount.perOrderUsageLimit,
        requirementType: this._discount.requirementType,
        requirementValue: this._discount.requirementType === DiscountRequirementType.None ? null : this._discount.requirementValue,
        canCombineWithProductDiscounts: this._discount.canCombineWithProductDiscounts,
        canCombineWithOrderDiscounts: this._discount.canCombineWithOrderDiscounts,
        canCombineWithShippingDiscounts: this._discount.canCombineWithShippingDiscounts,
        applyAfterTax: this._discount.category === DiscountCategory.FreeShipping ? false : this._discount.applyAfterTax,
        priority: this._discount.priority,
        targetRules: this._targetRules.map((r) => ({
          targetType: r.targetType,
          targetIds: r.targetIds,
          isExclusion: r.isExclusion,
        })),
        eligibilityRules: this._eligibilityRules.map((r) => ({
          eligibilityType: r.eligibilityType,
          eligibilityIds: r.eligibilityIds,
        })),
        buyXGetYConfig,
        freeShippingConfig,
        ruleTree: this._discount.ruleTree ?? null,
        currencyValues: this._discount.currencyValues ?? null,
        tiers: this._discount.tiers ?? null,
        isBulkCodePool: Boolean(this._discount.isBulkCodePool),
        rewardType: this._discount.rewardType,
      };

      const { data, error } = await MerchelloApi.createDiscount(createDto);
      if (!this.isConnected) return null;
      this.#workspaceContext?.setIsSaving(false);

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Failed to create discount", message: error.message },
        });
        return error.message;
      }

      if (data) {
        this._isDirty = false;
        this.#workspaceContext?.updateDiscount(data);
        this._isNew = false;
        this.#notificationContext?.peek("positive", {
          data: { headline: "Discount created", message: `${data.name} has been created` },
        });
        replaceToDiscountDetail(data.id);
      }
      return null;
    } else {
      const updateDto: UpdateDiscountDto = {
        id: this._discount.id,
        name: this._discount.name,
        description: this._discount.description,
        showInFeed: this._discount.showInFeed,
        feedPromotionName: this._discount.feedPromotionName,
        category: this._discount.category,
        method: this._discount.method,
        code: this._discount.code,
        valueType: effectiveValueType,
        value: effectiveValue,
        startsAt: this._discount.startsAt,
        endsAt: this._discount.endsAt,
        clearEndsAt: !this._discount.endsAt,
        timezone: this._discount.timezone,
        totalUsageLimit: this._discount.totalUsageLimit,
        clearTotalUsageLimit: this._discount.totalUsageLimit === null || this._discount.totalUsageLimit === undefined,
        perCustomerUsageLimit: this._discount.perCustomerUsageLimit,
        clearPerCustomerUsageLimit:
          this._discount.perCustomerUsageLimit === null || this._discount.perCustomerUsageLimit === undefined,
        perOrderUsageLimit: this._discount.perOrderUsageLimit,
        clearPerOrderUsageLimit:
          this._discount.perOrderUsageLimit === null || this._discount.perOrderUsageLimit === undefined,
        requirementType: this._discount.requirementType,
        requirementValue: this._discount.requirementType === DiscountRequirementType.None ? null : this._discount.requirementValue,
        canCombineWithProductDiscounts: this._discount.canCombineWithProductDiscounts,
        canCombineWithOrderDiscounts: this._discount.canCombineWithOrderDiscounts,
        canCombineWithShippingDiscounts: this._discount.canCombineWithShippingDiscounts,
        applyAfterTax: this._discount.category === DiscountCategory.FreeShipping ? false : this._discount.applyAfterTax,
        priority: this._discount.priority,
        targetRules: this._targetRules.map((r) => ({
          targetType: r.targetType,
          targetIds: r.targetIds,
          isExclusion: r.isExclusion,
        })),
        eligibilityRules: this._eligibilityRules.map((r) => ({
          eligibilityType: r.eligibilityType,
          eligibilityIds: r.eligibilityIds,
        })),
        buyXGetYConfig,
        freeShippingConfig,
        ruleTree: this._discount.ruleTree ?? null,
        clearRuleTree: !this._discount.ruleTree,
        currencyValues: this._discount.currencyValues ?? null,
        clearCurrencyValues: !this._discount.currencyValues || Object.keys(this._discount.currencyValues).length === 0,
        tiers: this._discount.tiers ?? null,
        clearTiers: !this._discount.tiers || this._discount.tiers.length === 0,
        isBulkCodePool: Boolean(this._discount.isBulkCodePool),
        rewardType: this._discount.rewardType,
      };

      const { data, error } = await MerchelloApi.updateDiscount(this._discount.id, updateDto);
      if (!this.isConnected) return null;
      this.#workspaceContext?.setIsSaving(false);

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Failed to update discount", message: error.message },
        });
        return error.message;
      }

      if (data) {
        this._isDirty = false;
        this.#workspaceContext?.updateDiscount(data);
        this.#notificationContext?.peek("positive", {
          data: { headline: "Discount saved", message: `${data.name} has been updated` },
        });
      }
      return null;
    }
  }

  private async _handleBackClick(e: Event): Promise<void> {
    if (!this._isDirty) return;
    e.preventDefault();
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Unsaved changes",
        content: "You have unsaved changes. Discard them and return to the discounts list?",
        confirmLabel: "Discard changes",
        color: "danger",
      },
    });
    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.isConnected) return;
    this._isDirty = false;
    navigateToDiscountsList();
  }

  private async _handleDelete(): Promise<void> {
    if (!this._discount?.id) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Delete Discount",
        content: `Delete "${this._discount.name}". This action cannot be undone.`,
        confirmLabel: "Delete",
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.isConnected) return;

    const { error } = await MerchelloApi.deleteDiscount(this._discount.id);
    if (!this.isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to delete discount", message: error.message },
      });
      return;
    }

    this._isDirty = false;
    this.#notificationContext?.peek("positive", {
      data: { headline: "Discount deleted", message: `${this._discount.name} has been deleted` },
    });
    navigateToDiscountsList();
  }

  private async _handleActivate(): Promise<void> {
    if (!this._discount?.id || this._isTogglingStatus) return;

    this._isTogglingStatus = true;
    const { data, error } = await MerchelloApi.activateDiscount(this._discount.id);
    if (!this.isConnected) return;
    this._isTogglingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to activate discount", message: error.message },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateDiscount(data);
      const statusMessage =
        data.status === DiscountStatus.Scheduled
          ? `${data.name} is scheduled and will activate automatically on its start date`
          : data.status === DiscountStatus.Expired
            ? `${data.name} has already expired. Extend its end date to activate it.`
            : `${data.name} is now active`;
      this.#notificationContext?.peek(data.status === DiscountStatus.Expired ? "warning" : "positive", {
        data: { headline: data.status === DiscountStatus.Scheduled ? "Discount scheduled" : "Discount status updated", message: statusMessage },
      });
    }
  }

  private async _handleDeactivate(): Promise<void> {
    if (!this._discount?.id || this._isTogglingStatus) return;

    this._isTogglingStatus = true;
    const { data, error } = await MerchelloApi.deactivateDiscount(this._discount.id);
    if (!this.isConnected) return;
    this._isTogglingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to deactivate discount", message: error.message },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateDiscount(data);
      this.#notificationContext?.peek("positive", {
        data: { headline: "Discount deactivated", message: `${data.name} has been disabled` },
      });
    }
  }

  private _getBuyXGetYTargetTypeOptions(currentValue: DiscountTargetType): Array<{ name: string; value: string; selected: boolean }> {
    const simpleMode = isSimpleMode();
    const allOptions = [
      { value: DiscountTargetType.AllProducts, label: "All products" },
      { value: DiscountTargetType.SpecificProducts, label: "Specific products" },
      { value: DiscountTargetType.Collections, label: "Specific collections" },
      { value: DiscountTargetType.ProductFilters, label: "Product filters" },
      { value: DiscountTargetType.ProductTypes, label: "Product types" },
      { value: DiscountTargetType.Suppliers, label: "Suppliers" },
      { value: DiscountTargetType.Warehouses, label: "Warehouses" },
    ];
    return allOptions
      .filter(
        (opt) =>
          !simpleMode ||
          opt.value === currentValue ||
          (opt.value !== DiscountTargetType.Suppliers && opt.value !== DiscountTargetType.Warehouses),
      )
      .map((opt) => ({ name: opt.label, value: opt.value, selected: opt.value === currentValue }));
  }

  private _renderBuyXGetYBox(): unknown {
    const cfg = this._getBuyXGetYConfig();
    const buyIds = cfg.buyTargetIds ?? [];
    const getIds = cfg.getTargetIds ?? [];

    return html`
      <uui-box headline="Buy X Get Y Configuration">
        ${this._validationErrors.has("buyXGetYConfig")
          ? html`<div class="error-message" role="alert">${this._validationErrors.get("buyXGetYConfig")}</div>`
          : nothing}
        <div class="form-grid">
          <h4 class="subsection-heading">Customer buys</h4>
          <umb-property-layout label="Condition">
            <uui-select
              slot="editor"
              label="Customer buys condition"
              .options=${[
                { name: "Minimum quantity of items", value: BuyXTriggerType.MinimumQuantity, selected: cfg.buyTriggerType === BuyXTriggerType.MinimumQuantity },
                { name: "Minimum purchase amount", value: BuyXTriggerType.MinimumPurchaseAmount, selected: cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount },
              ]}
              @change=${(e: Event) =>
                this._updateBuyXGetYConfig({
                  buyTriggerType: (e.target as HTMLSelectElement).value as BuyXTriggerType,
                })}
            ></uui-select>
          </umb-property-layout>

          <umb-property-layout
            label=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount ? `Amount (${this._currencyCode})` : "Quantity"}
            ?mandatory=${true}>
            <uui-input
              slot="editor"
              label=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount ? "Minimum purchase amount" : "Minimum quantity"}
              type="number"
              min=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount ? "0.01" : "1"}
              step=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount ? getCurrencyStep(this._currencyCode) : "1"}
              .value=${String(cfg.buyTriggerValue ?? "")}
              @input=${(e: Event) => {
                const raw = (e.target as HTMLInputElement).value;
                const parsed = Number(raw);
                this._updateBuyXGetYConfig({ buyTriggerValue: Number.isFinite(parsed) ? parsed : 0 });
              }}
            >
              ${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount
                ? html`<span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>`
                : nothing}
            </uui-input>
          </umb-property-layout>

          <umb-property-layout label="Applies to">
            <div slot="editor" class="bogo-target-picker">
              <uui-select
                label="Customer buys target"
                .options=${this._getBuyXGetYTargetTypeOptions(cfg.buyTargetType)}
                @change=${(e: Event) => {
                  const targetType = (e.target as HTMLSelectElement).value as DiscountTargetType;
                  this._updateBuyXGetYConfig({
                    buyTargetType: targetType,
                    buyTargetIds: targetType === DiscountTargetType.AllProducts ? null : [],
                    buyTargetNames: targetType === DiscountTargetType.AllProducts ? null : [],
                  });
                }}
              ></uui-select>
              ${cfg.buyTargetType !== DiscountTargetType.AllProducts
                ? html`
                    <uui-button look="secondary" label="Select qualifying items" @click=${() => this._openBuyXGetYTargetPicker("buy")}>
                      <uui-icon name="icon-search"></uui-icon>
                      Select items
                    </uui-button>
                    ${buyIds.length > 0
                      ? html`
                          <uui-ref-list>
                            ${buyIds.map((id, idx) => {
                              const name = cfg.buyTargetNames?.[idx] ?? id;
                              return html`
                                <uui-ref-node name=${name}>
                                  <uui-action-bar slot="actions">
                                    <uui-button label="Remove ${name}" @click=${() => this._removeBuyXGetYTarget("buy", id)}>Remove</uui-button>
                                  </uui-action-bar>
                                </uui-ref-node>
                              `;
                            })}
                          </uui-ref-list>
                        `
                      : html`<small>No items selected</small>`}
                  `
                : nothing}
            </div>
          </umb-property-layout>

          <hr class="section-divider" />
          <h4 class="subsection-heading">Customer gets</h4>

          <umb-property-layout label="Quantity" ?mandatory=${true}>
            <uui-input
              slot="editor"
              label="Customer gets quantity"
              type="number"
              min="1"
              step="1"
              .value=${String(cfg.getQuantity ?? 1)}
              @input=${(e: Event) => {
                const parsed = parseInt((e.target as HTMLInputElement).value, 10);
                this._updateBuyXGetYConfig({ getQuantity: Number.isFinite(parsed) ? parsed : 1 });
              }}
            ></uui-input>
          </umb-property-layout>

          <umb-property-layout label="Applies to">
            <div slot="editor" class="bogo-target-picker">
              <uui-select
                label="Customer gets target"
                .options=${this._getBuyXGetYTargetTypeOptions(cfg.getTargetType)}
                @change=${(e: Event) => {
                  const targetType = (e.target as HTMLSelectElement).value as DiscountTargetType;
                  this._updateBuyXGetYConfig({
                    getTargetType: targetType,
                    getTargetIds: targetType === DiscountTargetType.AllProducts ? null : [],
                    getTargetNames: targetType === DiscountTargetType.AllProducts ? null : [],
                  });
                }}
              ></uui-select>
              ${cfg.getTargetType !== DiscountTargetType.AllProducts
                ? html`
                    <uui-button look="secondary" label="Select reward items" @click=${() => this._openBuyXGetYTargetPicker("get")}>
                      <uui-icon name="icon-search"></uui-icon>
                      Select items
                    </uui-button>
                    ${getIds.length > 0
                      ? html`
                          <uui-ref-list>
                            ${getIds.map((id, idx) => {
                              const name = cfg.getTargetNames?.[idx] ?? id;
                              return html`
                                <uui-ref-node name=${name}>
                                  <uui-action-bar slot="actions">
                                    <uui-button label="Remove ${name}" @click=${() => this._removeBuyXGetYTarget("get", id)}>Remove</uui-button>
                                  </uui-action-bar>
                                </uui-ref-node>
                              `;
                            })}
                          </uui-ref-list>
                        `
                      : html`<small>No items selected</small>`}
                  `
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout label="At a discounted value">
            <uui-select
              slot="editor"
              label="Reward discount type"
              .options=${[
                { name: "Free", value: DiscountValueType.Free, selected: cfg.getValueType === DiscountValueType.Free },
                { name: "Percentage off", value: DiscountValueType.Percentage, selected: cfg.getValueType === DiscountValueType.Percentage },
                { name: "Fixed amount off", value: DiscountValueType.FixedAmount, selected: cfg.getValueType === DiscountValueType.FixedAmount },
              ]}
              @change=${(e: Event) => {
                const valueType = (e.target as HTMLSelectElement).value as DiscountValueType;
                this._updateBuyXGetYConfig({
                  getValueType: valueType,
                  ...(valueType === DiscountValueType.Free ? { getValue: 0 } : {}),
                });
              }}
            ></uui-select>
          </umb-property-layout>

          ${cfg.getValueType !== DiscountValueType.Free
            ? html`
                <umb-property-layout
                  label=${cfg.getValueType === DiscountValueType.Percentage ? "Percentage (%)" : `Amount (${this._currencyCode})`}
                  ?mandatory=${true}>
                  <uui-input
                    slot="editor"
                    label="Reward discount value"
                    type="number"
                    min="0"
                    max=${cfg.getValueType === DiscountValueType.Percentage ? "100" : ""}
                    step=${cfg.getValueType === DiscountValueType.Percentage ? "0.01" : getCurrencyStep(this._currencyCode)}
                    .value=${String(cfg.getValue ?? "")}
                    @input=${(e: Event) => {
                      const parsed = Number((e.target as HTMLInputElement).value);
                      this._updateBuyXGetYConfig({ getValue: Number.isFinite(parsed) ? parsed : 0 });
                    }}
                  >
                    ${cfg.getValueType === DiscountValueType.FixedAmount
                      ? html`<span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>`
                      : nothing}
                  </uui-input>
                </umb-property-layout>
              `
            : nothing}

          <umb-property-layout label="Item selection method" description="Which eligible items receive the discount when multiple items qualify">
            <uui-select
              slot="editor"
              label="Selection method"
              .options=${[
                { name: "Cheapest eligible items", value: BuyXGetYSelectionMethod.Cheapest, selected: cfg.selectionMethod === BuyXGetYSelectionMethod.Cheapest },
                { name: "Most expensive eligible items", value: BuyXGetYSelectionMethod.MostExpensive, selected: cfg.selectionMethod === BuyXGetYSelectionMethod.MostExpensive },
              ]}
              @change=${(e: Event) =>
                this._updateBuyXGetYConfig({
                  selectionMethod: (e.target as HTMLSelectElement).value as BuyXGetYSelectionMethod,
                })}
            ></uui-select>
          </umb-property-layout>
        </div>
      </uui-box>
    `;
  }

  private _renderFreeShippingBox(): unknown {
    const cfg = this._getFreeShippingConfig();
    const selectedCodes = cfg.countryCodes ?? [];
    const availableCountries = this._countries.filter((c) => !selectedCodes.includes(c.code));
    const allowedOptionIds = cfg.allowedShippingOptionIds ?? [];

    return html`
      <uui-box headline="Free Shipping Configuration">
        ${this._validationErrors.has("freeShippingConfig")
          ? html`<div class="error-message" role="alert">${this._validationErrors.get("freeShippingConfig")}</div>`
          : nothing}
        <div class="form-grid">
          <umb-property-layout label="Countries">
            <uui-select
              slot="editor"
              label="Country scope"
              .options=${[
                { name: "All countries", value: FreeShippingCountryScope.AllCountries, selected: cfg.countryScope === FreeShippingCountryScope.AllCountries },
                { name: "Selected countries only", value: FreeShippingCountryScope.SelectedCountries, selected: cfg.countryScope === FreeShippingCountryScope.SelectedCountries },
                { name: "All countries except selected", value: FreeShippingCountryScope.ExcludedCountries, selected: cfg.countryScope === FreeShippingCountryScope.ExcludedCountries },
              ]}
              @change=${(e: Event) => {
                const scope = (e.target as HTMLSelectElement).value as FreeShippingCountryScope;
                this._updateFreeShippingConfig({
                  countryScope: scope,
                  countryCodes: scope === FreeShippingCountryScope.AllCountries ? null : (cfg.countryCodes ?? []),
                });
              }}
            ></uui-select>
          </umb-property-layout>

          ${cfg.countryScope !== FreeShippingCountryScope.AllCountries
            ? html`
                <umb-property-layout
                  label=${cfg.countryScope === FreeShippingCountryScope.SelectedCountries ? "Included Countries" : "Excluded Countries"}
                  ?mandatory=${true}>
                  <div slot="editor" class="country-picker">
                    <div class="code-input-row">
                      <uui-select
                        label="Add country"
                        .options=${[
                          { name: "Select a country...", value: "", selected: this._selectedCountryToAdd === "" },
                          ...availableCountries.map((c) => ({
                            name: `${c.name} (${c.code})`,
                            value: c.code,
                            selected: c.code === this._selectedCountryToAdd,
                          })),
                        ]}
                        @change=${(e: Event) => {
                          this._selectedCountryToAdd = (e.target as HTMLSelectElement).value;
                        }}
                      ></uui-select>
                      <uui-button
                        look="secondary"
                        label="Add country"
                        ?disabled=${!this._selectedCountryToAdd}
                        @click=${() => {
                          if (!this._selectedCountryToAdd || selectedCodes.includes(this._selectedCountryToAdd)) return;
                          this._updateFreeShippingConfig({
                            countryCodes: [...selectedCodes, this._selectedCountryToAdd],
                          });
                          this._selectedCountryToAdd = "";
                        }}>
                        Add
                      </uui-button>
                    </div>
                    ${selectedCodes.length > 0
                      ? html`
                          <div class="country-chips">
                            ${selectedCodes.map((code) => {
                              const countryName = this._countries.find((c) => c.code === code)?.name ?? code;
                              return html`
                                <span class="country-chip">
                                  ${countryName} (${code})
                                  <uui-button
                                    compact
                                    look="default"
                                    label="Remove ${countryName}"
                                    @click=${() =>
                                      this._updateFreeShippingConfig({
                                        countryCodes: selectedCodes.filter((c) => c !== code),
                                      })}>
                                    <uui-icon name="icon-wrong"></uui-icon>
                                  </uui-button>
                                </span>
                              `;
                            })}
                          </div>
                        `
                      : html`<small>No countries selected</small>`}
                  </div>
                </umb-property-layout>
              `
            : nothing}

          <umb-property-layout label="Exclude shipping rates over a certain amount">
            <uui-toggle
              slot="editor"
              label="Exclude shipping rates over a certain amount"
              .checked=${cfg.excludeRatesOverAmount}
              @change=${(e: Event) =>
                this._updateFreeShippingConfig({
                  excludeRatesOverAmount: (e.target as HTMLInputElement).checked,
                })}>
              <uui-visually-hidden>Exclude shipping rates over a certain amount</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          ${cfg.excludeRatesOverAmount
            ? html`
                <umb-property-layout label="Maximum shipping rate (${this._currencyCode})" ?mandatory=${true}>
                  <uui-input
                    slot="editor"
                    label="Maximum shipping rate"
                    type="number"
                    min="0"
                    step=${getCurrencyStep(this._currencyCode)}
                    .value=${String(cfg.excludeRatesOverValue ?? "")}
                    @input=${(e: Event) => {
                      const raw = (e.target as HTMLInputElement).value;
                      const parsed = raw.trim() === "" ? null : Number(raw);
                      this._updateFreeShippingConfig({
                        excludeRatesOverValue: parsed !== null && Number.isFinite(parsed) ? parsed : null,
                      });
                    }}
                  >
                    <span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>
                  </uui-input>
                </umb-property-layout>
              `
            : nothing}

          ${this._shippingOptions.length > 0
            ? html`
                <umb-property-layout
                  label="Eligible shipping options"
                  description="Leave all unchecked to allow free shipping on all flat-rate and live carrier options.">
                  <div slot="editor" class="checkbox-group">
                    ${this._shippingOptions.map(
                      (opt) => html`
                        <uui-checkbox
                          label=${opt.name ?? opt.id}
                          .checked=${allowedOptionIds.includes(opt.id)}
                          @change=${(e: Event) => {
                            const checked = (e.target as HTMLInputElement).checked;
                            const next = checked
                              ? [...new Set([...allowedOptionIds, opt.id])]
                              : allowedOptionIds.filter((id) => id !== opt.id);
                            this._updateFreeShippingConfig({
                              allowedShippingOptionIds: next.length > 0 ? next : null,
                            });
                          }}>
                          ${opt.name ?? opt.id}${opt.warehouseName ? ` (${opt.warehouseName})` : ""}
                        </uui-checkbox>
                      `,
                    )}
                  </div>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderDetailsTab(): unknown {
    const category = this._discount?.category;
    const isBuyXGetY = category === DiscountCategory.BuyXGetY;
    const isFreeShipping = category === DiscountCategory.FreeShipping;

    return html`
      <uui-box headline="Basic Information">
        <div class="form-grid">
          <umb-property-layout
            label="Name"
            ?mandatory=${true}
            ?invalid=${this._validationErrors.has("name")}>
            <div slot="editor">
              <uui-input
                label="Discount name"
                maxlength="300"
                .value=${this._discount?.name ?? ""}
                @input=${(e: Event) => this._handleInputChange("name", (e.target as HTMLInputElement).value)}
                placeholder="e.g., Summer Sale 20% Off"
                ?invalid=${this._validationErrors.has("name")}
              ></uui-input>
              ${this._validationErrors.has("name")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("name")}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label="Description"
            description="Internal description for this discount">
            <uui-textarea
              slot="editor"
              label="Description"
              maxlength="1000"
              .value=${this._discount?.description ?? ""}
              @input=${(e: Event) => this._handleInputChange("description", (e.target as HTMLTextAreaElement).value)}
              placeholder="Internal description for this discount"
            ></uui-textarea>
          </umb-property-layout>
        </div>
      </uui-box>

      <uui-box headline="Discount Method">
        <div class="form-grid">
          <umb-property-layout
            label="Method"
            description=${this._isNew ? "" : "Discount method cannot be changed after creation"}>
            <uui-select
              slot="editor"
              label="Method"
              ?disabled=${!this._isNew}
              .options=${this._getMethodOptions()}
              @change=${(e: Event) =>
                this._handleInputChange("method", (e.target as HTMLSelectElement).value as DiscountMethod)}
            ></uui-select>
          </umb-property-layout>

          ${this._discount?.method === DiscountMethod.Code
            ? html`
                <umb-property-layout
                  label="Discount Code"
                  ?mandatory=${true}
                  ?invalid=${this._validationErrors.has("code") || this._codeAvailable === false}>
                  <div slot="editor">
                    <div class="code-input-row">
                      <uui-input
                        label="Discount code"
                        maxlength="50"
                        .value=${this._discount?.code ?? ""}
                        @input=${this._handleCodeInput}
                        placeholder="e.g., SUMMER-20"
                        ?invalid=${this._validationErrors.has("code") || this._codeAvailable === false}
                      ></uui-input>
                      <uui-button
                        look="secondary"
                        label=${this._isGeneratingCode ? "Generating code" : "Generate code"}
                        @click=${this._handleGenerateCode}
                        ?disabled=${this._isGeneratingCode}
                      >
                        ${this._isGeneratingCode ? "Generating..." : "Generate"}
                      </uui-button>
                    </div>
                    ${this._validationErrors.has("code")
                      ? html`<div class="error-message" role="alert">${this._validationErrors.get("code")}</div>`
                      : this._codeAvailable === false
                        ? html`<div class="error-message" role="alert">This code is already in use</div>`
                        : this._codeAvailable === true
                          ? html`<div class="success-message">Code is available</div>`
                          : nothing}
                  </div>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>

      ${isBuyXGetY
        ? this._renderBuyXGetYBox()
        : isFreeShipping
          ? this._renderFreeShippingBox()
          : html`
              <uui-box headline="Discount Value">
                <div class="form-grid">
                  <umb-property-layout label="Value Type">
                    <uui-select
                      slot="editor"
                      label="Value type"
                      .options=${this._getValueTypeOptions()}
                      @change=${(e: Event) =>
                        this._handleInputChange("valueType", (e.target as HTMLSelectElement).value as DiscountValueType)}
                    ></uui-select>
                  </umb-property-layout>

                  ${this._discount?.valueType !== DiscountValueType.Free
                    ? html`
                        <umb-property-layout
                          label=${this._discount?.valueType === DiscountValueType.Percentage ? "Percentage (%)" : `Amount (${this._currencyCode})`}
                          ?mandatory=${true}
                          ?invalid=${this._validationErrors.has("value")}>
                          <div slot="editor">
                            <uui-input
                              label=${this._discount?.valueType === DiscountValueType.Percentage ? "Discount percentage" : "Discount amount"}
                              type="number"
                              min="0"
                              max=${this._discount?.valueType === DiscountValueType.Percentage ? "100" : ""}
                              step=${this._discount?.valueType === DiscountValueType.Percentage ? "0.01" : getCurrencyStep(this._currencyCode)}
                              .value=${String(this._discount?.value ?? "")}
                              @input=${(e: Event) => {
                                const raw = (e.target as HTMLInputElement).value;
                                const parsed = raw.trim() === "" ? 0 : Number(raw);
                                this._handleInputChange("value", Number.isFinite(parsed) ? parsed : 0);
                              }}
                              ?invalid=${this._validationErrors.has("value")}
                            >
                              ${this._discount?.valueType === DiscountValueType.FixedAmount
                                ? html`<span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>`
                                : nothing}
                            </uui-input>
                            ${this._validationErrors.has("value")
                              ? html`<div class="error-message" role="alert">${this._validationErrors.get("value")}</div>`
                              : nothing}
                          </div>
                        </umb-property-layout>
                      `
                    : nothing}
                </div>
              </uui-box>
            `}

      ${!isBuyXGetY && !isFreeShipping
        ? html`
            <uui-box headline="Product Feed">
              <div class="form-grid">
                <umb-property-layout
                  label="Show in feed"
                  description="Include this discount as a promotion in product feeds (e.g. Google Merchant Center)">
                  <uui-toggle
                    slot="editor"
                    label="Show in feed"
                    .checked=${this._discount?.showInFeed ?? false}
                    @change=${(e: Event) =>
                      this._handleInputChange("showInFeed", (e.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>Show in feed</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                ${this._discount?.showInFeed
                  ? html`
                      <umb-property-layout
                        label="Feed promotion name"
                        description="Name shown in the feed. Leave empty to use the discount name.">
                        <uui-input
                          slot="editor"
                          label="Feed promotion name"
                          .value=${this._discount?.feedPromotionName ?? ""}
                          @input=${(e: Event) =>
                            this._handleInputChange("feedPromotionName", (e.target as HTMLInputElement).value)}
                          placeholder=${this._discount?.name ?? "Uses discount name"}
                        ></uui-input>
                      </umb-property-layout>
                    `
                  : nothing}
              </div>
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderRequirementsTab(): unknown {
    return html`
      <uui-box headline="Minimum Requirements">
        <div class="form-grid">
          <umb-property-layout label="Requirement Type">
            <uui-select
              slot="editor"
              label="Requirement type"
              .options=${this._getRequirementTypeOptions()}
              @change=${(e: Event) => {
                const reqType = (e.target as HTMLSelectElement).value as DiscountRequirementType;
                if (!this._discount) return;
                this._isDirty = true;
                this.#workspaceContext?.updateDiscount({
                  ...this._discount,
                  requirementType: reqType,
                  requirementValue: reqType === DiscountRequirementType.None ? null : this._discount.requirementValue,
                });
                this._validationErrors.delete("requirementValue");
                this.requestUpdate();
              }}
            ></uui-select>
          </umb-property-layout>

          ${this._discount?.requirementType !== DiscountRequirementType.None
            ? html`
                <umb-property-layout
                  label=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount
                    ? `Minimum Amount (${this._currencyCode})`
                    : "Minimum Quantity"}
                  ?mandatory=${true}
                  ?invalid=${this._validationErrors.has("requirementValue")}>
                  <div slot="editor">
                    <uui-input
                      label=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount ? "Minimum purchase amount" : "Minimum quantity"}
                      type="number"
                      min=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount ? "0.01" : "1"}
                      step=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount ? getCurrencyStep(this._currencyCode) : "1"}
                      .value=${String(this._discount?.requirementValue ?? "")}
                      @input=${(e: Event) => {
                        const raw = (e.target as HTMLInputElement).value;
                        const parsed = raw.trim() === "" ? null : Number(raw);
                        this._handleInputChange(
                          "requirementValue",
                          parsed !== null && Number.isFinite(parsed) ? parsed : null,
                        );
                      }}
                      ?invalid=${this._validationErrors.has("requirementValue")}
                    >
                      ${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount
                        ? html`<span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>`
                        : nothing}
                    </uui-input>
                    ${this._validationErrors.has("requirementValue")
                      ? html`<div class="error-message" role="alert">${this._validationErrors.get("requirementValue")}</div>`
                      : nothing}
                  </div>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>

      <uui-box headline="Usage Limits">
        <div class="form-grid">
          <umb-property-layout
            label="Total usage limit"
            description="Leave empty for unlimited uses">
            <uui-input
              slot="editor"
              label="Total usage limit"
              type="number"
              min="1"
              step="1"
              .value=${String(this._discount?.totalUsageLimit ?? "")}
              @input=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value.trim();
                const parsed = val === "" ? null : parseInt(val, 10);
                this._handleInputChange("totalUsageLimit", parsed !== null && Number.isFinite(parsed) ? parsed : null);
              }}
              placeholder="Unlimited"
            ></uui-input>
          </umb-property-layout>

          <umb-property-layout
            label="Per customer limit"
            description="Max uses per customer">
            <uui-input
              slot="editor"
              label="Per customer usage limit"
              type="number"
              min="1"
              step="1"
              .value=${String(this._discount?.perCustomerUsageLimit ?? "")}
              @input=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value.trim();
                const parsed = val === "" ? null : parseInt(val, 10);
                this._handleInputChange("perCustomerUsageLimit", parsed !== null && Number.isFinite(parsed) ? parsed : null);
              }}
              placeholder="Unlimited"
            ></uui-input>
          </umb-property-layout>

          ${this._discount?.category === DiscountCategory.BuyXGetY
            ? html`
                <umb-property-layout
                  label="Per order limit"
                  description="Max times per order (for Buy X Get Y)">
                  <uui-input
                    slot="editor"
                    label="Per order usage limit"
                    type="number"
                    min="1"
                    step="1"
                    .value=${String(this._discount?.perOrderUsageLimit ?? "")}
                    @input=${(e: Event) => {
                      const val = (e.target as HTMLInputElement).value.trim();
                      const parsed = val === "" ? null : parseInt(val, 10);
                      this._handleInputChange("perOrderUsageLimit", parsed !== null && Number.isFinite(parsed) ? parsed : null);
                    }}
                    placeholder="Unlimited"
                  ></uui-input>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderCombinationsTab(): unknown {
    return html`
      <uui-box headline="Discount Combinations">
        <p class="box-description">
          Choose which other discount types can be used together with this discount.
          Combination rules are symmetric: both discounts must allow combining with each other's type.
        </p>
        <div class="checkbox-group">
          <uui-checkbox
            label="Can combine with product discounts"
            .checked=${this._discount?.canCombineWithProductDiscounts ?? false}
            @change=${(e: Event) =>
              this._handleInputChange("canCombineWithProductDiscounts", (e.target as HTMLInputElement).checked)}
          >
            Can combine with product discounts
          </uui-checkbox>

          <uui-checkbox
            label="Can combine with order discounts"
            .checked=${this._discount?.canCombineWithOrderDiscounts ?? false}
            @change=${(e: Event) =>
              this._handleInputChange("canCombineWithOrderDiscounts", (e.target as HTMLInputElement).checked)}
          >
            Can combine with order discounts
          </uui-checkbox>

          <uui-checkbox
            label="Can combine with shipping discounts"
            .checked=${this._discount?.canCombineWithShippingDiscounts ?? false}
            @change=${(e: Event) =>
              this._handleInputChange("canCombineWithShippingDiscounts", (e.target as HTMLInputElement).checked)}
          >
            Can combine with shipping discounts
          </uui-checkbox>
        </div>
      </uui-box>

      ${this._discount?.category !== DiscountCategory.FreeShipping
        ? html`
            <uui-box headline="Tax Calculation">
              <p class="box-description">
                Choose how the discount is calculated in relation to tax.
              </p>
              <div class="checkbox-group">
                <uui-checkbox
                  label="Calculate discount on total including tax"
                  .checked=${this._discount?.applyAfterTax ?? false}
                  @change=${(e: Event) =>
                    this._handleInputChange("applyAfterTax", (e.target as HTMLInputElement).checked)}
                >
                  Calculate discount on total including tax
                </uui-checkbox>
                <small>
                  When enabled, customers see the discount as a percentage/amount off their total (including tax).
                  The system will correctly calculate the pre-tax adjustment for accounting purposes.
                </small>
              </div>
            </uui-box>
          `
        : nothing}

      <uui-box headline="Priority">
        <p class="box-description">
          Lower numbers have higher priority. When multiple discounts apply, higher priority discounts are calculated first.
        </p>
        <umb-property-layout label="Priority"
          description="When discounts cannot be combined (based on the settings above), only the discount with the lowest priority number will be applied.">
          <uui-input
            slot="editor"
            label="Priority"
            type="number"
            min="0"
            step="1"
            .value=${String(this._discount?.priority ?? 1000)}
            @input=${(e: Event) => {
              const raw = (e.target as HTMLInputElement).value.trim();
              const parsed = raw === "" ? 1000 : parseInt(raw, 10);
              this._handleInputChange("priority", Number.isFinite(parsed) ? parsed : 1000);
            }}
          ></uui-input>
        </umb-property-layout>
      </uui-box>
    `;
  }

  private _renderScheduleTab(): unknown {
    const formatDateForInput = (isoString: string | null | undefined): string => {
      if (!isoString) return "";
      const date = new Date(normalizeUtcIsoString(isoString));
      if (Number.isNaN(date.getTime())) return "";
      const year = date.getFullYear();
      const month = String(date.getMonth() + 1).padStart(2, "0");
      const day = String(date.getDate()).padStart(2, "0");
      const hours = String(date.getHours()).padStart(2, "0");
      const minutes = String(date.getMinutes()).padStart(2, "0");
      return `${year}-${month}-${day}T${hours}:${minutes}`;
    };

    return html`
      <uui-box headline="Active Dates">
        <div class="schedule-form">
          <umb-property-layout label="Start Date" ?mandatory=${true}>
            <input
              slot="editor"
              aria-label="Start date"
              type="datetime-local"
              .value=${formatDateForInput(this._discount?.startsAt)}
              @change=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value;
                if (!val) {
                  this._handleInputChange("startsAt", new Date().toISOString());
                  return;
                }
                const parsed = new Date(val);
                if (!Number.isNaN(parsed.getTime())) {
                  this._handleInputChange("startsAt", parsed.toISOString());
                }
              }}
            />
          </umb-property-layout>

          <umb-property-layout
            label="End Date"
            description="Leave empty for no end date"
            ?invalid=${this._validationErrors.has("endsAt")}>
            <div slot="editor">
              <input
                aria-label="End date"
                type="datetime-local"
                .value=${formatDateForInput(this._discount?.endsAt)}
                @change=${(e: Event) => {
                  const val = (e.target as HTMLInputElement).value;
                  if (!val) {
                    this._handleInputChange("endsAt", null);
                    return;
                  }
                  const parsed = new Date(val);
                  if (!Number.isNaN(parsed.getTime())) {
                    this._handleInputChange("endsAt", parsed.toISOString());
                  }
                }}
              />
              ${this._validationErrors.has("endsAt")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("endsAt")}</div>`
                : nothing}
            </div>
          </umb-property-layout>
        </div>
      </uui-box>
    `;
  }

  private _renderTargetsTab(): unknown {
    return html`
      <uui-box headline="Product Targeting">
        <merchello-target-rule-builder
          .rules=${this._targetRules}
          @rules-change=${this._handleTargetRulesChange}
        ></merchello-target-rule-builder>
      </uui-box>
    `;
  }

  private _renderEligibilityTab(): unknown {
    return html`
      <uui-box headline="Customer Eligibility">
        <merchello-eligibility-rule-builder
          .rules=${this._eligibilityRules}
          @rules-change=${this._handleEligibilityRulesChange}
        ></merchello-eligibility-rule-builder>
      </uui-box>
    `;
  }

  /**
   * Render the tabs with href-based routing
   */
  private _renderTabs(): unknown {
    const activeTab = this._getActiveTab();

    return html`
      <uui-tab-group slot="header">
        <uui-tab
          label="Details"
          href=${this._getTabHref("details")}
          ?active=${activeTab === "details"}>
          Details
        </uui-tab>
        ${this._showTargetsTab()
          ? html`
              <uui-tab
                label=${this._discount?.category === DiscountCategory.BuyXGetY ? "Exclusions" : "Applies To"}
                href=${this._getTabHref("targets")}
                ?active=${activeTab === "targets"}>
                ${this._discount?.category === DiscountCategory.BuyXGetY ? "Exclusions" : "Applies To"}
              </uui-tab>
            `
          : nothing}
        <uui-tab
          label="Requirements"
          href=${this._getTabHref("requirements")}
          ?active=${activeTab === "requirements"}>
          Requirements
        </uui-tab>
        <uui-tab
          label="Eligibility"
          href=${this._getTabHref("eligibility")}
          ?active=${activeTab === "eligibility"}>
          Eligibility
        </uui-tab>
        <uui-tab
          label="Combinations"
          href=${this._getTabHref("combinations")}
          ?active=${activeTab === "combinations"}>
          Combinations
        </uui-tab>
        <uui-tab
          label="Schedule"
          href=${this._getTabHref("schedule")}
          ?active=${activeTab === "schedule"}>
          Schedule
        </uui-tab>
        <uui-tab
          label="Advanced"
          href=${this._getTabHref("advanced")}
          ?active=${activeTab === "advanced"}>
          Advanced
        </uui-tab>
        ${!this._isNew
          ? html`
              <uui-tab
                label="Performance"
                href=${this._getTabHref("performance")}
                ?active=${activeTab === "performance"}>
                Performance
              </uui-tab>
            `
          : nothing}
      </uui-tab-group>
    `;
  }

  /**
   * Render the active tab content
   */
  private _renderActiveTabContent(): unknown {
    const activeTab = this._getActiveTab();

    return html`
      ${activeTab === "details" ? this._renderDetailsTab() : nothing}
      ${activeTab === "targets" ? this._renderTargetsTab() : nothing}
      ${activeTab === "requirements" ? this._renderRequirementsTab() : nothing}
      ${activeTab === "eligibility" ? this._renderEligibilityTab() : nothing}
      ${activeTab === "combinations" ? this._renderCombinationsTab() : nothing}
      ${activeTab === "schedule" ? this._renderScheduleTab() : nothing}
      ${activeTab === "advanced" && this._discount
        ? html`
            <merchello-discount-advanced-rules
              .discount=${this._discount}
              .isNew=${this._isNew}
              @advanced-change=${(e: CustomEvent<DiscountAdvancedPatch>) => this._handleAdvancedChange(e)}
            ></merchello-discount-advanced-rules>
          `
        : nothing}
      ${activeTab === "performance" && !this._isNew && this._discount?.id
        ? html`<merchello-discount-performance discountId=${this._discount.id}></merchello-discount-performance>`
        : nothing}
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout>
          <div class="loading"><uui-loader></uui-loader></div>
        </umb-body-layout>
      `;
    }

    if (this._loadError || !this._discount) {
      return html`
        <umb-body-layout headline="Discount">
          <uui-box headline="Could not load discount" class="load-error-box">
            <p class="error-message">${this._loadError ?? "The requested discount could not be found."}</p>
            <div class="load-error-actions">
              <uui-button look="secondary" label="Retry" @click=${() => this.#workspaceContext?.reload()}>
                Retry
              </uui-button>
              <uui-button look="primary" label="Back to Discounts" href=${getDiscountsListHref()}>
                Back to Discounts
              </uui-button>
            </div>
          </uui-box>
        </umb-body-layout>
      `;
    }

    const statusLabel = this._discount.statusLabel ?? "";
    const statusColor = this._discount.statusColor ?? "default";
    const canDeactivate =
      this._discount.status === DiscountStatus.Active ||
      this._discount.status === DiscountStatus.Scheduled;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <!-- Back button -->
        <uui-button
          slot="header"
          compact
          href=${getDiscountsListHref()}
          label="Back to Discounts"
          class="back-button"
          @click=${this._handleBackClick}>
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <!-- Header with discount info -->
        <div id="header" slot="header">
          <umb-icon name="icon-coin-dollar"></umb-icon>
          <span class="headline">${this._getHeadline()}</span>
          ${!this._isNew && this._discount
            ? html`<span class="badge ${statusColor}">${statusLabel}</span>`
            : nothing}
        </div>

        <!-- Header Actions (only for existing discounts) -->
        ${!this._isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite)
          ? html`
              <div slot="header" class="header-actions">
                ${canDeactivate
                  ? html`
                      <uui-button
                        look="secondary"
                        label="Deactivate"
                        ?disabled=${this._isTogglingStatus || this._isSaving}
                        @click=${this._handleDeactivate}
                      >
                        Deactivate
                      </uui-button>
                    `
                  : html`
                      <uui-button
                        look="secondary"
                        color="positive"
                        label="Activate"
                        ?disabled=${this._isTogglingStatus || this._isSaving}
                        @click=${this._handleActivate}
                      >
                        Activate
                      </uui-button>
                    `}
                <uui-button
                  look="secondary"
                  color="danger"
                  label="Delete"
                  ?disabled=${this._isTogglingStatus || this._isSaving}
                  @click=${this._handleDelete}>
                  Delete
                </uui-button>
              </div>
            `
          : nothing}

        <!-- Inner layout with tabs -->
        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <!-- Router slot for URL tracking (hidden via CSS) -->
          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <!-- Detail layout with main content and sidebar -->
          <div class="detail-layout">
            <div class="main-content">
              <div class="tab-content">
                ${this._renderActiveTabContent()}
              </div>
            </div>

            <!-- Sidebar -->
            <div class="sidebar">
              <merchello-discount-summary-card
                .discount=${this._discount}
                .isNew=${this._isNew}
              ></merchello-discount-summary-card>
            </div>
          </div>
        </umb-body-layout>

        <!-- Footer with Save button -->
        ${this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite)
          ? html`
              <umb-footer-layout slot="footer">
                <uui-button
                  slot="actions"
                  look="primary"
                  color="positive"
                  label=${this._isNew ? "Create" : "Save"}
                  ?disabled=${this._isSaving}
                  @click=${this._handleSave}
                >
                  ${this._isSaving
                    ? this._isNew ? "Creating..." : "Saving..."
                    : this._isNew ? "Create" : "Save"}
                </uui-button>
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
    :host {
      display: block;
      height: 100%;
      --uui-tab-background: var(--uui-color-surface);
    }

    /* Back button styling */
    .back-button {
      margin-right: var(--uui-size-space-2);
    }

    /* Hide router slot - we use it only for URL tracking */
    umb-router-slot {
      display: none;
    }

    /* Header styling */
    #header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex: 1;
      padding: var(--uui-size-space-4) 0;
    }

    #header umb-icon {
      font-size: 24px;
      color: var(--uui-color-text-alt);
    }

    #header .headline {
      font-size: var(--uui-type-h4-size);
      font-weight: 700;
    }

    /* Header actions styling */
    .header-actions {
      display: flex;
      gap: var(--uui-size-space-3);
      padding-right: var(--uui-size-layout-1);
    }

    .loading {
      display: flex;
      justify-content: center;
      align-items: center;
      padding: var(--uui-size-layout-2);
    }

    .detail-layout {
      display: grid;
      grid-template-columns: 1fr 320px;
      gap: var(--uui-size-layout-1);
      padding: var(--uui-size-layout-1);
    }

    @media (max-width: 1024px) {
      .detail-layout {
        grid-template-columns: 1fr;
      }

      .sidebar {
        order: -1;
      }
    }

    .main-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      align-self: start;
    }

    .tab-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    /* Tab group styling */
    uui-tab-group {
      --uui-tab-divider: var(--uui-color-border);
      width: 100%;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    .box-description {
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
    }

    .form-grid {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    uui-form-layout-item {
      margin: 0;
    }

    uui-input,
    uui-textarea,
    uui-select {
      width: 100%;
    }

    input[type="datetime-local"] {
      width: 100%;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-default-size);
      font-family: inherit;
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      box-sizing: border-box;
    }

    input[type="datetime-local"]:focus {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
    }

    .code-input-row {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .code-input-row uui-input {
      flex: 1;
    }

    .checkbox-group {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .error-message {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
      margin-top: var(--uui-size-space-1);
    }

    .success-message {
      color: var(--uui-color-positive);
      font-size: var(--uui-type-small-size);
      margin-top: var(--uui-size-space-1);
    }

    small {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .sidebar {
      position: sticky;
      top: var(--uui-size-space-4);
      align-self: start;
    }

    .schedule-form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      max-width: 400px;
    }

    .currency-prefix {
      padding: 0 var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
      font-weight: 500;
    }

    .subsection-heading {
      margin: 0;
      font-size: var(--uui-type-default-size);
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .section-divider {
      border: none;
      border-top: 1px solid var(--uui-color-border);
      margin: var(--uui-size-space-2) 0;
    }

    .bogo-target-picker,
    .country-picker {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .country-chips {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .country-chip {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: 2px 4px 2px 10px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      font-size: var(--uui-type-small-size);
    }

    .load-error-box {
      margin: var(--uui-size-layout-1);
    }

    .load-error-actions {
      display: flex;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-4);
    }

    `,
  ];
}

export default MerchelloDiscountDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-discount-detail": MerchelloDiscountDetailElement;
  }
}
