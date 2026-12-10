import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import type { MerchelloUpsellsWorkspaceContext } from "@upsells/contexts/upsells-workspace.context.js";
import type {
  UpsellDetailDto,
  CreateUpsellDto,
  UpdateUpsellDto,
  UpsellTriggerRuleDto,
  UpsellRecommendationRuleDto,
  UpsellEligibilityRuleDto,
  UpsellPerformanceDto,
  UpsellDisplayStylesDto,
} from "@upsells/types/upsell.types.js";
import {
  UpsellStatus,
  UpsellDisplayLocation,
  UpsellSortBy,
  CheckoutUpsellMode,
  UpsellTriggerType,
} from "@upsells/types/upsell.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import {
  navigateToUpsellsList,
  getUpsellsListHref,
  replaceToUpsellDetail,
} from "@shared/utils/navigation.js";
import "@upsells/components/trigger-rule-builder.element.js";
import "@upsells/components/recommendation-rule-builder.element.js";
import "@upsells/components/eligibility-rule-builder.element.js";
import { MERCHELLO_UPSELL_STYLE_MODAL } from "@upsells/modals/upsell-style-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import {
  getActiveBackofficeLocale,
  localizeStatusLabel,
  localizeTerm,
} from "@localization/utils/localize.js";

const UTC_OFFSET_REGEX = /(?:[zZ]|[+-]\d{2}:\d{2})$/;
const DATE_ONLY_REGEX = /^(\d{4})-(\d{2})-(\d{2})$/;

type PerformanceDateRange = "all" | "7d" | "30d" | "90d";

function normalizeUtcIsoString(value: string): string {
  const trimmed = value.trim();
  if (!trimmed) return trimmed;
  return UTC_OFFSET_REGEX.test(trimmed) ? trimmed : `${trimmed}Z`;
}

function formatDateOnlyLocal(dateStr: string, locale?: string): string {
  const match = DATE_ONLY_REGEX.exec(dateStr.trim());
  if (match) {
    const year = Number(match[1]);
    const month = Number(match[2]);
    const day = Number(match[3]);
    return new Date(year, month - 1, day).toLocaleDateString(locale);
  }
  const parsed = new Date(normalizeUtcIsoString(dateStr));
  return Number.isNaN(parsed.getTime()) ? dateStr : parsed.toLocaleDateString(locale);
}

@customElement("merchello-upsell-detail")
export class MerchelloUpsellDetailElement extends UmbElementMixin(LitElement) {
  @state() private _upsell?: UpsellDetailDto;
  @state() private _isNew = true;
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _isSaving = false;
  @state() private _isTogglingStatus = false;
  @state() private _isDirty = false;
  @state() private _validationErrors: Map<string, string> = new Map();
  @state() private _triggerRules: UpsellTriggerRuleDto[] = [];
  @state() private _recommendationRules: UpsellRecommendationRuleDto[] = [];
  @state() private _eligibilityRules: UpsellEligibilityRuleDto[] = [];

  @state() private _performance?: UpsellPerformanceDto;
  @state() private _performanceLoading = false;
  @state() private _performanceError?: string;
  @state() private _performanceRange: PerformanceDateRange = "30d";

  @state() private _currencyCode = getCurrencyCode();
  @state() private _currencySymbol = getCurrencySymbol();

  @state() private _routes: UmbRoute[] = [];
  @state() private _routerPath?: string;
  @state() private _activePath = "";

