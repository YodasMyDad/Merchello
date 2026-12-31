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
  getDiscountCategoryLabel,
} from "@discounts/types/discount.types.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import type { MarketDto } from "@markets/types/market.types.js";
import type { ShippingOptionDto } from "@shipping/types/shipping.types.js";
import { getCurrencyStep } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings, isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import { navigateToDiscountsList, getDiscountsListHref, replaceToDiscountDetail } from "@shared/utils/navigation.js";
import { ChangedSinceLoadedError } from "@shared/types/changed-since-loaded-error.js";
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
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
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
  @state() private _markets: MarketDto[] = [];
  @state() private _discountSelectionMode: "Priority" | "BestDiscountWins" = "Priority";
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

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite);
  }

  #onStoreChanged = (): void => {
    this.#loadedFreeShippingLookups = false;
    void this._loadMarkets();
    if (!this._isNew && this._discount?.id) {
      void this.#workspaceContext?.reload();
    } else if (this._discount?.category === DiscountCategory.FreeShipping) {
      void this._loadFreeShippingLookups();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
      this._discountCodeLength = settings.discountCodeLength;
      this._discountSelectionMode =
        settings.discountSelectionMode === "BestDiscountWins" || settings.discountSelectionMode === 10
          ? "BestDiscountWins"
          : "Priority";
    });
    void this._loadMarkets();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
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
        this._isDirty = true;
        this._discount = { ...this._discount, name: typeof value === "string" ? value : "" };
        return { success: true };
      case "description":
        this._isDirty = true;
        this._discount = { ...this._discount, description: typeof value === "string" ? value : null };
        return { success: true };
      case "code":
        this._isDirty = true;
        this._discount = { ...this._discount, code: typeof value === "string" ? value.trim() : null };
        return { success: true };
      case "feedPromotionName":
        this._isDirty = true;
        this._discount = { ...this._discount, feedPromotionName: typeof value === "string" ? value : null };
        return { success: true };
      case "value": {
        const numeric = typeof value === "number" ? value : Number(value);
        if (Number.isNaN(numeric) || numeric < 0) {
          return { success: false, error: "Discount value must be a non-negative number." };
        }
        this._isDirty = true;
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
      throw new Error(errors.join("; ") || localizeTerm(this, "merchelloDiscounts_validationFailed", "Validation failed"));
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
    this._discountSelectionMode =
      settings.discountSelectionMode === "BestDiscountWins" || settings.discountSelectionMode === 10
        ? "BestDiscountWins"
        : "Priority";
  }

  private async _loadMarkets(): Promise<void> {
    const { data } = await MerchelloApi.getMarkets(true);
    if (!this.isConnected || !data) return;
    this._markets = data;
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

  private _getMethodOptions(): Array<{ name: string; value: string; selected: boolean }> {
    return [
      { name: localizeTerm(this, "merchelloDiscounts_methodCode", "Discount code"), value: DiscountMethod.Code, selected: this._discount?.method === DiscountMethod.Code },
      { name: localizeTerm(this, "merchelloDiscounts_methodAutomatic", "Automatic discount"), value: DiscountMethod.Automatic, selected: this._discount?.method === DiscountMethod.Automatic },
    ];
  }

  private _getValueTypeOptions(): Array<{ name: string; value: string; selected: boolean }> {
    const options: Array<{ name: string; value: string; selected: boolean }> = [
      { name: localizeTerm(this, "merchelloDiscounts_valueTypePercentage", "Percentage"), value: DiscountValueType.Percentage, selected: this._discount?.valueType === DiscountValueType.Percentage },
      { name: localizeTerm(this, "merchelloDiscounts_valueTypeFixedAmount", "Fixed amount"), value: DiscountValueType.FixedAmount, selected: this._discount?.valueType === DiscountValueType.FixedAmount },
    ];
    if (this._discount?.category === DiscountCategory.BuyXGetY) {
      options.push({ name: localizeTerm(this, "merchelloDiscounts_valueTypeFree", "Free"), value: DiscountValueType.Free, selected: this._discount?.valueType === DiscountValueType.Free });
    }
    return options;
  }

  private _getRequirementTypeOptions(): Array<{ name: string; value: string; selected: boolean }> {
    return [
      { name: localizeTerm(this, "merchelloDiscounts_requirementNone", "No minimum requirements"), value: DiscountRequirementType.None, selected: this._discount?.requirementType === DiscountRequirementType.None },
      { name: localizeTerm(this, "merchelloDiscounts_requirementMinAmount", "Minimum purchase amount"), value: DiscountRequirementType.MinimumPurchaseAmount, selected: this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount },
      { name: localizeTerm(this, "merchelloDiscounts_requirementMinQuantity", "Minimum quantity of items"), value: DiscountRequirementType.MinimumQuantity, selected: this._discount?.requirementType === DiscountRequirementType.MinimumQuantity },
    ];
  }

  private _getHeadline(): string {
    if (this._isNew) {
      const categoryLabel = getDiscountCategoryLabel(
        this,
        this._discount?.category ?? DiscountCategory.AmountOffProducts,
        localizeTerm(this, "merchelloCommon_discount", "Discount"),
      );
      return localizeTerm(this, "merchelloDiscounts_createCategoryHeadline", "Create %0%", categoryLabel);
    }
    return this._discount?.name ?? localizeTerm(this, "merchelloDiscounts_editDiscount", "Edit discount");
  }

  private _handleInputChange(field: keyof DiscountDetailDto, value: unknown): void {
    if (!this._discount || !this._canWrite) return;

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
    if (!this.#modalManager || !this._canWrite) return;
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
    if (!this._canWrite) return;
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
    if (!this._canWrite) return;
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
    if (!this._canWrite) return;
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
    if (!this._canWrite) return;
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
    if (!this._discount || !this._canWrite) return;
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
      this._validationErrors.set("name", localizeTerm(this, "merchelloDiscounts_validationNameRequired", "Name is required"));
    }

    if (
      this._discount?.method === DiscountMethod.Code &&
      !this._discount.isBulkCodePool &&
      !this._discount.code?.trim()
    ) {
      this._validationErrors.set("code", localizeTerm(this, "merchelloDiscounts_validationCodeRequired", "Code is required for code-based discounts"));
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
        this._validationErrors.set("value", localizeTerm(this, "merchelloDiscounts_validationValuePositive", "Value must be greater than 0"));
      } else if (this._discount.valueType === DiscountValueType.Percentage && this._discount.value > 100) {
        this._validationErrors.set("value", localizeTerm(this, "merchelloDiscounts_validationPercentageMax", "Percentage cannot exceed 100%"));
      }
    }

    if (this._discount?.category === DiscountCategory.BuyXGetY) {
      const cfg = this._getBuyXGetYConfig();
      if (!Number.isFinite(cfg.buyTriggerValue) || cfg.buyTriggerValue <= 0) {
        this._validationErrors.set("buyXGetYConfig", localizeTerm(this, "merchelloDiscounts_validationBuyValuePositive", "Customer buys value must be greater than 0"));
      } else if (!Number.isFinite(cfg.getQuantity) || cfg.getQuantity < 1) {
        this._validationErrors.set("buyXGetYConfig", localizeTerm(this, "merchelloDiscounts_validationGetQuantityMin", "Customer gets quantity must be at least 1"));
      } else if (cfg.getValueType !== DiscountValueType.Free && (!Number.isFinite(cfg.getValue) || cfg.getValue <= 0)) {
        this._validationErrors.set("buyXGetYConfig", localizeTerm(this, "merchelloDiscounts_validationRewardValuePositive", "Reward discount value must be greater than 0"));
      } else if (cfg.getValueType === DiscountValueType.Percentage && cfg.getValue > 100) {
        this._validationErrors.set("buyXGetYConfig", localizeTerm(this, "merchelloDiscounts_validationRewardPercentageMax", "Reward percentage cannot exceed 100%"));
      } else if (cfg.buyTargetType !== DiscountTargetType.AllProducts && !(cfg.buyTargetIds?.length)) {
        this._validationErrors.set("buyXGetYConfig", localizeTerm(this, "merchelloDiscounts_validationBuyTargetRequired", "Select at least one target for Customer Buys"));
      } else if (cfg.getTargetType !== DiscountTargetType.AllProducts && !(cfg.getTargetIds?.length)) {
        this._validationErrors.set("buyXGetYConfig", localizeTerm(this, "merchelloDiscounts_validationGetTargetRequired", "Select at least one target for Customer Gets"));
      }
    }

    if (this._discount?.category === DiscountCategory.FreeShipping) {
      if (this._discount.valueType !== DiscountValueType.Free) {
        if (!Number.isFinite(this._discount.value) || this._discount.value <= 0) {
          this._validationErrors.set("value", localizeTerm(this, "merchelloDiscounts_validationValuePositive", "Value must be greater than 0"));
        } else if (this._discount.valueType === DiscountValueType.Percentage && this._discount.value > 100) {
          this._validationErrors.set("value", localizeTerm(this, "merchelloDiscounts_validationPercentageMax", "Percentage cannot exceed 100%"));
        }
      }
      const cfg = this._getFreeShippingConfig();
      if (
        cfg.countryScope !== FreeShippingCountryScope.AllCountries &&
        !(cfg.countryCodes?.length)
      ) {
        this._validationErrors.set("freeShippingConfig", localizeTerm(this, "merchelloDiscounts_validationCountryRequired", "Select at least one country"));
      } else if (
        cfg.excludeRatesOverAmount &&
        (cfg.excludeRatesOverValue === null || cfg.excludeRatesOverValue === undefined || cfg.excludeRatesOverValue < 0)
      ) {
        this._validationErrors.set("freeShippingConfig", localizeTerm(this, "merchelloDiscounts_validationMaxShippingRate", "Enter a valid maximum shipping rate amount"));
      }
    }

    if (
      this._discount?.maxDiscountAmount !== null &&
      this._discount?.maxDiscountAmount !== undefined &&
      (!Number.isFinite(this._discount.maxDiscountAmount) || this._discount.maxDiscountAmount <= 0)
    ) {
      this._validationErrors.set("maxDiscountAmount", localizeTerm(this, "merchelloDiscounts_validationMaxDiscountPositive", "Maximum discount cap must be greater than 0"));
    }

    if (
      this._discount?.requirementType !== DiscountRequirementType.None &&
      (this._discount?.requirementValue === null ||
        this._discount?.requirementValue === undefined ||
        this._discount.requirementValue <= 0)
    ) {
      this._validationErrors.set("requirementValue", localizeTerm(this, "merchelloDiscounts_validationMinRequirementPositive", "Minimum requirement value must be greater than 0"));
    }

    if (this._discount?.startsAt && this._discount?.endsAt) {
      const startDate = new Date(normalizeUtcIsoString(this._discount.startsAt));
      const endDate = new Date(normalizeUtcIsoString(this._discount.endsAt));
      if (!Number.isNaN(startDate.getTime()) && !Number.isNaN(endDate.getTime()) && endDate <= startDate) {
        this._validationErrors.set("endsAt", localizeTerm(this, "merchelloDiscounts_validationEndDateAfterStart", "End date must be after start date"));
      }
    }

    this.requestUpdate();

    if (this._validationErrors.size > 0) {
      if (
        this._validationErrors.has("name") ||
        this._validationErrors.has("code") ||
        this._validationErrors.has("value") ||
        this._validationErrors.has("maxDiscountAmount") ||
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
      const firstError =
        Array.from(this._validationErrors.values())[0] ??
        localizeTerm(this, "merchelloDiscounts_validationFixErrors", "Please fix the errors before saving");
      this.#notificationContext?.peek("warning", {
        data: { headline: localizeTerm(this, "merchelloDiscounts_validationFailed", "Validation failed"), message: firstError },
      });
      return firstError;
    }

    this.#workspaceContext?.setIsSaving(true);

    const buyXGetYConfig = this._buildBuyXGetYPayload();
    const freeShippingConfig = this._buildFreeShippingPayload();
    const effectiveValueType =
      this._discount.category === DiscountCategory.BuyXGetY
        ? (buyXGetYConfig?.getValueType ?? DiscountValueType.Free)
        : this._discount.valueType;
    const effectiveValue =
      this._discount.category === DiscountCategory.BuyXGetY
        ? (buyXGetYConfig?.getValue ?? 0)
        : effectiveValueType === DiscountValueType.Free
          ? 0
          : this._discount.value;
    const normalizedChannels = this._discount.allowedChannels?.length ? this._discount.allowedChannels : null;
    const normalizedMarketIds = this._discount.allowedMarketIds?.length ? this._discount.allowedMarketIds : null;
    const normalizedMaxCap =
      this._discount.maxDiscountAmount !== null &&
      this._discount.maxDiscountAmount !== undefined &&
      this._discount.maxDiscountAmount > 0
        ? this._discount.maxDiscountAmount
        : null;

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
        maxDiscountAmount: normalizedMaxCap,
        firstOrderOnly: Boolean(this._discount.firstOrderOnly),
        allowedChannels: normalizedChannels,
        allowedMarketIds: normalizedMarketIds,
      };

      const { data, error } = await MerchelloApi.createDiscount(createDto);
      if (!this.isConnected) return null;
      this.#workspaceContext?.setIsSaving(false);

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloDiscounts_createFailed", "Failed to create discount"), message: error.message },
        });
        return error.message;
      }

      if (data) {
        this._isDirty = false;
        this.#workspaceContext?.updateDiscount(data);
        this._isNew = false;
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloDiscounts_createdHeadline", "Discount created"),
            message: localizeTerm(this, "merchelloDiscounts_createdMessage", "%0% has been created", data.name),
          },
        });
        replaceToDiscountDetail(data.id);
      }
      return null;
    } else {
      const updateDto: UpdateDiscountDto = {
        id: this._discount.id,
        dateUpdated: this._discount.dateUpdated,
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
        maxDiscountAmount: normalizedMaxCap,
        clearMaxDiscountAmount: normalizedMaxCap === null,
        firstOrderOnly: Boolean(this._discount.firstOrderOnly),
        allowedChannels: normalizedChannels,
        clearAllowedChannels: normalizedChannels === null,
        allowedMarketIds: normalizedMarketIds,
        clearAllowedMarketIds: normalizedMarketIds === null,
      };

      const { data, error } = await MerchelloApi.updateDiscount(this._discount.id, updateDto);
      if (!this.isConnected) return null;
      this.#workspaceContext?.setIsSaving(false);

      if (error instanceof ChangedSinceLoadedError) {
        void this._offerToLoadAgain();
        return error.message;
      }

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloDiscounts_updateFailed", "Failed to update discount"), message: error.message },
        });
        return error.message;
      }

      if (data) {
        this._isDirty = false;
        this.#workspaceContext?.updateDiscount(data);
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloDiscounts_savedHeadline", "Discount saved"),
            message: localizeTerm(this, "merchelloDiscounts_savedMessage", "%0% has been updated", data.name),
          },
        });
      }
      return null;
    }
  }

  /** Somebody else saved this discount in the meantime. Their changes stay; the user decides what happens to these. */
  private async _offerToLoadAgain(): Promise<void> {
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloDiscounts_changedHeadline", "This discount was changed"),
        content: localizeTerm(
          this,
          "merchelloDiscounts_changedContent",
          "Somebody else changed this discount after you opened it, so your changes were not saved. Load it again? The changes you made here will be lost.",
        ),
        confirmLabel: localizeTerm(this, "merchelloDiscounts_changedLoadAgain", "Load again"),
        color: "warning",
      },
    });
    if (!modalContext) return;
    try {
      await modalContext.onSubmit();
    } catch {
      return; // Keep the form open, so nothing that was typed is lost
    }
    if (!this.isConnected) return;
    await this.#workspaceContext?.reload();
    this._isDirty = false;
    this._validationErrors = new Map();
  }

  private async _handleBackClick(e: Event): Promise<void> {
    if (!this._isDirty) return;
    e.preventDefault();
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloDiscounts_unsavedChangesHeadline", "Unsaved changes"),
        content: localizeTerm(
          this,
          "merchelloDiscounts_unsavedChangesContent",
          "You have unsaved changes. Discard them and return to the discounts list?",
        ),
        confirmLabel: localizeTerm(this, "merchelloDiscounts_discardChanges", "Discard changes"),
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
        headline: localizeTerm(this, "merchelloDiscounts_deleteHeadline", "Delete Discount"),
        content: localizeTerm(
          this,
          "merchelloDiscounts_deleteConfirm",
          "Delete \"%0%\". This action cannot be undone.",
          this._discount.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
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
        data: { headline: localizeTerm(this, "merchelloDiscounts_deleteFailed", "Failed to delete discount"), message: error.message },
      });
      return;
    }

    this._isDirty = false;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloDiscounts_deletedHeadline", "Discount deleted"),
        message: localizeTerm(this, "merchelloDiscounts_deletedMessage", "%0% has been deleted", this._discount.name),
      },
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
        data: { headline: localizeTerm(this, "merchelloDiscounts_activateFailed", "Failed to activate discount"), message: error.message },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateDiscount(data);
      const statusMessage =
        data.status === DiscountStatus.Scheduled
          ? localizeTerm(
              this,
              "merchelloDiscounts_activatedScheduledMessage",
              "%0% is scheduled and will activate automatically on its start date",
              data.name,
            )
          : data.status === DiscountStatus.Expired
            ? localizeTerm(
                this,
                "merchelloDiscounts_activatedExpiredMessage",
                "%0% has already expired. Extend its end date to activate it.",
                data.name,
              )
            : localizeTerm(this, "merchelloDiscounts_activatedMessage", "%0% is now active", data.name);
      this.#notificationContext?.peek(data.status === DiscountStatus.Expired ? "warning" : "positive", {
        data: {
          headline:
            data.status === DiscountStatus.Scheduled
              ? localizeTerm(this, "merchelloDiscounts_scheduledHeadline", "Discount scheduled")
              : localizeTerm(this, "merchelloDiscounts_statusUpdatedHeadline", "Discount status updated"),
          message: statusMessage,
        },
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
        data: { headline: localizeTerm(this, "merchelloDiscounts_deactivateFailed", "Failed to deactivate discount"), message: error.message },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateDiscount(data);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDiscounts_deactivatedHeadline", "Discount deactivated"),
          message: localizeTerm(this, "merchelloDiscounts_deactivatedMessage", "%0% has been disabled", data.name),
        },
      });
    }
  }

  private _getBuyXGetYTargetTypeOptions(currentValue: DiscountTargetType): Array<{ name: string; value: string; selected: boolean }> {
    const simpleMode = isSimpleMode();
    const allOptions = [
      { value: DiscountTargetType.AllProducts, label: localizeTerm(this, "merchelloDiscounts_targetAllProducts", "All products") },
      { value: DiscountTargetType.SpecificProducts, label: localizeTerm(this, "merchelloDiscounts_targetSpecificProducts", "Specific products") },
      { value: DiscountTargetType.Collections, label: localizeTerm(this, "merchelloDiscounts_targetSpecificCollections", "Specific collections") },
      { value: DiscountTargetType.ProductFilters, label: localizeTerm(this, "merchelloDiscounts_targetProductFilters", "Product filters") },
      { value: DiscountTargetType.ProductTypes, label: localizeTerm(this, "merchelloDiscounts_targetProductTypes", "Product types") },
      { value: DiscountTargetType.Suppliers, label: localizeTerm(this, "merchello_suppliers", "Suppliers") },
      { value: DiscountTargetType.Warehouses, label: localizeTerm(this, "merchello_warehouses", "Warehouses") },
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
    const canWrite = this._canWrite;
    const cfg = this._getBuyXGetYConfig();
    const buyIds = cfg.buyTargetIds ?? [];
    const getIds = cfg.getTargetIds ?? [];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_buyXGetYConfiguration", "Buy X Get Y Configuration")}>
        ${this._validationErrors.has("buyXGetYConfig")
          ? html`<div class="error-message" role="alert">${this._validationErrors.get("buyXGetYConfig")}</div>`
          : nothing}
        <div class="form-grid">
          <h4 class="subsection-heading">${localizeTerm(this, "merchelloDiscounts_customerBuys", "Customer buys")}</h4>
          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_condition", "Condition")}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_customerBuysCondition", "Customer buys condition")}
              ?disabled=${!canWrite}
              .options=${[
                { name: localizeTerm(this, "merchelloDiscounts_requirementMinQuantity", "Minimum quantity of items"), value: BuyXTriggerType.MinimumQuantity, selected: cfg.buyTriggerType === BuyXTriggerType.MinimumQuantity },
                { name: localizeTerm(this, "merchelloDiscounts_requirementMinAmount", "Minimum purchase amount"), value: BuyXTriggerType.MinimumPurchaseAmount, selected: cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount },
              ]}
              @change=${(e: Event) =>
                this._updateBuyXGetYConfig({
                  buyTriggerType: (e.target as HTMLSelectElement).value as BuyXTriggerType,
                })}
            ></uui-select>
          </umb-property-layout>

          <umb-property-layout
            label=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount
              ? localizeTerm(this, "merchelloDiscounts_amountWithCurrency", "Amount (%0%)", this._currencyCode)
              : localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
            ?mandatory=${true}>
            <uui-input
              slot="editor"
              label=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount
                ? localizeTerm(this, "merchelloDiscounts_requirementMinAmount", "Minimum purchase amount")
                : localizeTerm(this, "merchelloDiscounts_minimumQuantity", "Minimum Quantity")}
              type="number"
              min=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount ? "0.01" : "1"}
              step=${cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount ? getCurrencyStep(this._currencyCode) : "1"}
              ?disabled=${!canWrite}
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

          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_appliesTo", "Applies to")}>
            <div slot="editor" class="bogo-target-picker">
              <uui-select
                label=${localizeTerm(this, "merchelloDiscounts_customerBuysTarget", "Customer buys target")}
                ?disabled=${!canWrite}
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
                    ${canWrite
                      ? html`
                          <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_selectQualifyingItems", "Select qualifying items")} @click=${() => this._openBuyXGetYTargetPicker("buy")}>
                            <uui-icon name="icon-search"></uui-icon>
                            ${localizeTerm(this, "merchelloDiscounts_selectItems", "Select items")}
                          </uui-button>
                        `
                      : nothing}
                    ${buyIds.length > 0
                      ? html`
                          <uui-ref-list>
                            ${buyIds.map((id, idx) => {
                              const name = cfg.buyTargetNames?.[idx] ?? id;
                              return html`
                                <uui-ref-node name=${name}>
                                  ${canWrite
                                    ? html`
                                        <uui-action-bar slot="actions">
                                          <uui-button
                                            label=${localizeTerm(this, "merchelloDiscounts_removeItem", "Remove %0%", name)}
                                            @click=${() => this._removeBuyXGetYTarget("buy", id)}>
                                            ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                          </uui-button>
                                        </uui-action-bar>
                                      `
                                    : nothing}
                                </uui-ref-node>
                              `;
                            })}
                          </uui-ref-list>
                        `
                      : html`<small>${localizeTerm(this, "merchelloDiscounts_noItemsSelected", "No items selected")}</small>`}
                  `
                : nothing}
            </div>
          </umb-property-layout>

          <hr class="section-divider" />
          <h4 class="subsection-heading">${localizeTerm(this, "merchelloDiscounts_customerGets", "Customer gets")}</h4>

          <umb-property-layout label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")} ?mandatory=${true}>
            <uui-input
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_customerGetsQuantity", "Customer gets quantity")}
              type="number"
              min="1"
              step="1"
              ?disabled=${!canWrite}
              .value=${String(cfg.getQuantity ?? 1)}
              @input=${(e: Event) => {
                const parsed = parseInt((e.target as HTMLInputElement).value, 10);
                this._updateBuyXGetYConfig({ getQuantity: Number.isFinite(parsed) ? parsed : 1 });
              }}
            ></uui-input>
          </umb-property-layout>

          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_appliesTo", "Applies to")}>
            <div slot="editor" class="bogo-target-picker">
              <uui-select
                label=${localizeTerm(this, "merchelloDiscounts_customerGetsTarget", "Customer gets target")}
                ?disabled=${!canWrite}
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
                    ${canWrite
                      ? html`
                          <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_selectRewardItems", "Select reward items")} @click=${() => this._openBuyXGetYTargetPicker("get")}>
                            <uui-icon name="icon-search"></uui-icon>
                            ${localizeTerm(this, "merchelloDiscounts_selectItems", "Select items")}
                          </uui-button>
                        `
                      : nothing}
                    ${getIds.length > 0
                      ? html`
                          <uui-ref-list>
                            ${getIds.map((id, idx) => {
                              const name = cfg.getTargetNames?.[idx] ?? id;
                              return html`
                                <uui-ref-node name=${name}>
                                  ${canWrite
                                    ? html`
                                        <uui-action-bar slot="actions">
                                          <uui-button
                                            label=${localizeTerm(this, "merchelloDiscounts_removeItem", "Remove %0%", name)}
                                            @click=${() => this._removeBuyXGetYTarget("get", id)}>
                                            ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                          </uui-button>
                                        </uui-action-bar>
                                      `
                                    : nothing}
                                </uui-ref-node>
                              `;
                            })}
                          </uui-ref-list>
                        `
                      : html`<small>${localizeTerm(this, "merchelloDiscounts_noItemsSelected", "No items selected")}</small>`}
                  `
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_atDiscountedValue", "At a discounted value")}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_rewardDiscountType", "Reward discount type")}
              ?disabled=${!canWrite}
              .options=${[
                { name: localizeTerm(this, "merchelloDiscounts_valueTypeFree", "Free"), value: DiscountValueType.Free, selected: cfg.getValueType === DiscountValueType.Free },
                { name: localizeTerm(this, "merchelloDiscounts_percentageOff", "Percentage off"), value: DiscountValueType.Percentage, selected: cfg.getValueType === DiscountValueType.Percentage },
                { name: localizeTerm(this, "merchelloDiscounts_fixedAmountOff", "Fixed amount off"), value: DiscountValueType.FixedAmount, selected: cfg.getValueType === DiscountValueType.FixedAmount },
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
                  label=${cfg.getValueType === DiscountValueType.Percentage
                    ? localizeTerm(this, "merchelloDiscounts_percentageLabel", "Percentage (%)")
                    : localizeTerm(this, "merchelloDiscounts_amountWithCurrency", "Amount (%0%)", this._currencyCode)}
                  ?mandatory=${true}>
                  <uui-input
                    slot="editor"
                    label=${localizeTerm(this, "merchelloDiscounts_rewardDiscountValue", "Reward discount value")}
                    type="number"
                    min="0"
                    max=${cfg.getValueType === DiscountValueType.Percentage ? "100" : ""}
                    step=${cfg.getValueType === DiscountValueType.Percentage ? "0.01" : getCurrencyStep(this._currencyCode)}
                    ?disabled=${!canWrite}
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

          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_itemSelectionMethod", "Item selection method")}
            description=${localizeTerm(
              this,
              "merchelloDiscounts_itemSelectionMethodDescription",
              "Which eligible items receive the discount when multiple items qualify",
            )}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_selectionMethod", "Selection method")}
              ?disabled=${!canWrite}
              .options=${[
                { name: localizeTerm(this, "merchelloDiscounts_cheapestEligibleItems", "Cheapest eligible items"), value: BuyXGetYSelectionMethod.Cheapest, selected: cfg.selectionMethod === BuyXGetYSelectionMethod.Cheapest },
                { name: localizeTerm(this, "merchelloDiscounts_mostExpensiveEligibleItems", "Most expensive eligible items"), value: BuyXGetYSelectionMethod.MostExpensive, selected: cfg.selectionMethod === BuyXGetYSelectionMethod.MostExpensive },
              ]}
              @change=${(e: Event) =>
                this._updateBuyXGetYConfig({
                  selectionMethod: (e.target as HTMLSelectElement).value as BuyXGetYSelectionMethod,
                })}
            ></uui-select>
          </umb-property-layout>
          ${this._renderMaxDiscountCapField()}
        </div>
      </uui-box>
    `;
  }

  private _renderMaxDiscountCapField(): unknown {
    const canWrite = this._canWrite;
    return html`
      <umb-property-layout
        label=${localizeTerm(this, "merchelloDiscounts_maxDiscountAmountLabel", "Maximum Discount Cap (%0%)", this._currencyCode)}
        description=${localizeTerm(
          this,
          "merchelloDiscounts_maxDiscountAmountDescription",
          "Optional maximum amount this discount can deduct from a single order. Leave empty for no cap.",
        )}
        ?invalid=${this._validationErrors.has("maxDiscountAmount")}>
        <div slot="editor">
          <uui-input
            label=${localizeTerm(this, "merchelloDiscounts_maxDiscountAmount", "Maximum discount cap")}
            type="number"
            min="0.01"
            step=${getCurrencyStep(this._currencyCode)}
            ?disabled=${!canWrite}
            .value=${this._discount?.maxDiscountAmount !== null && this._discount?.maxDiscountAmount !== undefined
              ? String(this._discount.maxDiscountAmount)
              : ""}
            placeholder=${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
            ?invalid=${this._validationErrors.has("maxDiscountAmount")}
            @input=${(e: Event) => {
              const raw = (e.target as HTMLInputElement).value.trim();
              const parsed = raw === "" ? null : Number(raw);
              this._handleInputChange("maxDiscountAmount", parsed !== null && Number.isFinite(parsed) ? parsed : null);
            }}
          >
            <span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>
          </uui-input>
          ${this._validationErrors.has("maxDiscountAmount")
            ? html`<div class="error-message" role="alert">${this._validationErrors.get("maxDiscountAmount")}</div>`
            : nothing}
        </div>
      </umb-property-layout>
    `;
  }

  private _renderFreeShippingBox(): unknown {
    const canWrite = this._canWrite;
    const cfg = this._getFreeShippingConfig();
    const selectedCodes = cfg.countryCodes ?? [];
    const availableCountries = this._countries.filter((c) => !selectedCodes.includes(c.code));
    const allowedOptionIds = cfg.allowedShippingOptionIds ?? [];
    const isFullFreeShipping = (this._discount?.valueType ?? DiscountValueType.Free) === DiscountValueType.Free;

    return html`
      <uui-box
        headline=${isFullFreeShipping
          ? localizeTerm(this, "merchelloDiscounts_freeShippingConfiguration", "Free Shipping Configuration")
          : localizeTerm(this, "merchelloDiscounts_shippingDiscountConfiguration", "Shipping Discount Configuration")}>
        ${this._validationErrors.has("freeShippingConfig")
          ? html`<div class="error-message" role="alert">${this._validationErrors.get("freeShippingConfig")}</div>`
          : nothing}
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_shippingDiscountType", "Shipping discount type")}
            description=${localizeTerm(
              this,
              "merchelloDiscounts_shippingDiscountTypeDescription",
              "Offer 100% free shipping, a percentage off eligible shipping groups, or a fixed amount off shipping.",
            )}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_shippingDiscountType", "Shipping discount type")}
              ?disabled=${!canWrite}
              .options=${[
                { name: localizeTerm(this, "merchelloDiscounts_shippingValueFree", "Free shipping (100% off)"), value: DiscountValueType.Free, selected: isFullFreeShipping },
                { name: localizeTerm(this, "merchelloDiscounts_percentageOff", "Percentage off"), value: DiscountValueType.Percentage, selected: this._discount?.valueType === DiscountValueType.Percentage },
                { name: localizeTerm(this, "merchelloDiscounts_fixedAmountOff", "Fixed amount off"), value: DiscountValueType.FixedAmount, selected: this._discount?.valueType === DiscountValueType.FixedAmount },
              ]}
              @change=${(e: Event) => {
                if (!this._canWrite || !this._discount) return;
                const vt = (e.target as HTMLSelectElement).value as DiscountValueType;
                this._isDirty = true;
                this.#workspaceContext?.updateDiscount({
                  ...this._discount,
                  valueType: vt,
                  value: vt === DiscountValueType.Free ? 0 : this._discount.value,
                });
                this._validationErrors.delete("value");
                this.requestUpdate();
              }}
            ></uui-select>
          </umb-property-layout>

          ${!isFullFreeShipping
            ? html`
                <umb-property-layout
                  label=${this._discount?.valueType === DiscountValueType.Percentage
                    ? localizeTerm(this, "merchelloDiscounts_percentageLabel", "Percentage (%)")
                    : localizeTerm(this, "merchelloDiscounts_amountWithCurrency", "Amount (%0%)", this._currencyCode)}
                  ?mandatory=${true}
                  ?invalid=${this._validationErrors.has("value")}>
                  <div slot="editor">
                    <uui-input
                      label=${this._discount?.valueType === DiscountValueType.Percentage
                        ? localizeTerm(this, "merchelloDiscounts_discountPercentage", "Discount percentage")
                        : localizeTerm(this, "merchelloDiscounts_discountAmount", "Discount amount")}
                      type="number"
                      min="0"
                      max=${this._discount?.valueType === DiscountValueType.Percentage ? "100" : ""}
                      step=${this._discount?.valueType === DiscountValueType.Percentage ? "0.01" : getCurrencyStep(this._currencyCode)}
                      ?disabled=${!canWrite}
                      .value=${String(this._discount?.value ?? "")}
                      ?invalid=${this._validationErrors.has("value")}
                      @input=${(e: Event) => {
                        const raw = (e.target as HTMLInputElement).value;
                        const parsed = raw.trim() === "" ? 0 : Number(raw);
                        this._handleInputChange("value", Number.isFinite(parsed) ? parsed : 0);
                      }}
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

          ${this._renderMaxDiscountCapField()}

          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_countries", "Countries")}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_countryScope", "Country scope")}
              ?disabled=${!canWrite}
              .options=${[
                { name: localizeTerm(this, "merchelloDiscounts_allCountries", "All countries"), value: FreeShippingCountryScope.AllCountries, selected: cfg.countryScope === FreeShippingCountryScope.AllCountries },
                { name: localizeTerm(this, "merchelloDiscounts_selectedCountriesOnly", "Selected countries only"), value: FreeShippingCountryScope.SelectedCountries, selected: cfg.countryScope === FreeShippingCountryScope.SelectedCountries },
                { name: localizeTerm(this, "merchelloDiscounts_allCountriesExceptSelected", "All countries except selected"), value: FreeShippingCountryScope.ExcludedCountries, selected: cfg.countryScope === FreeShippingCountryScope.ExcludedCountries },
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
                  label=${cfg.countryScope === FreeShippingCountryScope.SelectedCountries
                    ? localizeTerm(this, "merchelloDiscounts_includedCountries", "Included Countries")
                    : localizeTerm(this, "merchelloDiscounts_excludedCountries", "Excluded Countries")}
                  ?mandatory=${true}>
                  <div slot="editor" class="country-picker">
                    ${canWrite
                      ? html`
                          <div class="code-input-row">
                            <uui-select
                              label=${localizeTerm(this, "merchelloDiscounts_addCountry", "Add country")}
                              .options=${[
                                { name: localizeTerm(this, "merchelloDiscounts_selectCountryPlaceholder", "Select a country..."), value: "", selected: this._selectedCountryToAdd === "" },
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
                              label=${localizeTerm(this, "merchelloDiscounts_addCountry", "Add country")}
                              ?disabled=${!this._selectedCountryToAdd}
                              @click=${() => {
                                if (!this._selectedCountryToAdd || selectedCodes.includes(this._selectedCountryToAdd)) return;
                                this._updateFreeShippingConfig({
                                  countryCodes: [...selectedCodes, this._selectedCountryToAdd],
                                });
                                this._selectedCountryToAdd = "";
                              }}>
                              ${localizeTerm(this, "merchelloCommon_add", "Add")}
                            </uui-button>
                          </div>
                        `
                      : nothing}
                    ${selectedCodes.length > 0
                      ? html`
                          <div class="country-chips">
                            ${selectedCodes.map((code) => {
                              const countryName = this._countries.find((c) => c.code === code)?.name ?? code;
                              return html`
                                <span class="country-chip">
                                  ${countryName} (${code})
                                  ${canWrite
                                    ? html`
                                        <uui-button
                                          compact
                                          look="default"
                                          label=${localizeTerm(this, "merchelloDiscounts_removeItem", "Remove %0%", countryName)}
                                          @click=${() =>
                                            this._updateFreeShippingConfig({
                                              countryCodes: selectedCodes.filter((c) => c !== code),
                                            })}>
                                          <uui-icon name="icon-wrong"></uui-icon>
                                        </uui-button>
                                      `
                                    : nothing}
                                </span>
                              `;
                            })}
                          </div>
                        `
                      : html`<small>${localizeTerm(this, "merchelloDiscounts_noCountriesSelected", "No countries selected")}</small>`}
                  </div>
                </umb-property-layout>
              `
            : nothing}

          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_excludeRatesOverAmount", "Exclude shipping rates over a certain amount")}>
            <uui-toggle
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_excludeRatesOverAmount", "Exclude shipping rates over a certain amount")}
              .checked=${cfg.excludeRatesOverAmount}
              ?disabled=${!canWrite}
              @change=${(e: Event) =>
                this._updateFreeShippingConfig({
                  excludeRatesOverAmount: (e.target as HTMLInputElement).checked,
                })}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloDiscounts_excludeRatesOverAmount", "Exclude shipping rates over a certain amount")}</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          ${cfg.excludeRatesOverAmount
            ? html`
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloDiscounts_maxShippingRateWithCurrency", "Maximum shipping rate (%0%)", this._currencyCode)}
                  ?mandatory=${true}>
                  <uui-input
                    slot="editor"
                    label=${localizeTerm(this, "merchelloDiscounts_maxShippingRate", "Maximum shipping rate")}
                    type="number"
                    min="0"
                    step=${getCurrencyStep(this._currencyCode)}
                    ?disabled=${!canWrite}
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
                  label=${localizeTerm(this, "merchelloDiscounts_eligibleShippingOptions", "Eligible shipping options")}
                  description=${isFullFreeShipping
                    ? localizeTerm(
                        this,
                        "merchelloDiscounts_eligibleShippingOptionsDescription",
                        "Leave all unchecked to allow free shipping on all flat-rate and live carrier options.",
                      )
                    : localizeTerm(
                        this,
                        "merchelloDiscounts_eligibleShippingDiscountOptionsDescription",
                        "Leave all unchecked to apply this shipping discount to all flat-rate and live carrier options.",
                      )}>
                  <div slot="editor" class="checkbox-group">
                    ${this._shippingOptions.map((opt) => {
                      const deliveryWindow = opt.isNextDay
                        ? localizeTerm(this, "merchelloShipping_nextDay", "Next Day")
                        : opt.daysFrom === opt.daysTo
                          ? opt.daysFrom === 1
                            ? localizeTerm(this, "merchelloShipping_daySingular", "%0% day", opt.daysFrom)
                            : localizeTerm(this, "merchelloShipping_dayPlural", "%0% days", opt.daysFrom)
                          : localizeTerm(this, "merchelloShipping_daysRange", "%0%–%1% days", opt.daysFrom, opt.daysTo);
                      const meta = [opt.warehouseName, deliveryWindow, opt.destinationSummary].filter(Boolean).join(" · ");
                      const label = meta ? `${opt.name ?? opt.id} (${meta})` : (opt.name ?? opt.id);
                      return html`
                        <uui-checkbox
                          label=${label}
                          .checked=${allowedOptionIds.includes(opt.id)}
                          ?disabled=${!canWrite}
                          @change=${(e: Event) => {
                            const checked = (e.target as HTMLInputElement).checked;
                            const next = checked
                              ? [...new Set([...allowedOptionIds, opt.id])]
                              : allowedOptionIds.filter((id) => id !== opt.id);
                            this._updateFreeShippingConfig({
                              allowedShippingOptionIds: next.length > 0 ? next : null,
                            });
                          }}>
                          ${label}
                        </uui-checkbox>
                      `;
                    })}
                  </div>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderDetailsTab(): unknown {
    const canWrite = this._canWrite;
    const category = this._discount?.category;
    const isBuyXGetY = category === DiscountCategory.BuyXGetY;
    const isFreeShipping = category === DiscountCategory.FreeShipping;
    const isBulkCodePool = Boolean(this._discount?.isBulkCodePool);

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_basicInformation", "Basic Information")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloCommon_name", "Name")}
            ?mandatory=${true}
            ?invalid=${this._validationErrors.has("name")}>
            <div slot="editor">
              <uui-input
                label=${localizeTerm(this, "merchelloDiscounts_discountName", "Discount name")}
                maxlength="300"
                ?disabled=${!canWrite}
                .value=${this._discount?.name ?? ""}
                @input=${(e: Event) => this._handleInputChange("name", (e.target as HTMLInputElement).value)}
                placeholder=${localizeTerm(this, "merchelloDiscounts_namePlaceholder", "e.g., Summer Sale 20% Off")}
                ?invalid=${this._validationErrors.has("name")}
              ></uui-input>
              ${this._validationErrors.has("name")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("name")}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloCommon_description", "Description")}
            description=${localizeTerm(this, "merchelloDiscounts_descriptionPlaceholder", "Internal description for this discount")}>
            <uui-textarea
              slot="editor"
              label=${localizeTerm(this, "merchelloCommon_description", "Description")}
              maxlength="1000"
              ?disabled=${!canWrite}
              .value=${this._discount?.description ?? ""}
              @input=${(e: Event) => this._handleInputChange("description", (e.target as HTMLTextAreaElement).value)}
              placeholder=${localizeTerm(this, "merchelloDiscounts_descriptionPlaceholder", "Internal description for this discount")}
            ></uui-textarea>
          </umb-property-layout>
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_discountMethod", "Discount Method")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_method", "Method")}
            description=${this._isNew ? "" : localizeTerm(this, "merchelloDiscounts_methodLockedDescription", "Discount method cannot be changed after creation")}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_method", "Method")}
              ?disabled=${!this._isNew || !canWrite}
              .options=${this._getMethodOptions()}
              @change=${(e: Event) =>
                this._handleInputChange("method", (e.target as HTMLSelectElement).value as DiscountMethod)}
            ></uui-select>
          </umb-property-layout>

          ${this._discount?.method === DiscountMethod.Code
            ? html`
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloDiscounts_codeModeLabel", "Code mode")}
                  description=${localizeTerm(
                    this,
                    "merchelloDiscounts_codeModeDescription",
                    "Use one shared promo code or generate unique single-use codes in a bulk pool.",
                  )}>
                  <uui-select
                    slot="editor"
                    label=${localizeTerm(this, "merchelloDiscounts_codeModeLabel", "Code mode")}
                    ?disabled=${!canWrite}
                    .options=${[
                      {
                        name: localizeTerm(this, "merchelloDiscounts_codeModeSingle", "Single code"),
                        value: "single",
                        selected: !isBulkCodePool,
                      },
                      {
                        name: localizeTerm(this, "merchelloDiscounts_codeModeBulkPool", "Unique bulk code pool"),
                        value: "bulk",
                        selected: isBulkCodePool,
                      },
                    ]}
                    @change=${(e: Event) => {
                      const useBulk = (e.target as HTMLSelectElement).value === "bulk";
                      this._validationErrors.delete("code");
                      this._handleInputChange("isBulkCodePool", useBulk);
                    }}
                  ></uui-select>
                </umb-property-layout>

                ${isBulkCodePool
                  ? html`
                      <div class="bulk-pool-callout">
                        <uui-icon name="icon-barcode"></uui-icon>
                        <div class="bulk-pool-callout-body">
                          <span>
                            ${this._isNew
                              ? localizeTerm(
                                  this,
                                  "merchelloDiscounts_bulkPoolCreateHint",
                                  "No single shared code is required. Save this discount first, then generate and export unique codes from the Advanced tab.",
                                )
                              : localizeTerm(
                                  this,
                                  "merchelloDiscounts_bulkPoolSavedHint",
                                  "Customers redeem unique codes from this discount's bulk pool. Generate, filter, revoke, or export codes on the Advanced tab.",
                                )}
                          </span>
                          ${!this._isNew
                            ? html`
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloDiscounts_manageBulkCodes", "Manage bulk codes")}
                                  @click=${() => this._navigateToTab("advanced")}>
                                  ${localizeTerm(this, "merchelloDiscounts_manageBulkCodes", "Manage bulk codes")}
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      </div>
                    `
                  : html`
                      <umb-property-layout
                        label=${localizeTerm(this, "merchelloDiscounts_discountCode", "Discount Code")}
                        ?mandatory=${true}
                        ?invalid=${this._validationErrors.has("code") || this._codeAvailable === false}>
                        <div slot="editor">
                          <div class="code-input-row">
                            <uui-input
                              label=${localizeTerm(this, "merchelloDiscounts_discountCode", "Discount Code")}
                              maxlength="50"
                              ?disabled=${!canWrite}
                              .value=${this._discount?.code ?? ""}
                              @input=${this._handleCodeInput}
                              placeholder=${localizeTerm(this, "merchelloDiscounts_codePlaceholder", "e.g., SUMMER-20")}
                              ?invalid=${this._validationErrors.has("code") || this._codeAvailable === false}
                            ></uui-input>
                            <uui-button
                              look="secondary"
                              label=${this._isGeneratingCode
                                ? localizeTerm(this, "merchelloDiscounts_generatingCode", "Generating code")
                                : localizeTerm(this, "merchelloDiscounts_generateCode", "Generate code")}
                              @click=${this._handleGenerateCode}
                              ?disabled=${this._isGeneratingCode || !canWrite}
                            >
                              ${this._isGeneratingCode
                                ? localizeTerm(this, "merchelloDiscounts_generating", "Generating...")
                                : localizeTerm(this, "merchelloDiscounts_generate", "Generate")}
                            </uui-button>
                          </div>
                          ${this._validationErrors.has("code")
                            ? html`<div class="error-message" role="alert">${this._validationErrors.get("code")}</div>`
                            : this._codeAvailable === false
                              ? html`<div class="error-message" role="alert">${localizeTerm(this, "merchelloDiscounts_codeUnavailable", "This code is already in use")}</div>`
                              : this._codeAvailable === true
                                ? html`<div class="success-message">${localizeTerm(this, "merchelloDiscounts_codeAvailable", "Code is available")}</div>`
                                : nothing}
                        </div>
                      </umb-property-layout>
                    `}
              `
            : nothing}
        </div>
      </uui-box>

      ${isBuyXGetY
        ? this._renderBuyXGetYBox()
        : isFreeShipping
          ? this._renderFreeShippingBox()
          : html`
              <uui-box headline=${localizeTerm(this, "merchelloDiscounts_discountValue", "Discount Value")}>
                <div class="form-grid">
                  <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_valueType", "Value Type")}>
                    <uui-select
                      slot="editor"
                      label=${localizeTerm(this, "merchelloDiscounts_valueType", "Value Type")}
                      ?disabled=${!canWrite}
                      .options=${this._getValueTypeOptions()}
                      @change=${(e: Event) =>
                        this._handleInputChange("valueType", (e.target as HTMLSelectElement).value as DiscountValueType)}
                    ></uui-select>
                  </umb-property-layout>

                  ${this._discount?.valueType !== DiscountValueType.Free
                    ? html`
                        <umb-property-layout
                          label=${this._discount?.valueType === DiscountValueType.Percentage
                            ? localizeTerm(this, "merchelloDiscounts_percentageLabel", "Percentage (%)")
                            : localizeTerm(this, "merchelloDiscounts_amountWithCurrency", "Amount (%0%)", this._currencyCode)}
                          ?mandatory=${true}
                          ?invalid=${this._validationErrors.has("value")}>
                          <div slot="editor">
                            <uui-input
                              label=${this._discount?.valueType === DiscountValueType.Percentage
                                ? localizeTerm(this, "merchelloDiscounts_discountPercentage", "Discount percentage")
                                : localizeTerm(this, "merchelloDiscounts_discountAmount", "Discount amount")}
                              type="number"
                              min="0"
                              max=${this._discount?.valueType === DiscountValueType.Percentage ? "100" : ""}
                              step=${this._discount?.valueType === DiscountValueType.Percentage ? "0.01" : getCurrencyStep(this._currencyCode)}
                              ?disabled=${!canWrite}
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
                  ${this._renderMaxDiscountCapField()}
                </div>
              </uui-box>
            `}

      ${!isBuyXGetY && !isFreeShipping
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloDiscounts_productFeed", "Product Feed")}>
              <div class="form-grid">
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloDiscounts_showInFeed", "Show in feed")}
                  description=${localizeTerm(
                    this,
                    "merchelloDiscounts_showInFeedDescription",
                    "Include this discount as a promotion in product feeds (e.g. Google Merchant Center)",
                  )}>
                  <uui-toggle
                    slot="editor"
                    label=${localizeTerm(this, "merchelloDiscounts_showInFeed", "Show in feed")}
                    .checked=${this._discount?.showInFeed ?? false}
                    ?disabled=${!canWrite}
                    @change=${(e: Event) =>
                      this._handleInputChange("showInFeed", (e.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloDiscounts_showInFeed", "Show in feed")}</uui-visually-hidden>
                  </uui-toggle>
                </umb-property-layout>

                ${this._discount?.showInFeed
                  ? html`
                      <umb-property-layout
                        label=${localizeTerm(this, "merchelloDiscounts_feedPromotionName", "Feed promotion name")}
                        description=${localizeTerm(
                          this,
                          "merchelloDiscounts_feedPromotionNameDescription",
                          "Name shown in the feed. Leave empty to use the discount name.",
                        )}>
                        <uui-input
                          slot="editor"
                          label=${localizeTerm(this, "merchelloDiscounts_feedPromotionName", "Feed promotion name")}
                          ?disabled=${!canWrite}
                          .value=${this._discount?.feedPromotionName ?? ""}
                          @input=${(e: Event) =>
                            this._handleInputChange("feedPromotionName", (e.target as HTMLInputElement).value)}
                          placeholder=${this._discount?.name || localizeTerm(this, "merchelloDiscounts_usesDiscountName", "Uses discount name")}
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
    const canWrite = this._canWrite;
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_minimumRequirements", "Minimum Requirements")}>
        <div class="form-grid">
          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_requirementType", "Requirement Type")}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_requirementType", "Requirement Type")}
              ?disabled=${!canWrite}
              .options=${this._getRequirementTypeOptions()}
              @change=${(e: Event) => {
                if (!this._canWrite || !this._discount) return;
                const reqType = (e.target as HTMLSelectElement).value as DiscountRequirementType;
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
                    ? localizeTerm(this, "merchelloDiscounts_minimumAmountWithCurrency", "Minimum Amount (%0%)", this._currencyCode)
                    : localizeTerm(this, "merchelloDiscounts_minimumQuantity", "Minimum Quantity")}
                  ?mandatory=${true}
                  ?invalid=${this._validationErrors.has("requirementValue")}>
                  <div slot="editor">
                    <uui-input
                      label=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount
                        ? localizeTerm(this, "merchelloDiscounts_requirementMinAmount", "Minimum purchase amount")
                        : localizeTerm(this, "merchelloDiscounts_minimumQuantity", "Minimum Quantity")}
                      type="number"
                      min=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount ? "0.01" : "1"}
                      step=${this._discount?.requirementType === DiscountRequirementType.MinimumPurchaseAmount ? getCurrencyStep(this._currencyCode) : "1"}
                      ?disabled=${!canWrite}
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

      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_usageLimits", "Usage Limits")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_totalUsageLimit", "Total usage limit")}
            description=${localizeTerm(this, "merchelloDiscounts_totalUsageLimitDescription", "Leave empty for unlimited uses")}>
            <uui-input
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_totalUsageLimit", "Total usage limit")}
              type="number"
              min="1"
              step="1"
              ?disabled=${!canWrite}
              .value=${String(this._discount?.totalUsageLimit ?? "")}
              @input=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value.trim();
                const parsed = val === "" ? null : parseInt(val, 10);
                this._handleInputChange("totalUsageLimit", parsed !== null && Number.isFinite(parsed) ? parsed : null);
              }}
              placeholder=${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
            ></uui-input>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_perCustomerLimit", "Per customer limit")}
            description=${localizeTerm(this, "merchelloDiscounts_perCustomerLimitDescription", "Max uses per customer")}>
            <uui-input
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_perCustomerUsageLimit", "Per customer usage limit")}
              type="number"
              min="1"
              step="1"
              ?disabled=${!canWrite}
              .value=${String(this._discount?.perCustomerUsageLimit ?? "")}
              @input=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value.trim();
                const parsed = val === "" ? null : parseInt(val, 10);
                this._handleInputChange("perCustomerUsageLimit", parsed !== null && Number.isFinite(parsed) ? parsed : null);
              }}
              placeholder=${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
            ></uui-input>
          </umb-property-layout>

          ${this._discount?.category === DiscountCategory.BuyXGetY
            ? html`
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloDiscounts_perOrderLimit", "Per order limit")}
                  description=${localizeTerm(this, "merchelloDiscounts_perOrderLimitDescription", "Max times per order (for Buy X Get Y)")}>
                  <uui-input
                    slot="editor"
                    label=${localizeTerm(this, "merchelloDiscounts_perOrderUsageLimit", "Per order usage limit")}
                    type="number"
                    min="1"
                    step="1"
                    ?disabled=${!canWrite}
                    .value=${String(this._discount?.perOrderUsageLimit ?? "")}
                    @input=${(e: Event) => {
                      const val = (e.target as HTMLInputElement).value.trim();
                      const parsed = val === "" ? null : parseInt(val, 10);
                      this._handleInputChange("perOrderUsageLimit", parsed !== null && Number.isFinite(parsed) ? parsed : null);
                    }}
                    placeholder=${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
                  ></uui-input>
                </umb-property-layout>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderCombinationsTab(): unknown {
    const canWrite = this._canWrite;
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_discountCombinations", "Discount Combinations")}>
        <p class="box-description">
          ${localizeTerm(
            this,
            "merchelloDiscounts_combinationsDescription",
            "Choose which other discount types can be used together with this discount. Combination rules are symmetric: both discounts must allow combining with each other's type.",
          )}
        </p>
        <div class="checkbox-group">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloDiscounts_combineProductDiscounts", "Can combine with product discounts")}
            .checked=${this._discount?.canCombineWithProductDiscounts ?? false}
            ?disabled=${!canWrite}
            @change=${(e: Event) =>
              this._handleInputChange("canCombineWithProductDiscounts", (e.target as HTMLInputElement).checked)}
          >
            ${localizeTerm(this, "merchelloDiscounts_combineProductDiscounts", "Can combine with product discounts")}
          </uui-checkbox>

          <uui-checkbox
            label=${localizeTerm(this, "merchelloDiscounts_combineOrderDiscounts", "Can combine with order discounts")}
            .checked=${this._discount?.canCombineWithOrderDiscounts ?? false}
            ?disabled=${!canWrite}
            @change=${(e: Event) =>
              this._handleInputChange("canCombineWithOrderDiscounts", (e.target as HTMLInputElement).checked)}
          >
            ${localizeTerm(this, "merchelloDiscounts_combineOrderDiscounts", "Can combine with order discounts")}
          </uui-checkbox>

          <uui-checkbox
            label=${localizeTerm(this, "merchelloDiscounts_combineShippingDiscounts", "Can combine with shipping discounts")}
            .checked=${this._discount?.canCombineWithShippingDiscounts ?? false}
            ?disabled=${!canWrite}
            @change=${(e: Event) =>
              this._handleInputChange("canCombineWithShippingDiscounts", (e.target as HTMLInputElement).checked)}
          >
            ${localizeTerm(this, "merchelloDiscounts_combineShippingDiscounts", "Can combine with shipping discounts")}
          </uui-checkbox>
        </div>
      </uui-box>

      ${this._discount?.category !== DiscountCategory.FreeShipping
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloDiscounts_taxCalculation", "Tax Calculation")}>
              <p class="box-description">
                ${localizeTerm(
                  this,
                  "merchelloDiscounts_taxCalculationDescription",
                  "Choose how the discount is calculated in relation to tax.",
                )}
              </p>
              <div class="checkbox-group">
                <uui-checkbox
                  label=${localizeTerm(this, "merchelloDiscounts_applyAfterTax", "Calculate discount on total including tax")}
                  .checked=${this._discount?.applyAfterTax ?? false}
                  ?disabled=${!canWrite}
                  @change=${(e: Event) =>
                    this._handleInputChange("applyAfterTax", (e.target as HTMLInputElement).checked)}
                >
                  ${localizeTerm(this, "merchelloDiscounts_applyAfterTax", "Calculate discount on total including tax")}
                </uui-checkbox>
                <small>
                  ${localizeTerm(
                    this,
                    "merchelloDiscounts_applyAfterTaxHint",
                    "When enabled, customers see the discount as a percentage/amount off their total (including tax). The system will correctly calculate the pre-tax adjustment for accounting purposes.",
                  )}
                </small>
              </div>
            </uui-box>
          `
        : nothing}

      <uui-box headline=${localizeTerm(this, "merchelloCommon_priority", "Priority")}>
        ${this._discountSelectionMode === "BestDiscountWins"
          ? html`
              <p class="box-description">
                <strong>${localizeTerm(this, "merchelloDiscounts_bestDiscountWinsActive", "Store mode: Best Discount Wins.")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloDiscounts_bestDiscountWinsHint",
                  "Non-combinable discounts compete by highest customer savings; Priority acts as the tie-breaker and sequential calculation order within a winning combination.",
                )}
              </p>
            `
          : html`
              <p class="box-description">
                ${localizeTerm(
                  this,
                  "merchelloDiscounts_priorityBoxDescription",
                  "Lower numbers have higher priority. When multiple discounts apply, higher priority discounts are calculated first.",
                )}
              </p>
            `}
        <umb-property-layout
          label=${localizeTerm(this, "merchelloCommon_priority", "Priority")}
          description=${localizeTerm(
            this,
            "merchelloDiscounts_priorityFieldDescription",
            "When discounts cannot be combined (based on the settings above), only the discount with the lowest priority number will be applied.",
          )}>
          <uui-input
            slot="editor"
            label=${localizeTerm(this, "merchelloCommon_priority", "Priority")}
            type="number"
            min="0"
            step="1"
            ?disabled=${!canWrite}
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
    const canWrite = this._canWrite;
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
      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_activeDates", "Active Dates")}>
        <div class="schedule-form">
          <umb-property-layout label=${localizeTerm(this, "merchelloDiscounts_startDate", "Start Date")} ?mandatory=${true}>
            <input
              slot="editor"
              aria-label=${localizeTerm(this, "merchelloDiscounts_startDate", "Start Date")}
              type="datetime-local"
              ?disabled=${!canWrite}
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
            label=${localizeTerm(this, "merchelloDiscounts_endDate", "End Date")}
            description=${localizeTerm(this, "merchelloDiscounts_endDateDescription", "Leave empty for no end date")}
            ?invalid=${this._validationErrors.has("endsAt")}>
            <div slot="editor">
              <input
                aria-label=${localizeTerm(this, "merchelloDiscounts_endDate", "End Date")}
                type="datetime-local"
                ?disabled=${!canWrite}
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
    const canWrite = this._canWrite;
    const isBuyXGetY = this._discount?.category === DiscountCategory.BuyXGetY;
    return html`
      <uui-box
        headline=${isBuyXGetY
          ? localizeTerm(this, "merchelloDiscounts_productExclusions", "Product Exclusions")
          : localizeTerm(this, "merchelloDiscounts_productTargeting", "Product Targeting")}>
        <merchello-target-rule-builder
          .rules=${this._targetRules}
          ?readonly=${!canWrite}
          ?exclusionsOnly=${isBuyXGetY}
          @rules-change=${this._handleTargetRulesChange}
        ></merchello-target-rule-builder>
      </uui-box>
    `;
  }

  private _renderEligibilityTab(): unknown {
    const canWrite = this._canWrite;
    const channelOptions: Array<{ value: string; label: string }> = [
      { value: "web", label: localizeTerm(this, "merchelloDiscounts_channelWeb", "Web Storefront") },
      { value: "ucp", label: localizeTerm(this, "merchelloDiscounts_channelUcp", "UCP / Agentic Commerce") },
      { value: "draft", label: localizeTerm(this, "merchelloDiscounts_channelDraft", "Draft Orders / B2B Quotes") },
      { value: "api", label: localizeTerm(this, "merchelloDiscounts_channelApi", "Headless / API") },
      { value: "pos", label: localizeTerm(this, "merchelloDiscounts_channelPos", "Point of Sale (POS)") },
      { value: "mobile", label: localizeTerm(this, "merchelloDiscounts_channelMobile", "Mobile App") },
    ];
    const selectedChannels = this._discount?.allowedChannels ?? [];
    const selectedMarketIds = this._discount?.allowedMarketIds ?? [];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_customerEligibility", "Customer Eligibility")}>
        <merchello-eligibility-rule-builder
          .rules=${this._eligibilityRules}
          ?readonly=${!canWrite}
          @rules-change=${this._handleEligibilityRulesChange}
        ></merchello-eligibility-rule-builder>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloDiscounts_orderAndScopeEligibility", "Order, Channel & Market Restrictions")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_firstOrderOnlyLabel", "First-order customers only")}
            description=${localizeTerm(
              this,
              "merchelloDiscounts_firstOrderOnlyDescription",
              "Only allow shoppers with no prior non-cancelled orders (checked by customer account and normalized email address).",
            )}>
            <uui-toggle
              slot="editor"
              label=${localizeTerm(this, "merchelloDiscounts_firstOrderOnlyLabel", "First-order customers only")}
              .checked=${Boolean(this._discount?.firstOrderOnly)}
              ?disabled=${!canWrite}
              @change=${(e: Event) =>
                this._handleInputChange("firstOrderOnly", (e.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloDiscounts_firstOrderOnlyLabel", "First-order customers only")}</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloDiscounts_allowedChannelsLabel", "Allowed Sales Channels")}
            description=${localizeTerm(
              this,
              "merchelloDiscounts_allowedChannelsDescription",
              "Leave all unchecked to allow this discount across all channels.",
            )}>
            <div slot="editor" class="checkbox-group">
              ${channelOptions.map(
                (ch) => html`
                  <uui-checkbox
                    label=${ch.label}
                    .checked=${selectedChannels.some((c) => c.toLowerCase() === ch.value)}
                    ?disabled=${!canWrite}
                    @change=${(e: Event) => {
                      const checked = (e.target as HTMLInputElement).checked;
                      const next = checked
                        ? [...new Set([...selectedChannels, ch.value])]
                        : selectedChannels.filter((c) => c.toLowerCase() !== ch.value);
                      this._handleInputChange("allowedChannels", next.length > 0 ? next : null);
                    }}>
                    ${ch.label}
                  </uui-checkbox>
                `,
              )}
            </div>
          </umb-property-layout>

          ${this._markets.length > 0
            ? html`
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloDiscounts_allowedMarketsLabel", "Allowed Markets")}
                  description=${localizeTerm(
                    this,
                    "merchelloDiscounts_allowedMarketsDescription",
                    "Leave all unchecked to allow this discount in all markets.",
                  )}>
                  <div slot="editor" class="checkbox-group">
                    ${this._markets.map(
                      (market) => html`
                        <uui-checkbox
                          label=${`${market.name} (${market.currencyCode})`}
                          .checked=${selectedMarketIds.includes(market.id)}
                          ?disabled=${!canWrite}
                          @change=${(e: Event) => {
                            const checked = (e.target as HTMLInputElement).checked;
                            const next = checked
                              ? [...new Set([...selectedMarketIds, market.id])]
                              : selectedMarketIds.filter((id) => id !== market.id);
                            this._handleInputChange("allowedMarketIds", next.length > 0 ? next : null);
                          }}>
                          ${market.name} (${market.currencyCode})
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

  /**
   * Render the tabs with href-based routing
   */
  private _renderTabs(): unknown {
    const activeTab = this._getActiveTab();
    const targetsTabLabel =
      this._discount?.category === DiscountCategory.BuyXGetY
        ? localizeTerm(this, "merchelloDiscounts_tabExclusions", "Exclusions")
        : localizeTerm(this, "merchelloDiscounts_tabAppliesTo", "Applies To");

    return html`
      <uui-tab-group slot="header">
        <uui-tab
          label=${localizeTerm(this, "merchelloDiscounts_tabDetails", "Details")}
          href=${this._getTabHref("details")}
          ?active=${activeTab === "details"}>
          ${localizeTerm(this, "merchelloDiscounts_tabDetails", "Details")}
        </uui-tab>
        ${this._showTargetsTab()
          ? html`
              <uui-tab
                label=${targetsTabLabel}
                href=${this._getTabHref("targets")}
                ?active=${activeTab === "targets"}>
                ${targetsTabLabel}
              </uui-tab>
            `
          : nothing}
        <uui-tab
          label=${localizeTerm(this, "merchelloDiscounts_tabRequirements", "Requirements")}
          href=${this._getTabHref("requirements")}
          ?active=${activeTab === "requirements"}>
          ${localizeTerm(this, "merchelloDiscounts_tabRequirements", "Requirements")}
        </uui-tab>
        <uui-tab
          label=${localizeTerm(this, "merchelloDiscounts_tabEligibility", "Eligibility")}
          href=${this._getTabHref("eligibility")}
          ?active=${activeTab === "eligibility"}>
          ${localizeTerm(this, "merchelloDiscounts_tabEligibility", "Eligibility")}
        </uui-tab>
        <uui-tab
          label=${localizeTerm(this, "merchelloDiscounts_tabCombinations", "Combinations")}
          href=${this._getTabHref("combinations")}
          ?active=${activeTab === "combinations"}>
          ${localizeTerm(this, "merchelloDiscounts_tabCombinations", "Combinations")}
        </uui-tab>
        <uui-tab
          label=${localizeTerm(this, "merchelloDiscounts_tabSchedule", "Schedule")}
          href=${this._getTabHref("schedule")}
          ?active=${activeTab === "schedule"}>
          ${localizeTerm(this, "merchelloDiscounts_tabSchedule", "Schedule")}
        </uui-tab>
        <uui-tab
          label=${localizeTerm(this, "merchelloDiscounts_tabAdvanced", "Advanced")}
          href=${this._getTabHref("advanced")}
          ?active=${activeTab === "advanced"}>
          ${localizeTerm(this, "merchelloDiscounts_tabAdvanced", "Advanced")}
        </uui-tab>
        ${!this._isNew
          ? html`
              <uui-tab
                label=${localizeTerm(this, "merchelloDiscounts_tabPerformance", "Performance")}
                href=${this._getTabHref("performance")}
                ?active=${activeTab === "performance"}>
                ${localizeTerm(this, "merchelloDiscounts_tabPerformance", "Performance")}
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
              ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite)}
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
        <umb-body-layout headline=${localizeTerm(this, "merchelloCommon_discount", "Discount")}>
          <uui-box headline=${localizeTerm(this, "merchelloDiscounts_couldNotLoadOne", "Could not load discount")} class="load-error-box">
            <p class="error-message">
              ${this._loadError ?? localizeTerm(this, "merchelloDiscounts_notFoundMessage", "The requested discount could not be found.")}
            </p>
            <div class="load-error-actions">
              <uui-button look="secondary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${() => this.#workspaceContext?.reload()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
              <uui-button look="primary" label=${localizeTerm(this, "merchelloDiscounts_backToDiscounts", "Back to Discounts")} href=${getDiscountsListHref()}>
                ${localizeTerm(this, "merchelloDiscounts_backToDiscounts", "Back to Discounts")}
              </uui-button>
            </div>
          </uui-box>
        </umb-body-layout>
      `;
    }

    const statusLabel = localizeStatusLabel(this, this._discount.statusLabel, this._discount.statusColor);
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
          label=${localizeTerm(this, "merchelloDiscounts_backToDiscounts", "Back to Discounts")}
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
                        label=${localizeTerm(this, "merchelloCommon_deactivate", "Deactivate")}
                        ?disabled=${this._isTogglingStatus || this._isSaving}
                        @click=${this._handleDeactivate}
                      >
                        ${localizeTerm(this, "merchelloCommon_deactivate", "Deactivate")}
                      </uui-button>
                    `
                  : html`
                      <uui-button
                        look="secondary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloCommon_activate", "Activate")}
                        ?disabled=${this._isTogglingStatus || this._isSaving}
                        @click=${this._handleActivate}
                      >
                        ${localizeTerm(this, "merchelloCommon_activate", "Activate")}
                      </uui-button>
                    `}
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                  ?disabled=${this._isTogglingStatus || this._isSaving}
                  @click=${this._handleDelete}>
                  ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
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
                  label=${this._isNew ? localizeTerm(this, "merchelloCommon_create", "Create") : localizeTerm(this, "merchelloCommon_save", "Save")}
                  ?disabled=${this._isSaving}
                  @click=${this._handleSave}
                >
                  ${this._isSaving
                    ? this._isNew
                      ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
                      : localizeTerm(this, "merchelloCommon_saving", "Saving...")
                    : this._isNew
                      ? localizeTerm(this, "merchelloCommon_create", "Create")
                      : localizeTerm(this, "merchelloCommon_save", "Save")}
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
      margin-inline-end: var(--uui-size-space-2);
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
      padding-inline-end: var(--uui-size-layout-1);
    }

    .loading {
      display: flex;
      justify-content: center;
      align-items: center;
      padding: var(--uui-size-layout-2);
    }

    .detail-layout {
      display: grid;
      grid-template-columns: minmax(0, 1fr) 320px;
      gap: var(--uui-size-layout-1);
      padding: var(--uui-size-layout-1);
      box-sizing: border-box;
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
      min-width: 0;
    }

    .tab-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      min-width: 0;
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

    .bulk-pool-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-inline-start: 4px solid var(--uui-color-interactive);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      font-size: var(--uui-type-small-size);
      line-height: 1.45;
    }

    .bulk-pool-callout uui-icon {
      color: var(--uui-color-interactive);
      flex-shrink: 0;
      margin-top: 2px;
    }

    .bulk-pool-callout-body {
      display: flex;
      flex-direction: column;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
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
      min-width: 0;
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