  #workspaceContext?: MerchelloUpsellsWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #unsubscribeStoreSettings?: () => void;
  #perfRequestId = 0;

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
        this._upsell?.id ? `edit/upsells/${this._upsell.id}` : "edit/upsells/create",
    });
    this._initRoutes();

    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloUpsellsWorkspaceContext;
      if (!this.#workspaceContext) return;
      this.#workspaceContext.registerEditorBridge(
        (path, value) => this._applyAiFieldChange(path, value),
        () => this._handleWorkspaceSubmit(),
      );
      this._isNew = this.#workspaceContext.isNew;

      this.observe(this.#workspaceContext.isNewObservable, (isNew) => {
        this._isNew = isNew;
      }, "_isNew");

      this.observe(this.#workspaceContext.upsell, (upsell) => {
        const previousId = this._upsell?.id;
        this._upsell = upsell;
        this._triggerRules = upsell?.triggerRules ?? [];
        this._recommendationRules = upsell?.recommendationRules ?? [];
        this._eligibilityRules = upsell?.eligibilityRules ?? [];

        if (previousId !== upsell?.id) {
          this._isDirty = false;
          this._validationErrors.clear();
          this._performance = undefined;
          this._performanceError = undefined;
        }
        if (
          this._getActiveTab() === "performance" &&
          !this._isNew &&
          upsell?.id &&
          !this._performance &&
          !this._performanceLoading &&
          !this._performanceError
        ) {
          void this._loadPerformance();
        }
      }, "_upsell");

      this.observe(this.#workspaceContext.isLoading, (isLoading) => {
        this._isLoading = isLoading;
      }, "_isLoading");

      this.observe(this.#workspaceContext.error, (error) => {
        this._loadError = error;
      }, "_loadError");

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
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
    void getStoreSettings().then((settings) => {
      if (!this.isConnected) return;
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    this.#workspaceContext?.unregisterEditorBridge();
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("_upsell")) {
      this.#workspaceContext?.syncDraft(this._upsell);
    }
  }

  private _applyAiFieldChange(path: string, value: unknown): { success: boolean; error?: string } {
    if (!this._upsell) {
      return { success: false, error: "No upsell is loaded." };
    }
    const normalized = path.trim();
    switch (normalized) {
      case "name":
      case "heading":
        this._handleInputChange(normalized, typeof value === "string" ? value : "");
        return { success: true };
      case "description":
      case "message":
        this._handleInputChange(normalized, typeof value === "string" ? value : "");
        return { success: true };
      default:
        return { success: false, error: `Unsupported upsell field "${normalized}".` };
    }
  }

  private async _handleWorkspaceSubmit(): Promise<void> {
    const errorMessage = await this._handleSave();
    if (errorMessage) {
      throw new Error(errorMessage);
    }
  }

  private _initRoutes(): void {
    const stubComponent = (): HTMLElement => document.createElement("div");

    this._routes = [
      { path: "tab/details", component: stubComponent },
      { path: "tab/rules", component: stubComponent },
      { path: "tab/display", component: stubComponent },
      { path: "tab/eligibility", component: stubComponent },
      { path: "tab/schedule", component: stubComponent },
      { path: "tab/performance", component: stubComponent },
      { path: "", redirectTo: "tab/details" },
      { path: "**", redirectTo: "tab/details" },
    ];
  }

  private _getActiveTab(): string {
    if (this._activePath.includes("tab/rules")) return "rules";
    if (this._activePath.includes("tab/display")) return "display";
    if (this._activePath.includes("tab/eligibility")) return "eligibility";
    if (this._activePath.includes("tab/schedule")) return "schedule";
    if (this._activePath.includes("tab/performance")) return "performance";
    return "details";
  }

  private _getTabHref(tabName: string): string {
    if (!this._routerPath) return `tab/${tabName}`;
    let basePath = this._routerPath;
    if (!this._isNew && this._upsell?.id && basePath.endsWith("/create")) {
      basePath = `${basePath.slice(0, -"/create".length)}/${this._upsell.id}`;
    }
    return `${basePath}/tab/${tabName}`;
  }

  private _navigateToTab(tabName: string): void {
    const href = this._getTabHref(tabName);
    this._activePath = `tab/${tabName}`;
    if (this._routerPath) {
      window.history.replaceState({}, "", href);
    }
    this.requestUpdate();
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath;
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
    if (
      this._getActiveTab() === "performance" &&
      !this._isNew &&
      this._upsell?.id &&
      !this._performance &&
      !this._performanceLoading &&
      !this._performanceError
    ) {
      void this._loadPerformance();
    }
  }

  private _getHeadline(): string {
    if (this._isNew) return localizeTerm(this, "merchelloUpsells_createUpsell", "Create upsell");
    return this._upsell?.name ?? localizeTerm(this, "merchelloUpsells_editUpsell", "Edit upsell");
  }

  private _handleInputChange(field: keyof UpsellDetailDto, value: unknown): void {
    if (!this._upsell) return;
    const updated = { ...this._upsell, [field]: value };
    this._isDirty = true;
    this.#workspaceContext?.updateUpsell(updated);
    this._validationErrors.delete(field);
    this.requestUpdate();
  }

  private _handleCheckoutModeChange(mode: CheckoutUpsellMode): void {
    if (!this._upsell) return;
    let displayLocation = this._upsell.displayLocation;
    let autoAddToBasket = this._upsell.autoAddToBasket;
    let defaultChecked = this._upsell.defaultChecked;

    if (mode === CheckoutUpsellMode.PostPurchase) {
      displayLocation = displayLocation | UpsellDisplayLocation.Confirmation;
      autoAddToBasket = false;
      defaultChecked = false;
    } else if (mode !== CheckoutUpsellMode.OrderBump) {
      defaultChecked = false;
    }

    const updated: UpsellDetailDto = {
      ...this._upsell,
      checkoutMode: mode,
      displayLocation,
      autoAddToBasket,
      defaultChecked,
    };
    this._isDirty = true;
    this.#workspaceContext?.updateUpsell(updated);
    this._validationErrors.delete("checkoutMode");
    this._validationErrors.delete("displayLocation");
    this.requestUpdate();
  }

  private _validate(): { valid: boolean; firstErrorTab?: string } {
    this._validationErrors.clear();
    let firstErrorTab: string | undefined;

    const addError = (key: string, message: string, tab: string): void => {
      this._validationErrors.set(key, message);
      if (!firstErrorTab) firstErrorTab = tab;
    };

    if (!this._upsell?.name?.trim()) {
      addError("name", localizeTerm(this, "merchelloUpsells_validationNameRequired", "Name is required."), "details");
    }
    if (!this._upsell?.heading?.trim()) {
      addError("heading", localizeTerm(this, "merchelloUpsells_validationHeadingRequired", "Heading is required."), "details");
    }
    if (this._upsell && (!Number.isFinite(this._upsell.maxProducts) || this._upsell.maxProducts < 1 || this._upsell.maxProducts > 20)) {
      addError("maxProducts", localizeTerm(this, "merchelloUpsells_validationMaxProducts", "Max products must be between 1 and 20."), "display");
    }
    if (!this._upsell || this._upsell.displayLocation === UpsellDisplayLocation.None) {
      addError("displayLocation", localizeTerm(this, "merchelloUpsells_validationDisplayLocation", "Select at least one display location."), "display");
    } else if (
      this._upsell.checkoutMode === CheckoutUpsellMode.PostPurchase &&
      (this._upsell.displayLocation & UpsellDisplayLocation.Confirmation) === 0
    ) {
      addError(
        "checkoutMode",
        localizeTerm(
          this,
          "merchelloUpsells_validationPostPurchaseConfirmation",
          "Post-Purchase mode requires the Confirmation display location.",
        ),
        "display",
      );
    }

    for (let i = 0; i < this._triggerRules.length; i++) {
      const rule = this._triggerRules[i];
      if (
        rule.triggerType === UpsellTriggerType.MinimumCartValue ||
        rule.triggerType === UpsellTriggerType.MaximumCartValue
      ) {
        if (rule.value == null || !Number.isFinite(rule.value) || rule.value < 0) {
          addError(
            "triggerRules",
            localizeTerm(
              this,
              "merchelloUpsells_validationTriggerCartValue",
              "Trigger rule #%0% requires a cart value of 0 or greater.",
              i + 1,
            ),
            "rules",
          );
          break;
        }
      } else if (rule.triggerType === UpsellTriggerType.CartValueBetween) {
        if (rule.min == null || rule.max == null || !Number.isFinite(rule.min) || !Number.isFinite(rule.max)) {
          addError(
            "triggerRules",
            localizeTerm(
              this,
              "merchelloUpsells_validationTriggerCartMinMaxRequired",
              "Trigger rule #%0% requires both minimum and maximum cart values.",
              i + 1,
            ),
            "rules",
          );
          break;
        }
        if (rule.min < 0 || rule.max < 0) {
          addError(
            "triggerRules",
            localizeTerm(
              this,
              "merchelloUpsells_validationTriggerCartNegative",
              "Trigger rule #%0% cart values cannot be negative.",
              i + 1,
            ),
            "rules",
          );
          break;
        }
        if (rule.min > rule.max) {
          addError(
            "triggerRules",
            localizeTerm(
              this,
              "merchelloUpsells_validationTriggerCartRange",
              "Trigger rule #%0% minimum cart value cannot exceed maximum cart value.",
              i + 1,
            ),
            "rules",
          );
          break;
        }
      }
    }

    if (this._upsell?.startsAt && this._upsell?.endsAt) {
      const start = new Date(normalizeUtcIsoString(this._upsell.startsAt));
      const end = new Date(normalizeUtcIsoString(this._upsell.endsAt));
      if (!Number.isNaN(start.getTime()) && !Number.isNaN(end.getTime()) && end <= start) {
        addError("endsAt", localizeTerm(this, "merchelloUpsells_validationEndDateAfterStart", "End date must be after start date."), "schedule");
      }
    }

    this.requestUpdate();
    return { valid: this._validationErrors.size === 0, firstErrorTab };
  }

  private async _handleSave(): Promise<string | null> {
    if (this._isSaving) return localizeTerm(this, "merchelloUpsells_saveInProgress", "Save is already in progress.");

    const validation = this._validate();
    if (!this._upsell || !validation.valid) {
      if (validation.firstErrorTab && validation.firstErrorTab !== this._getActiveTab()) {
        this._navigateToTab(validation.firstErrorTab);
      }
      const firstMessage =
        Array.from(this._validationErrors.values())[0] ??
        localizeTerm(this, "merchelloUpsells_validationFixErrors", "Please fix the errors before saving.");
      this.#notificationContext?.peek("warning", {
        data: { headline: localizeTerm(this, "merchelloUpsells_validationFailed", "Validation failed"), message: firstMessage },
      });
      return Array.from(this._validationErrors.values()).join("; ") || firstMessage;
    }

    this.#workspaceContext?.setIsSaving(true);

    if (this._isNew) {
      const createDto: CreateUpsellDto = {
        name: this._upsell.name.trim(),
        description: this._upsell.description?.trim() || undefined,
        heading: this._upsell.heading.trim(),
        message: this._upsell.message?.trim() || undefined,
        displayLocation: this._upsell.displayLocation,
        checkoutMode: this._upsell.checkoutMode,
        defaultChecked: this._upsell.defaultChecked,
        autoAddToBasket: this._upsell.autoAddToBasket,
        sortBy: this._upsell.sortBy,
        maxProducts: this._upsell.maxProducts,
        suppressIfInCart: this._upsell.suppressIfInCart,
        priority: this._upsell.priority,
        startsAt: this._upsell.startsAt,
        endsAt: this._upsell.endsAt || undefined,
        timezone: this._upsell.timezone?.trim() || undefined,
        displayStyles: this._upsell.displayStyles,
        triggerRules: this._triggerRules.map((r) => ({
          triggerType: r.triggerType,
          triggerIds: r.triggerIds,
          value: r.value,
          min: r.min,
          max: r.max,
          extractFilterIds: r.extractFilterIds,
        })),
        recommendationRules: this._recommendationRules.map((r) => ({
          recommendationType: r.recommendationType,
          recommendationIds: r.recommendationIds,
          matchTriggerFilters: r.matchTriggerFilters,
          matchFilterIds: r.matchFilterIds,
        })),
        eligibilityRules: this._eligibilityRules.map((r) => ({
          eligibilityType: r.eligibilityType,
          eligibilityIds: r.eligibilityIds,
        })),
      };

      const { data, error } = await MerchelloApi.createUpsell(createDto);
      if (!this.isConnected) return null;
      this.#workspaceContext?.setIsSaving(false);

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloUpsells_createFailed", "Failed to create upsell"), message: error.message },
        });
        return error.message;
      }

      if (data) {
        this._isDirty = false;
        this.#workspaceContext?.updateUpsell(data);
        this._isNew = false;
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloUpsells_createdHeadline", "Upsell created"),
            message: localizeTerm(this, "merchelloUpsells_createdMessage", "%0% has been created", data.name),
          },
        });
        replaceToUpsellDetail(data.id);
      }
      return null;
    } else {
      const updateDto: UpdateUpsellDto = {
        name: this._upsell.name.trim(),
        description: this._upsell.description ?? "",
        heading: this._upsell.heading.trim(),
        message: this._upsell.message ?? "",
        displayLocation: this._upsell.displayLocation,
        checkoutMode: this._upsell.checkoutMode,
        defaultChecked: this._upsell.defaultChecked,
        autoAddToBasket: this._upsell.autoAddToBasket,
        sortBy: this._upsell.sortBy,
        maxProducts: this._upsell.maxProducts,
        suppressIfInCart: this._upsell.suppressIfInCart,
        priority: this._upsell.priority,
        startsAt: this._upsell.startsAt,
        endsAt: this._upsell.endsAt || undefined,
        clearEndsAt: !this._upsell.endsAt,
        timezone: this._upsell.timezone ?? "",
        displayStyles: this._upsell.displayStyles ?? null,
        clearDisplayStyles: !this._upsell.displayStyles,
        triggerRules: this._triggerRules.map((r) => ({
          triggerType: r.triggerType,
          triggerIds: r.triggerIds,
          value: r.value,
          min: r.min,
          max: r.max,
          extractFilterIds: r.extractFilterIds,
        })),
        recommendationRules: this._recommendationRules.map((r) => ({
          recommendationType: r.recommendationType,
          recommendationIds: r.recommendationIds,
          matchTriggerFilters: r.matchTriggerFilters,
          matchFilterIds: r.matchFilterIds,
        })),
        eligibilityRules: this._eligibilityRules.map((r) => ({
          eligibilityType: r.eligibilityType,
          eligibilityIds: r.eligibilityIds,
        })),
      };

      const { data, error } = await MerchelloApi.updateUpsell(this._upsell.id, updateDto);
      if (!this.isConnected) return null;
      this.#workspaceContext?.setIsSaving(false);

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloUpsells_updateFailed", "Failed to update upsell"), message: error.message },
        });
        return error.message;
      }

      if (data) {
        this._isDirty = false;
        this.#workspaceContext?.updateUpsell(data);
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloUpsells_savedHeadline", "Upsell saved"),
            message: localizeTerm(this, "merchelloUpsells_savedMessage", "%0% has been updated", data.name),
          },
        });
      }
      return null;
    }
  }

  private async _handleBackClick(e: Event): Promise<void> {
    if (!this._isDirty || !this.#modalManager) return;
    e.preventDefault();
    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloUpsells_unsavedChangesHeadline", "Unsaved changes"),
        content: localizeTerm(
          this,
          "merchelloUpsells_unsavedChangesContent",
          "You have unsaved changes. Leave this upsell without saving?",
        ),
        confirmLabel: localizeTerm(this, "merchelloUpsells_leave", "Leave"),
        color: "danger",
      },
    });
    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }
    this._isDirty = false;
    navigateToUpsellsList();
  }

  private async _handleDelete(): Promise<void> {
    if (!this._upsell?.id || this._isTogglingStatus || this._isSaving) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloUpsells_deleteHeadline", "Delete Upsell"),
        content: localizeTerm(
          this,
          "merchelloUpsells_deleteConfirm",
          "Delete \"%0%\" permanently. This action cannot be undone.",
          this._upsell.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.isConnected) return;

    this._isTogglingStatus = true;
    const { error } = await MerchelloApi.deleteUpsell(this._upsell.id);
    if (!this.isConnected) return;
    this._isTogglingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloUpsells_deleteFailed", "Failed to delete upsell"), message: error.message },
      });
      return;
    }

    this._isDirty = false;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloUpsells_deletedHeadline", "Upsell deleted"),
        message: localizeTerm(this, "merchelloUpsells_deletedMessage", "%0% has been deleted", this._upsell.name),
      },
    });
    navigateToUpsellsList();
  }

  private async _handleActivate(): Promise<void> {
    if (!this._upsell?.id || this._isTogglingStatus || this._isSaving) return;

    this._isTogglingStatus = true;
    const { data, error } = await MerchelloApi.activateUpsell(this._upsell.id);
    if (!this.isConnected) return;
    this._isTogglingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloUpsells_activateFailed", "Failed to activate upsell"), message: error.message },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateUpsell(data);
      const statusMessage =
        data.status === UpsellStatus.Scheduled
          ? localizeTerm(
              this,
              "merchelloUpsells_activatedScheduledMessage",
              "%0% is scheduled to activate at its start date",
              data.name,
            )
          : data.status === UpsellStatus.Expired
            ? localizeTerm(
                this,
                "merchelloUpsells_activatedExpiredMessage",
                "%0% has an end date in the past and is currently expired",
                data.name,
              )
            : localizeTerm(this, "merchelloUpsells_activatedMessage", "%0% is now active", data.name);
      this.#notificationContext?.peek(data.status === UpsellStatus.Expired ? "warning" : "positive", {
        data: { headline: localizeTerm(this, "merchelloUpsells_statusUpdatedHeadline", "Upsell status updated"), message: statusMessage },
      });
    }
  }

  private async _handleDeactivate(): Promise<void> {
    if (!this._upsell?.id || this._isTogglingStatus || this._isSaving) return;

    this._isTogglingStatus = true;
    const { data, error } = await MerchelloApi.deactivateUpsell(this._upsell.id);
    if (!this.isConnected) return;
    this._isTogglingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloUpsells_deactivateFailed", "Failed to deactivate upsell"), message: error.message },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateUpsell(data);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_deactivatedHeadline", "Upsell deactivated"),
          message: localizeTerm(this, "merchelloUpsells_deactivatedMessage", "%0% has been disabled", data.name),
        },
      });
    }
  }

  private _handleTriggerRulesChange(e: CustomEvent<{ rules: UpsellTriggerRuleDto[] }>): void {
    this._triggerRules = e.detail.rules;
    this._validationErrors.delete("triggerRules");
    if (this._upsell) {
      this._isDirty = true;
      this.#workspaceContext?.updateUpsell({
        ...this._upsell,
        triggerRules: this._triggerRules,
      });
    }
  }

  private _handleRecommendationRulesChange(e: CustomEvent<{ rules: UpsellRecommendationRuleDto[] }>): void {
    this._recommendationRules = e.detail.rules;
    if (this._upsell) {
      this._isDirty = true;
      this.#workspaceContext?.updateUpsell({
        ...this._upsell,
        recommendationRules: this._recommendationRules,
      });
    }
  }

  private _handleEligibilityRulesChange(e: CustomEvent<{ rules: UpsellEligibilityRuleDto[] }>): void {
    this._eligibilityRules = e.detail.rules;
    if (this._upsell) {
      this._isDirty = true;
      this.#workspaceContext?.updateUpsell({
        ...this._upsell,
        eligibilityRules: this._eligibilityRules,
      });
    }
  }

  // ============================================
  // Tab Renderers
  // ============================================

  private _renderDetailsTab(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloUpsells_basicInformation", "Basic Information")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloCommon_name", "Name")}
            description=${localizeTerm(this, "merchelloUpsells_nameDescription", "Internal name for this upsell rule")}
            ?mandatory=${true}
            ?invalid=${this._validationErrors.has("name")}>
            <div slot="editor">
              <uui-input
                .value=${this._upsell?.name ?? ""}
                @input=${(e: Event) => this._handleInputChange("name", (e.target as HTMLInputElement).value)}
                label=${localizeTerm(this, "merchelloCommon_name", "Name")}
                placeholder=${localizeTerm(this, "merchelloUpsells_namePlaceholder", "e.g. Bed to Pillow Upsell")}
              ></uui-input>
              ${this._validationErrors.has("name")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("name")}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloCommon_description", "Description")}
            description=${localizeTerm(this, "merchelloUpsells_descriptionHelp", "Internal notes about this upsell rule")}>
            <uui-textarea
              slot="editor"
              .value=${this._upsell?.description ?? ""}
              @input=${(e: Event) => this._handleInputChange("description", (e.target as HTMLTextAreaElement).value)}
              label=${localizeTerm(this, "merchelloCommon_description", "Description")}
              placeholder=${localizeTerm(this, "merchelloUpsells_descriptionPlaceholder", "Optional internal description")}
            ></uui-textarea>
          </umb-property-layout>
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloUpsells_customerFacingContent", "Customer-Facing Content")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_heading", "Heading")}
            description=${localizeTerm(this, "merchelloUpsells_headingDescription", "Customer-facing heading shown with recommendations")}
            ?mandatory=${true}
            ?invalid=${this._validationErrors.has("heading")}>
            <div slot="editor">
              <uui-input
                .value=${this._upsell?.heading ?? ""}
                @input=${(e: Event) => this._handleInputChange("heading", (e.target as HTMLInputElement).value)}
                label=${localizeTerm(this, "merchelloUpsells_heading", "Heading")}
                placeholder=${localizeTerm(this, "merchelloUpsells_headingPlaceholder", "e.g. Complete your bedroom")}
              ></uui-input>
              ${this._validationErrors.has("heading")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("heading")}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_message", "Message")}
            description=${localizeTerm(this, "merchelloUpsells_messageDescription", "Optional customer-facing message")}>
            <uui-textarea
              slot="editor"
              .value=${this._upsell?.message ?? ""}
              @input=${(e: Event) => this._handleInputChange("message", (e.target as HTMLTextAreaElement).value)}
              label=${localizeTerm(this, "merchelloUpsells_message", "Message")}
              placeholder=${localizeTerm(this, "merchelloUpsells_messagePlaceholder", "e.g. Don't forget your pillows!")}
            ></uui-textarea>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloCommon_priority", "Priority")}
            description=${localizeTerm(this, "merchelloUpsells_priorityDescription", "Lower number = higher priority (0 = highest, default 1000)")}>
            <uui-input
              slot="editor"
              type="number"
              min="0"
              step="1"
              .value=${String(this._upsell?.priority ?? 1000)}
              @input=${(e: Event) => {
                const raw = (e.target as HTMLInputElement).value.trim();
                const parsed = raw === "" ? 1000 : parseInt(raw, 10);
                if (Number.isFinite(parsed) && parsed >= 0) {
                  this._handleInputChange("priority", parsed);
                }
              }}
              label=${localizeTerm(this, "merchelloCommon_priority", "Priority")}
            ></uui-input>
          </umb-property-layout>
        </div>
      </uui-box>
    `;
  }

  private _renderRulesTab(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloUpsells_triggerRulesHeadline", "WHEN basket contains (Trigger Rules)")}>
        <p class="rule-description">
          ${localizeTerm(
            this,
            "merchelloUpsells_triggerRulesDescription",
            "Define what must be in the customer's basket for this upsell to activate. Multiple triggers use OR logic.",
          )}
        </p>
        ${this._validationErrors.has("triggerRules")
          ? html`<div class="error-message banner-error" role="alert">${this._validationErrors.get("triggerRules")}</div>`
          : nothing}
        <merchello-upsell-trigger-rule-builder
          .rules=${this._triggerRules}
          @rules-change=${this._handleTriggerRulesChange}
        ></merchello-upsell-trigger-rule-builder>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloUpsells_recommendationRulesHeadline", "THEN recommend (Recommendation Rules)")}>
        <p class="rule-description">
          ${localizeTerm(
            this,
            "merchelloUpsells_recommendationRulesDescription",
            "Define which products to recommend when triggers match. Products from all rules form a combined pool.",
          )}
        </p>
        <merchello-upsell-recommendation-rule-builder
          .rules=${this._recommendationRules}
          @rules-change=${this._handleRecommendationRulesChange}
        ></merchello-upsell-recommendation-rule-builder>
      </uui-box>
    `;
  }

  private _renderDisplayTab(): unknown {
    const loc = this._upsell?.displayLocation ?? UpsellDisplayLocation.Checkout;
    const showCheckoutMode =
      (loc & (UpsellDisplayLocation.Checkout | UpsellDisplayLocation.Confirmation)) !== 0;
    const isOrderBump = this._upsell?.checkoutMode === CheckoutUpsellMode.OrderBump;
    const isPostPurchase = this._upsell?.checkoutMode === CheckoutUpsellMode.PostPurchase;
    const styledCount = this._countStyledSurfaces(this._upsell?.displayStyles);

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloUpsells_displayLocations", "Display Locations")}>
        <p class="rule-description">${localizeTerm(this, "merchelloUpsells_displayLocationsDescription", "Choose where this upsell should appear.")}</p>
        <div class="checkbox-group">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloUpsells_locationCheckout", "Checkout")}
            .checked=${!!(loc & UpsellDisplayLocation.Checkout)}
            @change=${(e: Event) => this._toggleDisplayLocation(UpsellDisplayLocation.Checkout, (e.target as HTMLInputElement).checked)}
          >${localizeTerm(this, "merchelloUpsells_locationCheckout", "Checkout")}</uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloUpsells_locationBasket", "Basket")}
            .checked=${!!(loc & UpsellDisplayLocation.Basket)}
            @change=${(e: Event) => this._toggleDisplayLocation(UpsellDisplayLocation.Basket, (e.target as HTMLInputElement).checked)}
          >${localizeTerm(this, "merchelloUpsells_locationBasket", "Basket")}</uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloUpsells_surfaceProductPage", "Product Page")}
            .checked=${!!(loc & UpsellDisplayLocation.ProductPage)}
            @change=${(e: Event) => this._toggleDisplayLocation(UpsellDisplayLocation.ProductPage, (e.target as HTMLInputElement).checked)}
          >${localizeTerm(this, "merchelloUpsells_surfaceProductPage", "Product Page")}</uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloCommon_email", "Email")}
            .checked=${!!(loc & UpsellDisplayLocation.Email)}
            @change=${(e: Event) => this._toggleDisplayLocation(UpsellDisplayLocation.Email, (e.target as HTMLInputElement).checked)}
          >${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloUpsells_locationConfirmation", "Confirmation")}
            .checked=${!!(loc & UpsellDisplayLocation.Confirmation)}
            @change=${(e: Event) => this._toggleDisplayLocation(UpsellDisplayLocation.Confirmation, (e.target as HTMLInputElement).checked)}
          >${localizeTerm(this, "merchelloUpsells_locationConfirmation", "Confirmation")}</uui-checkbox>
        </div>
        ${this._validationErrors.has("displayLocation")
          ? html`<div class="error-message" role="alert">${this._validationErrors.get("displayLocation")}</div>`
          : nothing}
      </uui-box>

      ${showCheckoutMode
        ? html`
          <uui-box headline=${localizeTerm(this, "merchelloUpsells_checkoutPostPurchaseMode", "Checkout & Post-Purchase Mode")}>
            <div class="form-grid">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloUpsells_displayMode", "Display mode")}
                description=${localizeTerm(
                  this,
                  "merchelloUpsells_displayModeDescription",
                  "Inline, Interstitial, and Order Bump appear during Checkout. Post-Purchase offers appear immediately after payment on the Confirmation flow.",
                )}
                ?invalid=${this._validationErrors.has("checkoutMode")}>
                <div slot="editor">
                  <uui-select
                    label=${localizeTerm(this, "merchelloUpsells_checkoutMode", "Checkout mode")}
                    .options=${[
                      { name: localizeTerm(this, "merchelloUpsells_modeInline", "Inline"), value: CheckoutUpsellMode.Inline, selected: this._upsell?.checkoutMode === CheckoutUpsellMode.Inline },
                      { name: localizeTerm(this, "merchelloUpsells_modeInterstitial", "Interstitial"), value: CheckoutUpsellMode.Interstitial, selected: this._upsell?.checkoutMode === CheckoutUpsellMode.Interstitial },
                      { name: localizeTerm(this, "merchelloUpsells_modeOrderBump", "Order Bump"), value: CheckoutUpsellMode.OrderBump, selected: this._upsell?.checkoutMode === CheckoutUpsellMode.OrderBump },
                      { name: localizeTerm(this, "merchelloUpsells_modePostPurchaseOption", "Post-Purchase (one-click after payment)"), value: CheckoutUpsellMode.PostPurchase, selected: this._upsell?.checkoutMode === CheckoutUpsellMode.PostPurchase },
                    ]}
                    @change=${(e: Event) => this._handleCheckoutModeChange((e.target as HTMLSelectElement).value as CheckoutUpsellMode)}
                  ></uui-select>
                  ${this._validationErrors.has("checkoutMode")
                    ? html`<div class="error-message" role="alert">${this._validationErrors.get("checkoutMode")}</div>`
                    : nothing}
                </div>
              </umb-property-layout>

              ${isOrderBump
                ? html`
                  <umb-property-layout
                    label=${localizeTerm(this, "merchelloUpsells_defaultChecked", "Default checked")}
                    description=${localizeTerm(
                      this,
                      "merchelloUpsells_defaultCheckedDescription",
                      "Pre-select the order bump checkbox when checkout loads (customers can uncheck it before paying)",
                    )}>
                    <uui-toggle
                      slot="editor"
                      .checked=${this._upsell?.defaultChecked ?? false}
                      @change=${(e: Event) => this._handleInputChange("defaultChecked", (e.target as HTMLInputElement).checked)}
                      label=${localizeTerm(this, "merchelloUpsells_defaultChecked", "Default checked")}>
                      <uui-visually-hidden>${localizeTerm(this, "merchelloUpsells_defaultChecked", "Default checked")}</uui-visually-hidden>
                    </uui-toggle>
                  </umb-property-layout>
                `
                : nothing}
            </div>
          </uui-box>
        `
        : nothing}

      <uui-box headline=${localizeTerm(this, "merchelloUpsells_styleCustomisation", "Style Customisation")}>
        <div class="style-config">
          <p class="rule-description">
            ${localizeTerm(
              this,
              "merchelloUpsells_styleCustomisationDescription",
              "Customise colours, borders, and backgrounds for each upsell surface and element. Default storefront styles are used when no overrides are set.",
            )}
          </p>
          <div class="style-actions">
            <uui-button look="secondary" label=${localizeTerm(this, "merchelloUpsells_customiseStyles", "Customise styles")} @click=${this._openStyleModal}>
              ${localizeTerm(this, "merchelloUpsells_customiseStyles", "Customise styles")}
            </uui-button>
            ${styledCount > 0
              ? html`
                  <span class="badge positive">
                    ${styledCount === 1
                      ? localizeTerm(this, "merchelloUpsells_surfacesCustomisedSingular", "%0% surface customised", styledCount)
                      : localizeTerm(this, "merchelloUpsells_surfacesCustomisedPlural", "%0% surfaces customised", styledCount)}
                  </span>
                `
              : html`<span class="badge default">${localizeTerm(this, "merchelloUpsells_usingDefaults", "Using defaults")}</span>`}
          </div>
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloUpsells_productDisplayBehaviour", "Product Display & Behaviour")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_sortBy", "Sort by")}
            description=${localizeTerm(this, "merchelloUpsells_sortByDescription", "How recommended products are ordered")}>
            <uui-select
              slot="editor"
              label=${localizeTerm(this, "merchelloUpsells_sortBy", "Sort by")}
              .options=${[
                { name: localizeTerm(this, "merchelloUpsells_sortByBestSeller", "Best Seller"), value: UpsellSortBy.BestSeller, selected: this._upsell?.sortBy === UpsellSortBy.BestSeller },
                { name: localizeTerm(this, "merchelloUpsells_sortByPriceLowToHigh", "Price: Low to High"), value: UpsellSortBy.PriceLowToHigh, selected: this._upsell?.sortBy === UpsellSortBy.PriceLowToHigh },
                { name: localizeTerm(this, "merchelloUpsells_sortByPriceHighToLow", "Price: High to Low"), value: UpsellSortBy.PriceHighToLow, selected: this._upsell?.sortBy === UpsellSortBy.PriceHighToLow },
                { name: localizeTerm(this, "merchelloCommon_name", "Name"), value: UpsellSortBy.Name, selected: this._upsell?.sortBy === UpsellSortBy.Name },
                { name: localizeTerm(this, "merchelloUpsells_sortByDateAdded", "Date Added"), value: UpsellSortBy.DateAdded, selected: this._upsell?.sortBy === UpsellSortBy.DateAdded },
                { name: localizeTerm(this, "merchelloUpsells_sortByRandom", "Random"), value: UpsellSortBy.Random, selected: this._upsell?.sortBy === UpsellSortBy.Random },
              ]}
              @change=${(e: Event) => this._handleInputChange("sortBy", (e.target as HTMLSelectElement).value)}
            ></uui-select>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_maxProducts", "Max products")}
            description=${localizeTerm(this, "merchelloUpsells_maxProductsDescription", "Maximum products to show (1 to 20, default 4)")}
            ?invalid=${this._validationErrors.has("maxProducts")}>
            <div slot="editor">
              <uui-input
                type="number"
                .value=${String(this._upsell?.maxProducts ?? 4)}
                @input=${(e: Event) => {
                  const raw = (e.target as HTMLInputElement).value.trim();
                  const parsed = parseInt(raw, 10);
                  if (Number.isFinite(parsed)) {
                    this._handleInputChange("maxProducts", parsed);
                  }
                }}
                label=${localizeTerm(this, "merchelloUpsells_maxProducts", "Max products")}
                min="1"
                max="20"
              ></uui-input>
              ${this._validationErrors.has("maxProducts")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("maxProducts")}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_suppressIfInCart", "Suppress if in cart")}
            description=${localizeTerm(this, "merchelloUpsells_suppressIfInCartDescription", "Don't show products already in the basket")}>
            <uui-toggle
              slot="editor"
              .checked=${this._upsell?.suppressIfInCart ?? true}
              @change=${(e: Event) => this._handleInputChange("suppressIfInCart", (e.target as HTMLInputElement).checked)}
              label=${localizeTerm(this, "merchelloUpsells_suppressIfInCart", "Suppress if in cart")}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloUpsells_suppressIfInCart", "Suppress if in cart")}</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_autoAddToBasket", "Auto-add to basket")}
            description=${isPostPurchase
              ? localizeTerm(
                  this,
                  "merchelloUpsells_autoAddUnavailablePostPurchase",
                  "Auto-add is unavailable for Post-Purchase offers (which run after payment).",
                )
              : localizeTerm(
                  this,
                  "merchelloUpsells_autoAddDescription",
                  "Automatically add matching recommendations when trigger items are added. Customers can remove auto-added items and they won't be re-added.",
                )}>
            <uui-toggle
              slot="editor"
              ?disabled=${isPostPurchase}
              .checked=${this._upsell?.autoAddToBasket ?? false}
              @change=${(e: Event) => this._handleInputChange("autoAddToBasket", (e.target as HTMLInputElement).checked)}
              label=${localizeTerm(this, "merchelloUpsells_autoAddToBasket", "Auto-add to basket")}>
              <uui-visually-hidden>${localizeTerm(this, "merchelloUpsells_autoAddToBasket", "Auto-add to basket")}</uui-visually-hidden>
            </uui-toggle>
          </umb-property-layout>
        </div>
      </uui-box>
    `;
  }

  private _toggleDisplayLocation(flag: number, checked: boolean): void {
    const current = this._upsell?.displayLocation ?? 0;
    const newValue = checked ? (current | flag) : (current & ~flag);
    this._handleInputChange("displayLocation", newValue);
    this._validationErrors.delete("checkoutMode");
  }

  private _countStyledSurfaces(displayStyles?: UpsellDisplayStylesDto): number {
    if (!displayStyles) return 0;

    const surfaces: Array<keyof UpsellDisplayStylesDto> = [
      "checkoutInline",
      "checkoutInterstitial",
      "orderBump",
      "postPurchase",
      "basket",
      "productPage",
      "email",
      "confirmation",
    ];

    return surfaces.filter((surface) => !!displayStyles[surface]).length;
  }

  private async _openStyleModal(): Promise<void> {
    if (!this.#modalManager || !this._upsell) return;

    const modal = this.#modalManager.open(this, MERCHELLO_UPSELL_STYLE_MODAL, {
      data: {
        styles: this._upsell.displayStyles,
        heading: this._upsell.heading,
        message: this._upsell.message,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected || !result) return;

    this._handleInputChange("displayStyles", result.styles ?? undefined);
  }

  private _renderEligibilityTab(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloUpsells_tabEligibility", "Eligibility")}>
        <p class="rule-description">${localizeTerm(this, "merchelloUpsells_eligibilityDescription", "Choose who can see this upsell. Multiple rules use OR logic.")}</p>
        <merchello-upsell-eligibility-rule-builder
          .rules=${this._eligibilityRules}
          @rules-change=${this._handleEligibilityRulesChange}
        ></merchello-upsell-eligibility-rule-builder>
      </uui-box>
    `;
  }

  private _formatLocalDateTimeForInput(isoString: string | null | undefined): string {
    if (!isoString) return "";
    const date = new Date(normalizeUtcIsoString(isoString));
    if (Number.isNaN(date.getTime())) return "";
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    const hours = String(date.getHours()).padStart(2, "0");
    const minutes = String(date.getMinutes()).padStart(2, "0");
    return `${year}-${month}-${day}T${hours}:${minutes}`;
  }

  private _renderScheduleTab(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloUpsells_tabSchedule", "Schedule")}>
        <div class="form-grid">
          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_startsAt", "Starts at")}
            description=${localizeTerm(this, "merchelloUpsells_startsAtDescription", "When this upsell becomes active")}>
            <uui-input
              slot="editor"
              type="datetime-local"
              .value=${this._formatLocalDateTimeForInput(this._upsell?.startsAt)}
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
              label=${localizeTerm(this, "merchelloUpsells_startsAt", "Starts at")}
            ></uui-input>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_endsAt", "Ends at")}
            description=${localizeTerm(this, "merchelloUpsells_endsAtDescription", "When this upsell expires (optional)")}
            ?invalid=${this._validationErrors.has("endsAt")}>
            <div slot="editor">
              <uui-input
                type="datetime-local"
                .value=${this._formatLocalDateTimeForInput(this._upsell?.endsAt)}
                @change=${(e: Event) => {
                  const val = (e.target as HTMLInputElement).value;
                  if (!val) {
                    this._handleInputChange("endsAt", undefined);
                    return;
                  }
                  const parsed = new Date(val);
                  if (!Number.isNaN(parsed.getTime())) {
                    this._handleInputChange("endsAt", parsed.toISOString());
                  }
                }}
                label=${localizeTerm(this, "merchelloUpsells_endsAt", "Ends at")}
              ></uui-input>
              ${this._validationErrors.has("endsAt")
                ? html`<div class="error-message" role="alert">${this._validationErrors.get("endsAt")}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloUpsells_timezone", "Timezone")}
            description=${localizeTerm(this, "merchelloUpsells_timezoneDescription", "Timezone for display purposes (optional)")}>
            <uui-input
              slot="editor"
              .value=${this._upsell?.timezone ?? ""}
              @input=${(e: Event) => this._handleInputChange("timezone", (e.target as HTMLInputElement).value)}
              label=${localizeTerm(this, "merchelloUpsells_timezone", "Timezone")}
              placeholder=${localizeTerm(this, "merchelloUpsells_timezonePlaceholder", "e.g. Europe/London")}
            ></uui-input>
          </umb-property-layout>
        </div>
      </uui-box>
    `;
  }

  private _getPerformanceDateBounds(): { startDate?: string; endDate?: string } {
    if (this._performanceRange === "all") return {};
    const days = this._performanceRange === "7d" ? 7 : this._performanceRange === "30d" ? 30 : 90;
    const end = new Date();
    const start = new Date();
    start.setDate(start.getDate() - (days - 1));
    start.setHours(0, 0, 0, 0);
    return {
      startDate: start.toISOString(),
      endDate: end.toISOString(),
    };
  }

  private _handlePerformanceRangeChange(e: Event): void {
    this._performanceRange = (e.target as HTMLSelectElement).value as PerformanceDateRange;
    void this._loadPerformance();
  }

  private async _loadPerformance(): Promise<void> {
    if (!this._upsell?.id) return;
    const requestId = ++this.#perfRequestId;
    this._performanceLoading = true;
    this._performanceError = undefined;

    const { startDate, endDate } = this._getPerformanceDateBounds();
    const { data, error } = await MerchelloApi.getUpsellPerformance(this._upsell.id, startDate, endDate);
    if (!this.isConnected || requestId !== this.#perfRequestId) return;
    this._performanceLoading = false;

    if (error) {
      this._performanceError = error.message;
      return;
    }
    this._performance = data ?? undefined;
  }

  private _renderPerformanceRangeControls(): unknown {
    return html`
      <div class="perf-toolbar">
        <uui-select
          class="perf-range-select"
          label=${localizeTerm(this, "merchelloUpsells_performanceDateRange", "Performance date range")}
          .options=${[
            { name: localizeTerm(this, "merchelloUpsells_rangeLast7Days", "Last 7 days"), value: "7d", selected: this._performanceRange === "7d" },
            { name: localizeTerm(this, "merchelloUpsells_rangeLast30Days", "Last 30 days"), value: "30d", selected: this._performanceRange === "30d" },
            { name: localizeTerm(this, "merchelloUpsells_rangeLast90Days", "Last 90 days"), value: "90d", selected: this._performanceRange === "90d" },
            { name: localizeTerm(this, "merchelloUpsells_rangeAllTime", "All time"), value: "all", selected: this._performanceRange === "all" },
          ]}
          @change=${this._handlePerformanceRangeChange}
        ></uui-select>
      </div>
    `;
  }

  private _renderPerformanceTab(): unknown {
    const activeLocale = getActiveBackofficeLocale(this);

    if (this._performanceLoading) {
      return html`
        ${this._renderPerformanceRangeControls()}
        <div class="loading"><uui-loader></uui-loader></div>
      `;
    }

    if (this._performanceError) {
      return html`
        ${this._renderPerformanceRangeControls()}
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_tabPerformance", "Performance")}>
          <p class="error-message">${this._performanceError}</p>
          <uui-button look="secondary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${this._loadPerformance}>
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </uui-box>
      `;
    }

    const p = this._performance;
    if (!p || (p.totalImpressions === 0 && p.totalClicks === 0 && p.totalConversions === 0)) {
      return html`
        ${this._renderPerformanceRangeControls()}
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_tabPerformance", "Performance")}>
          <p class="rule-description">
            ${localizeTerm(
              this,
              "merchelloUpsells_noPerformanceData",
              "No analytics data recorded for the selected period. Performance metrics will appear here once the upsell has been active and customers have interacted with it.",
            )}
          </p>
        </uui-box>
      `;
    }

    return html`
      ${this._renderPerformanceRangeControls()}

      <div class="perf-stats-grid">
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_impressions", "Impressions")}>
          <div class="stat-value">${formatNumber(p.totalImpressions)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloUpsells_totalViews", "Total views")}</div>
        </uui-box>
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_clicks", "Clicks")}>
          <div class="stat-value">${formatNumber(p.totalClicks)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloUpsells_ctrValue", "CTR: %0%", `${formatNumber(p.clickThroughRate, 1)}%`)}</div>
        </uui-box>
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_conversions", "Conversions")}>
          <div class="stat-value">${formatNumber(p.totalConversions)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloUpsells_rateValue", "Rate: %0%", `${formatNumber(p.conversionRate, 1)}%`)}</div>
        </uui-box>
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_revenue", "Revenue")}>
          <div class="stat-value">${formatCurrency(p.totalRevenue, this._currencyCode, this._currencySymbol)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloUpsells_avgValue", "Avg: %0%", formatCurrency(p.averageOrderValue, this._currencyCode, this._currencySymbol))}</div>
        </uui-box>
      </div>

      <uui-box headline=${localizeTerm(this, "merchelloUpsells_additionalMetrics", "Additional Metrics")}>
        <div class="metrics-list">
          <div class="metric-row">
            <span class="metric-label">${localizeTerm(this, "merchelloUpsells_uniqueCustomers", "Unique customers")}</span>
            <span class="metric-value">${formatNumber(p.uniqueCustomersCount)}</span>
          </div>
          ${p.firstImpression ? html`
            <div class="metric-row">
              <span class="metric-label">${localizeTerm(this, "merchelloUpsells_firstImpression", "First impression")}</span>
              <span class="metric-value">${new Date(normalizeUtcIsoString(p.firstImpression)).toLocaleDateString(activeLocale)}</span>
            </div>
          ` : nothing}
          ${p.lastConversion ? html`
            <div class="metric-row">
              <span class="metric-label">${localizeTerm(this, "merchelloUpsells_lastConversion", "Last conversion")}</span>
              <span class="metric-value">${new Date(normalizeUtcIsoString(p.lastConversion)).toLocaleDateString(activeLocale)}</span>
            </div>
          ` : nothing}
        </div>
      </uui-box>

      ${p.eventsByDate.length > 0 ? html`
        <uui-box headline=${localizeTerm(this, "merchelloUpsells_dailyBreakdown", "Daily Breakdown")}>
          <div class="events-table-wrapper">
            <uui-table>
              <uui-table-head>
                <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
                <uui-table-head-cell style="text-align: right;">${localizeTerm(this, "merchelloUpsells_impressions", "Impressions")}</uui-table-head-cell>
                <uui-table-head-cell style="text-align: right;">${localizeTerm(this, "merchelloUpsells_clicks", "Clicks")}</uui-table-head-cell>
                <uui-table-head-cell style="text-align: right;">${localizeTerm(this, "merchelloUpsells_conversions", "Conversions")}</uui-table-head-cell>
                <uui-table-head-cell style="text-align: right;">${localizeTerm(this, "merchelloUpsells_revenue", "Revenue")}</uui-table-head-cell>
              </uui-table-head>
              ${p.eventsByDate.map(
                (row) => html`
                  <uui-table-row>
                    <uui-table-cell>${formatDateOnlyLocal(row.date, activeLocale)}</uui-table-cell>
                    <uui-table-cell style="text-align: right;">${formatNumber(row.impressions)}</uui-table-cell>
                    <uui-table-cell style="text-align: right;">${formatNumber(row.clicks)}</uui-table-cell>
                    <uui-table-cell style="text-align: right;">${formatNumber(row.conversions)}</uui-table-cell>
                    <uui-table-cell style="text-align: right;">${formatCurrency(row.revenue, this._currencyCode, this._currencySymbol)}</uui-table-cell>
                  </uui-table-row>
                `
              )}
            </uui-table>
          </div>
        </uui-box>
      ` : nothing}
    `;
  }

  private _renderTabs(): unknown {
    const activeTab = this._getActiveTab();

    return html`
      <uui-tab-group slot="header">
        <uui-tab label=${localizeTerm(this, "merchelloUpsells_tabDetails", "Details")} href=${this._getTabHref("details")} ?active=${activeTab === "details"}>${localizeTerm(this, "merchelloUpsells_tabDetails", "Details")}</uui-tab>
        <uui-tab label=${localizeTerm(this, "merchelloUpsells_tabRules", "Rules")} href=${this._getTabHref("rules")} ?active=${activeTab === "rules"}>${localizeTerm(this, "merchelloUpsells_tabRules", "Rules")}</uui-tab>
        <uui-tab label=${localizeTerm(this, "merchelloUpsells_tabDisplay", "Display")} href=${this._getTabHref("display")} ?active=${activeTab === "display"}>${localizeTerm(this, "merchelloUpsells_tabDisplay", "Display")}</uui-tab>
        <uui-tab label=${localizeTerm(this, "merchelloUpsells_tabEligibility", "Eligibility")} href=${this._getTabHref("eligibility")} ?active=${activeTab === "eligibility"}>${localizeTerm(this, "merchelloUpsells_tabEligibility", "Eligibility")}</uui-tab>
        <uui-tab label=${localizeTerm(this, "merchelloUpsells_tabSchedule", "Schedule")} href=${this._getTabHref("schedule")} ?active=${activeTab === "schedule"}>${localizeTerm(this, "merchelloUpsells_tabSchedule", "Schedule")}</uui-tab>
        ${!this._isNew
          ? html`<uui-tab label=${localizeTerm(this, "merchelloUpsells_tabPerformance", "Performance")} href=${this._getTabHref("performance")} ?active=${activeTab === "performance"}>${localizeTerm(this, "merchelloUpsells_tabPerformance", "Performance")}</uui-tab>`
          : nothing}
      </uui-tab-group>
    `;
  }

  private _renderActiveTabContent(): unknown {
    const activeTab = this._getActiveTab();

    return html`
      ${activeTab === "details" ? this._renderDetailsTab() : nothing}
      ${activeTab === "rules" ? this._renderRulesTab() : nothing}
      ${activeTab === "display" ? this._renderDisplayTab() : nothing}
      ${activeTab === "eligibility" ? this._renderEligibilityTab() : nothing}
      ${activeTab === "schedule" ? this._renderScheduleTab() : nothing}
      ${activeTab === "performance" && !this._isNew ? this._renderPerformanceTab() : nothing}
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

    if (this._loadError || !this._upsell) {
      return html`
        <umb-body-layout headline=${localizeTerm(this, "merchelloUpsells_upsell", "Upsell")}>
          <uui-box headline=${localizeTerm(this, "merchelloUpsells_couldNotLoadOne", "Could not load upsell")} class="load-error-box">
            <p class="error-message">${this._loadError ?? localizeTerm(this, "merchelloUpsells_notFoundMessage", "The requested upsell could not be found.")}</p>
            <div class="load-error-actions">
              <uui-button look="secondary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${() => this.#workspaceContext?.reload()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
              <uui-button look="primary" label=${localizeTerm(this, "merchelloUpsells_backToUpsells", "Back to Upsells")} href=${getUpsellsListHref()}>
                ${localizeTerm(this, "merchelloUpsells_backToUpsells", "Back to Upsells")}
              </uui-button>
            </div>
          </uui-box>
        </umb-body-layout>
      `;
    }

    const statusLabel = localizeStatusLabel(this, this._upsell.statusLabel, this._upsell.statusColor);
    const statusColor = this._upsell.statusColor ?? "default";
    const canDeactivate =
      this._upsell.status === UpsellStatus.Active ||
      this._upsell.status === UpsellStatus.Scheduled;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <uui-button
          slot="header"
          compact
          href=${getUpsellsListHref()}
          label=${localizeTerm(this, "merchelloUpsells_backToUpsells", "Back to Upsells")}
          class="back-button"
          @click=${this._handleBackClick}>
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <div id="header" slot="header">
          <umb-icon name="icon-chart-curve"></umb-icon>
          <span class="headline">${this._getHeadline()}</span>
          ${!this._isNew
            ? html`<span class="badge ${statusColor}">${statusLabel}</span>`
            : nothing}
        </div>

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
                      >${localizeTerm(this, "merchelloCommon_deactivate", "Deactivate")}</uui-button>
                    `
                  : html`
                      <uui-button
                        look="secondary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloCommon_activate", "Activate")}
                        ?disabled=${this._isTogglingStatus || this._isSaving}
                        @click=${this._handleActivate}
                      >${localizeTerm(this, "merchelloCommon_activate", "Activate")}</uui-button>
                    `}
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                  ?disabled=${this._isTogglingStatus || this._isSaving}
                  @click=${this._handleDelete}
                >${localizeTerm(this, "merchelloCommon_delete", "Delete")}</uui-button>
              </div>
            `
          : nothing}

        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <div class="detail-layout">
            <div class="main-content">
              <div class="tab-content">
                ${this._renderActiveTabContent()}
              </div>
            </div>
          </div>
        </umb-body-layout>

        ${this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite)
          ? html`
              <umb-footer-layout slot="footer">
                <uui-button
                  slot="actions"
                  look="primary"
                  color="positive"
                  label=${this._isNew ? localizeTerm(this, "merchelloCommon_create", "Create") : localizeTerm(this, "merchelloCommon_save", "Save")}
                  ?disabled=${this._isSaving}
                  @click=${() => void this._handleSave()}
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

    .back-button {
      margin-inline-end: var(--uui-size-space-2);
    }

    umb-router-slot {
      display: none;
    }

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

    .headline {
      font-size: var(--uui-type-h4-size);
      font-weight: 700;
    }

    .header-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
      padding: var(--uui-size-space-4) 0;
      flex-wrap: wrap;
    }

    .detail-layout {
      display: flex;
      gap: var(--uui-size-layout-1);
      padding: var(--uui-size-layout-1);
    }

    .main-content {
      flex: 1;
      min-width: 0;
    }

    .tab-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .form-grid {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .checkbox-group {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-4);
    }

    .style-config {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .style-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .rule-description {
      color: var(--uui-color-text-alt);
      font-size: 0.9em;
      margin-top: 0;
      margin-bottom: var(--uui-size-space-4);
    }

    .error-message {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
      margin-top: var(--uui-size-space-1);
    }

    .banner-error {
      margin-bottom: var(--uui-size-space-3);
    }

    .load-error-box {
      margin: var(--uui-size-layout-1);
    }

    .load-error-actions {
      display: flex;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-4);
    }

    uui-input,
    uui-textarea,
    uui-select {
      width: 100%;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .perf-toolbar {
      display: flex;
      justify-content: flex-end;
    }

    .perf-range-select {
      width: auto;
      min-width: 180px;
    }

    .perf-stats-grid {
      display: grid;
      grid-template-columns: repeat(4, 1fr);
      gap: var(--uui-size-layout-1);
    }

    .stat-value {
      font-size: 2rem;
      font-weight: bold;
      color: var(--uui-color-text);
      margin-bottom: var(--uui-size-space-1);
    }

    .stat-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .metrics-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .metric-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-2) 0;
      border-bottom: 1px solid var(--uui-color-border);
    }

    .metric-row:last-child {
      border-bottom: none;
    }

    .metric-label {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .metric-value {
      font-weight: 600;
    }

    .events-table-wrapper {
      overflow-x: auto;
    }

    @media (max-width: 1024px) {
      .perf-stats-grid {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
    }

    @media (max-width: 768px) {
      #header {
        padding: var(--uui-size-space-3) 0;
      }

      .detail-layout {
        padding: var(--uui-size-space-3);
      }

      .style-actions {
        flex-wrap: wrap;
      }

      .checkbox-group {
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .perf-stats-grid {
        grid-template-columns: 1fr;
      }
    }
  `,
  ];
}

export default MerchelloUpsellDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upsell-detail": MerchelloUpsellDetailElement;
  }
}
