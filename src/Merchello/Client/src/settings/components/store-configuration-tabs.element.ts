import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  property,
  query,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UmbDataTypeDetailRepository } from "@umbraco-cms/backoffice/data-type";
import type { UmbPropertyDatasetElement, UmbPropertyValueData } from "@umbraco-cms/backoffice/property";
import { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import type {
  UmbPropertyEditorConfig,
  UmbPropertyEditorConfigCollection as UmbPropertyEditorConfigCollectionType,
} from "@umbraco-cms/backoffice/property-editor";
import {
  MerchelloApi,
  type CountryDto,
  type InvoiceNumberPreviewDto,
  type StoreConfigurationEmailSocialLinkDto,
} from "@api/merchello-api.js";
import type { EmailSmtpStatusDto } from "@email/types/email.types.js";
import {
  getDiscountsListHref,
  getEmailsListHref,
  getInventoryWaitlistHref,
  getOverviewDashboardHref,
  getProvidersViewHref,
  getStoresListHref,
  navigateToProviders,
  navigateToStoreSettings,
} from "@shared/utils/navigation.js";
import { refreshStoreSettings, requestMerchelloTreeReload } from "@api/store-settings.js";
import type { CurrencyDto, StoreModeValue } from "@setup/types/setup.types.js";
import type {
  RichTextEditorValue,
  SettingsTabKey,
  StoreConfigurationDto,
  StoreConfigurationBackInStockDto,
  StoreConfigurationMcpDto,
  StoreConfigurationReturnsDto,
  StoreConfigurationReviewsDto,
} from "@settings/types/store-configuration.types.js";
import {
  SELF_SAVING_TABS,
  isValidHttpsUrl,
  parseDecimalInRange,
  parseIntegerInRange,
  resolveSettingsTabParam,
} from "@settings/utils/store-configuration-validation.js";
import { acceptLiveSettings, buildSettingChanges, describeConflict } from "@settings/utils/setting-changes.js";
import { SettingConflictError } from "@settings/types/setting-conflict-error.js";
import { MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT } from "@settings/contexts/store-settings-area-workspace.context-token.js";
import type { MerchelloSettingsAreaWorkspaceContextBase } from "@settings/contexts/store-settings-area-workspaces.js";
import "@umbraco-cms/backoffice/tiptap";
import "@umbraco-cms/backoffice/imaging";
import "@settings/components/ucp-flow-tester.element.js";
import "@settings/components/custom-order-statuses-tab.element.js";
import "@settings/components/return-reasons-tab.element.js";
import "@settings/components/document-templates-tab.element.js";
import "@settings/components/config-sync-tab.element.js";
import "@mcp/components/mcp-settings-tab.element.js";
import type { MerchelloMcpSettingsTabElement } from "@mcp/components/mcp-settings-tab.element.js";
import { MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL } from "@mcp/modals/mcp-proposal-review-modal.token.js";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { calculateGrossVatPreview } from "@markets/types/market.types.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import {
  ALL_STORES_TOKEN,
  areAccessibleStoresLoaded,
  getAccessibleStores,
  getActiveStoreId,
  setActiveStore,
} from "@stores/services/active-store.store.js";
import { formatStoreModeLabel } from "@stores/types/store.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

type CheckoutColorField = "headerBackgroundColor" | "primaryColor" | "accentColor" | "backgroundColor" | "textColor" | "errorColor";
type EmailThemeColorField = "primaryColor" | "textColor" | "backgroundColor" | "secondaryTextColor" | "contentBackgroundColor";
type UcpToggleField =
  | "capabilityCheckout"
  | "capabilityOrder"
  | "capabilityCart"
  | "capabilityIdentityLinking"
  | "capabilityCatalogSearch"
  | "capabilityCatalogLookup"
  | "extensionDiscount"
  | "extensionFulfillment"
  | "extensionBuyerConsent"
  | "extensionAp2Mandates";

const UCP_TOGGLE_DEFAULTS: Record<UcpToggleField, boolean> = {
  capabilityCheckout: true,
  capabilityOrder: true,
  capabilityCart: false,
  capabilityIdentityLinking: false,
  capabilityCatalogSearch: false,
  capabilityCatalogLookup: false,
  extensionDiscount: true,
  extensionFulfillment: true,
  extensionBuyerConsent: false,
  extensionAp2Mandates: false,
};

const handledDeepLinkProposalIds = new Set<string>();

type NumericFieldKey =
  | "priceFreezeDurationMinutes"
  | "backInStockMinimumAvailableStock"
  | "backInStockNotificationBatchSize"
  | "backInStockMaxNotificationsPerRun"
  | "backInStockExpireAfterDays"
  | "backInStockFinishedRetentionDays"
  | "returnsWindowDays"
  | "returnsRestockingFeePercentage"
  | "reviewsMaxPhotosPerReview"
  | "reviewsMaxPhotoSizeMb"
  | "reviewsInvitationDelayDays"
  | "reviewsReminderDelayDays";

interface SettingsValidationIssue {
  tab: SettingsTabKey;
  message: string;
}

const DEFAULT_RETURNS_CONFIG: StoreConfigurationReturnsDto = {
  enableCustomerSelfServiceReturns: true,
  returnWindowDays: 30,
  requireShippedForSelfService: true,
  defaultRestockingFeePercentage: 0,
  allowRefundResolution: true,
  allowStoreCreditResolution: true,
  allowExchangeResolution: true,
  autoRestockResellableByDefault: true,
  returnAddressOverride: null,
};

const DEFAULT_BACK_IN_STOCK_CONFIG: StoreConfigurationBackInStockDto = {
  enabled: true,
  minimumAvailableStock: 1,
  notificationBatchSize: 100,
  maxNotificationsPerRun: 500,
  expireAfterDays: 90,
  finishedRetentionDays: 90,
};

@customElement("merchello-store-configuration-tabs")
export class MerchelloStoreConfigurationTabsElement extends UmbElementMixin(LitElement) {
  @state()
  private _isLoading = true;

  @state()
  private _isSaving = false;

  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);
  #areaWorkspaceContext?: MerchelloSettingsAreaWorkspaceContextBase;
  #hasExplicitSection = false;

  @property({ type: String })
  public set section(value: SettingsTabKey | undefined) {
    if (!value) return;
    this.#hasExplicitSection = true;
    this._activeTab = value;
  }
  public get section(): SettingsTabKey {
    return this._activeTab;
  }

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _activeTab: SettingsTabKey = "store";

  @state()
  private _configuration: StoreConfigurationDto | null = null;

  @state()
  private _descriptionEditorConfig: UmbPropertyEditorConfigCollectionType | undefined = undefined;

  @state()
  private _countries: CountryDto[] = [];

  @state()
  private _currencies: CurrencyDto[] = [];

  @state()
  private _isSwitchingMode = false;

  @state()
  private _smtpStatus: EmailSmtpStatusDto | null = null;

  @state()
  private _invoiceNumberPreview: InvoiceNumberPreviewDto | null = null;

  @state()
  private _vatPreviewPrice = 19.99;

  @state()
  private _vatPreviewRate = 20;

  @state()
  private _isDirty = false;

  @state()
  private _emailLogoMaxWidthInput: string | null = null;

  @state()
  private _emailLogoMaxWidthError: string | null = null;

  @state()
  private _numericDrafts: Partial<Record<NumericFieldKey, string>> = {};

  @state()
  private _numericErrors: Partial<Record<NumericFieldKey, string>> = {};

  @state()
  private _hasMcpValidationError = false;

  @state()
  private _redirectedFromSearchTab = false;

  @query("merchello-mcp-settings-tab")
  private _mcpSettingsTab?: MerchelloMcpSettingsTabElement;

  readonly #dataTypeRepository = new UmbDataTypeDetailRepository(this);
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #pendingDeepLinkProposalId: string | null = null;
  #pendingDeepLinkStoreId: string | null = null;
  #loadRequestId = 0;
  #invoicePreviewRequestId = 0;
  #loadedDataTypeKey: string | null = null;
  #loadedConfiguration: StoreConfigurationDto | null = null;

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () => this.#canSaveConfiguration(),
      isDirty: () => this._isDirty,
      sameWorkspacePrefix: () => this.#areaWorkspaceContext?.getSameWorkspacePrefix(),
    });
    this.consumeContext(MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT, (context) => {
      this.#areaWorkspaceContext = context;
      if (this.isConnected) {
        this.#hydrateFromWorkspaceSession();
      }
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
      if (this.#pendingDeepLinkProposalId && this.#modalManager) {
        const proposalId = this.#pendingDeepLinkProposalId;
        const storeId = this.#pendingDeepLinkStoreId;
        this.#pendingDeepLinkProposalId = null;
        this.#pendingDeepLinkStoreId = null;
        void this._openDeepLinkProposal(proposalId, storeId);
      }
    });
  }

  #canSaveConfiguration(): boolean {
    const showFooter = !SELF_SAVING_TABS.has(this._activeTab) || this._isDirty;
    return (
      showFooter &&
      Boolean(this._configuration) &&
      !this._isLoading &&
      !this._isSaving &&
      !this._getFirstValidationIssue() &&
      this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
    );
  }

  private _markDirty(): void {
    this._isDirty = true;
    this.#syncDraftSession();
    this.#dispatchSaveState();
  }

  #hydrateFromWorkspaceSession(): boolean {
    const session = this.#areaWorkspaceContext?.getDraftSession();
    if (!session || !session.configuration) return false;
    if (session.storeId !== getActiveStoreId()) {
      this.#areaWorkspaceContext?.clearDraftSession();
      return false;
    }

    this._configuration = session.configuration;
    this.#loadedConfiguration = session.loadedConfiguration;
    this._countries = session.countries;
    this._currencies = session.currencies;
    this._smtpStatus = session.smtpStatus;
    this._descriptionEditorConfig = session.descriptionEditorConfig;
    this.#loadedDataTypeKey = session.loadedDataTypeKey;
    this._isDirty = session.isDirty;
    this._emailLogoMaxWidthInput = session.emailLogoMaxWidthInput;
    this._emailLogoMaxWidthError = session.emailLogoMaxWidthError;
    this._numericDrafts = { ...(session.numericDrafts as Partial<Record<NumericFieldKey, string>>) };
    this._numericErrors = { ...(session.numericErrors as Partial<Record<NumericFieldKey, string>>) };
    this._hasMcpValidationError = session.hasMcpValidationError;
    this._errorMessage = null;
    this._isLoading = false;
    this.#dispatchSaveState();
    return true;
  }

  #syncDraftSession(): void {
    if (!this.#areaWorkspaceContext || !this._configuration) return;
    this.#areaWorkspaceContext.setDraftSession({
      storeId: getActiveStoreId(),
      configuration: this._configuration,
      loadedConfiguration: this.#loadedConfiguration,
      countries: this._countries,
      currencies: this._currencies,
      smtpStatus: this._smtpStatus,
      descriptionEditorConfig: this._descriptionEditorConfig,
      loadedDataTypeKey: this.#loadedDataTypeKey,
      isDirty: this._isDirty,
      emailLogoMaxWidthInput: this._emailLogoMaxWidthInput,
      emailLogoMaxWidthError: this._emailLogoMaxWidthError,
      numericDrafts: { ...(this._numericDrafts as Record<string, string>) },
      numericErrors: { ...(this._numericErrors as Record<string, string>) },
      hasMcpValidationError: this._hasMcpValidationError,
    });
  }

  private _navigateToIssueTab(tab: SettingsTabKey): void {
    if (this.#areaWorkspaceContext && tab !== this._activeTab) {
      navigateToStoreSettings(tab);
      return;
    }
    this._setActiveTab(tab);
  }

  private _resetDraftValidationState(): void {
    this._emailLogoMaxWidthInput = null;
    this._emailLogoMaxWidthError = null;
    this._numericDrafts = {};
    this._numericErrors = {};
    this._hasMcpValidationError = false;
    this._mcpSettingsTab?.resetDraftValidation();
  }

  private _clearInvoiceNumberPreview(): void {
    this.#invoicePreviewRequestId++;
    this._invoiceNumberPreview = null;
  }

  private _clearNumericFieldState(...keys: NumericFieldKey[]): void {
    let draftsChanged = false;
    let errorsChanged = false;
    const nextDrafts = { ...this._numericDrafts };
    const nextErrors = { ...this._numericErrors };
    for (const key of keys) {
      if (key in nextDrafts) {
        delete nextDrafts[key];
        draftsChanged = true;
      }
      if (key in nextErrors) {
        delete nextErrors[key];
        errorsChanged = true;
      }
    }
    if (draftsChanged) this._numericDrafts = nextDrafts;
    if (errorsChanged) this._numericErrors = nextErrors;
  }

  private _handleIntegerDraftInput(
    key: NumericFieldKey,
    raw: string,
    min: number,
    max: number | undefined,
    errorMessage: string,
    onValid: (value: number) => void,
  ): void {
    this._numericDrafts = { ...this._numericDrafts, [key]: raw };
    const result = parseIntegerInRange(raw, min, max);
    if (!result.valid || result.value === undefined) {
      this._numericErrors = { ...this._numericErrors, [key]: errorMessage };
      this._markDirty();
      return;
    }

    if (key in this._numericErrors) {
      const nextErrors = { ...this._numericErrors };
      delete nextErrors[key];
      this._numericErrors = nextErrors;
    }
    onValid(result.value);
    this._markDirty();
  }

  private _handleDecimalDraftInput(
    key: NumericFieldKey,
    raw: string,
    min: number,
    max: number,
    errorMessage: string,
    onValid: (value: number) => void,
  ): void {
    this._numericDrafts = { ...this._numericDrafts, [key]: raw };
    const result = parseDecimalInRange(raw, min, max);
    if (!result.valid || result.value === undefined) {
      this._numericErrors = { ...this._numericErrors, [key]: errorMessage };
      this._markDirty();
      return;
    }

    if (key in this._numericErrors) {
      const nextErrors = { ...this._numericErrors };
      delete nextErrors[key];
      this._numericErrors = nextErrors;
    }
    onValid(result.value);
    this._markDirty();
  }

  private _hasReturnsResolutionError(): boolean {
    if (!this._configuration) return false;
    const returns = this._getReturnsConfig();
    return (
      returns.enableCustomerSelfServiceReturns &&
      !returns.allowRefundResolution &&
      !returns.allowStoreCreditResolution &&
      !returns.allowExchangeResolution
    );
  }

  private _getSocialLinkUrlError(url: string | null | undefined): string | null {
    if (isValidHttpsUrl(url)) {
      return null;
    }
    return localizeTerm(
      this,
      "merchelloSettings_socialLinkHttpsError",
      "Enter a valid https:// URL (for example, https://example.com).",
    );
  }

  private _getFirstValidationIssue(): SettingsValidationIssue | null {
    if (!this._configuration) return null;

    const store = this._configuration.store;
    const bis = this._getBackInStockConfig();
    const returns = this._getReturnsConfig();
    const reviews = this._getReviewsConfig();

    if (store.freezeBasketPrices && this._numericErrors.priceFreezeDurationMinutes) {
      return { tab: "store", message: this._numericErrors.priceFreezeDurationMinutes };
    }

    if (bis.enabled) {
      const bisKeys: NumericFieldKey[] = [
        "backInStockMinimumAvailableStock",
        "backInStockNotificationBatchSize",
        "backInStockMaxNotificationsPerRun",
        "backInStockExpireAfterDays",
      ];
      for (const key of bisKeys) {
        const err = this._numericErrors[key];
        if (err) return { tab: "store", message: err };
      }
    }
    if (this._numericErrors.backInStockFinishedRetentionDays) {
      return { tab: "store", message: this._numericErrors.backInStockFinishedRetentionDays };
    }

    if (returns.enableCustomerSelfServiceReturns) {
      if (this._numericErrors.returnsWindowDays) {
        return { tab: "returns", message: this._numericErrors.returnsWindowDays };
      }
      if (this._hasReturnsResolutionError()) {
        return {
          tab: "returns",
          message: localizeTerm(
            this,
            "merchelloSettings_returnsResolutionRequiredError",
            "Enable at least one self-service return resolution (Refund, Store Credit, or Exchange).",
          ),
        };
      }
    }
    if (this._numericErrors.returnsRestockingFeePercentage) {
      return { tab: "returns", message: this._numericErrors.returnsRestockingFeePercentage };
    }

    if (reviews.enabled) {
      if (reviews.allowPhotoUploads) {
        if (this._numericErrors.reviewsMaxPhotosPerReview) {
          return { tab: "reviews", message: this._numericErrors.reviewsMaxPhotosPerReview };
        }
        if (this._numericErrors.reviewsMaxPhotoSizeMb) {
          return { tab: "reviews", message: this._numericErrors.reviewsMaxPhotoSizeMb };
        }
      }
      if (reviews.enableReviewInvitations) {
        if (this._numericErrors.reviewsInvitationDelayDays) {
          return { tab: "reviews", message: this._numericErrors.reviewsInvitationDelayDays };
        }
        if (reviews.sendReminderEmail && this._numericErrors.reviewsReminderDelayDays) {
          return { tab: "reviews", message: this._numericErrors.reviewsReminderDelayDays };
        }
      }
    }

    if (this._emailLogoMaxWidthError) {
      return { tab: "email", message: this._emailLogoMaxWidthError };
    }

    const socialLinks = this._configuration.email.socialLinks ?? [];
    for (const link of socialLinks) {
      const err = this._getSocialLinkUrlError(link.url);
      if (err) {
        return { tab: "email", message: err };
      }
    }

    if (this._hasMcpValidationError || this._mcpSettingsTab?.hasValidationErrors) {
      return {
        tab: "mcp",
        message: localizeTerm(
          this,
          "merchelloSettings_mcpValidationError",
          "Fix invalid numeric limits in AI & MCP settings before saving.",
        ),
      };
    }

    return null;
  }

  #onStoreChanged = (): void => {
    this.#areaWorkspaceContext?.clearDraftSession();
    this._isDirty = false;
    this._resetDraftValidationState();
    this._clearInvoiceNumberPreview();
    this._configuration = null;
    this._isSaving = false;
    void this._loadConfiguration();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:trigger-settings-save", this.#onExternalSave);
    window.addEventListener("merchello:store-changed", this.#onStoreChanged);
    this._applyQueryParams();
    if (!this.#hydrateFromWorkspaceSession()) {
      void this._loadConfiguration();
    }
  }

  private _applyQueryParams(): void {
    const params = new URLSearchParams(window.location.search);
    const tabParam = params.get("tab")?.trim().toLowerCase();
    const proposalId = params.get("mcpProposal")?.trim();
    const storeId = params.get("storeId")?.trim() || null;

    if (!this.#hasExplicitSection) {
      if (proposalId) {
        this._activeTab = "mcp";
      } else {
        const resolved = resolveSettingsTabParam(tabParam);
        if (resolved.redirectToSearchProviders) {
          this._redirectedFromSearchTab = true;
          this._activeTab = "store";
          navigateToProviders("search");
        } else if (resolved.tab) {
          this._activeTab = resolved.tab;
        }
      }
    }

    if (proposalId && !handledDeepLinkProposalIds.has(proposalId)) {
      handledDeepLinkProposalIds.add(proposalId);

      if (this.#modalManager) {
        void this._openDeepLinkProposal(proposalId, storeId);
      } else {
        this.#pendingDeepLinkProposalId = proposalId;
        this.#pendingDeepLinkStoreId = storeId;
      }
    }
  }

  private async _openDeepLinkProposal(
    proposalId: string,
    requestedStoreId: string | null,
  ): Promise<void> {
    if (!this.#modalManager) return;

    const { data } = await MerchelloApi.getMcpProposal(proposalId);
    if (!this.isConnected || !this.#modalManager) return;

    const targetStore = requestedStoreId || data?.storeId || data?.storeKey || null;
    if (targetStore) {
      const storeState = await getAccessibleStores();
      if (!this.isConnected || !this.#modalManager) return;
      if (storeState.isMultiStore) {
        const activeId = getActiveStoreId();
        const targetMatched = storeState.stores.find(
          (s) =>
            s.id.toLowerCase() === targetStore.toLowerCase() ||
            s.storeKey.toLowerCase() === targetStore.toLowerCase(),
        );
        if (targetMatched && (!activeId || activeId.toLowerCase() !== targetMatched.id.toLowerCase())) {
          await setActiveStore(targetMatched.id);
          if (!this.isConnected || !this.#modalManager) return;
        }
      }
    }

    await this.updateComplete;
    await new Promise((resolve) => setTimeout(resolve, 150));
    if (!this.isConnected || !this.#modalManager) return;

    const modalContext =
      data?.mode === "ProviderSecretHandoff"
        ? this.#modalManager.open(this, MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL, { data: { proposalId } })
        : this.#modalManager.open(this, MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL, { data: { proposalId } });

    try {
      await modalContext?.onSubmit();
      if (this.isConnected) {
        await this._mcpSettingsTab?.refreshData();
        await this._loadConfiguration();
      }
    } catch {
      // Cancelled
    } finally {
      if (this.isConnected) {
        const params = new URLSearchParams(window.location.search);
        if (params.has("mcpProposal") || params.has("storeId")) {
          params.delete("mcpProposal");
          params.delete("storeId");
          const nextSearch = params.toString();
          const nextUrl = `${window.location.pathname}${nextSearch ? `?${nextSearch}` : ""}${window.location.hash}`;
          window.history.replaceState({}, "", nextUrl);
        }
      }
    }
  }

  override disconnectedCallback(): void {
    this.#syncDraftSession();
    super.disconnectedCallback();
    window.removeEventListener("merchello:trigger-settings-save", this.#onExternalSave);
    window.removeEventListener("merchello:store-changed", this.#onStoreChanged);
    // Reset save button state so switching away from Store Configuration doesn't leave Save enabled
    window.dispatchEvent(
      new CustomEvent("merchello:settings-save-state", {
        detail: { isSaving: false, canSave: false },
      }),
    );
  }

  #onExternalSave = (): void => {
    void this._handleSave();
  };

  public async reloadConfiguration(): Promise<void> {
    await this._loadConfiguration();
  }

  private _isAllStoresSelectedInMultiStore(): boolean {
    return (
      this.#storeController.isMultiStore &&
      this.#storeController.stores.length > 1 &&
      (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN
    );
  }

  private async _handleInlineStoreSwitch(targetStoreId: string): Promise<void> {
    if (!targetStoreId || targetStoreId.toLowerCase() === (this.#storeController.activeStoreId ?? "").toLowerCase()) {
      return;
    }

    if (this._isDirty && this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_discardUnsavedHeadline",
            "Discard Unsaved Changes?",
          ),
          content: localizeTerm(
            this,
            "merchelloSettings_discardUnsavedContent",
            "You have unsaved configuration changes for this store. Switching stores will discard them. Continue?",
          ),
          confirmLabel: localizeTerm(
            this,
            "merchelloSettings_switchStoreConfirm",
            "Switch Store",
          ),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        this.requestUpdate();
        return;
      }
    }

    await setActiveStore(targetStoreId);
  }

  private async _loadConfiguration(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;

    if (!areAccessibleStoresLoaded()) {
      // A new browser tab learns its store from this list, so the store is not known before
      this.#dispatchSaveState();
      await getAccessibleStores();
      if (!this.isConnected || requestId !== this.#loadRequestId) return;
    }
    const loadStoreId = getActiveStoreId();

    if (this._isAllStoresSelectedInMultiStore()) {
      this._configuration = null;
      this._isDirty = false;
      this._resetDraftValidationState();
      this._clearInvoiceNumberPreview();
      this._errorMessage = null;
      this._isLoading = false;
      this.#dispatchSaveState();
      return;
    }

    this._errorMessage = null;
    this._clearInvoiceNumberPreview();
    this.#dispatchSaveState();

    const [configurationResult, editorSettingsResult, countriesResult, currenciesResult, smtpResult] = await Promise.all([
      MerchelloApi.getStoreConfiguration(),
      MerchelloApi.getDescriptionEditorSettings(),
      MerchelloApi.getCountries(),
      MerchelloApi.getCurrencies(),
      MerchelloApi.getEmailSmtpStatus(),
    ]);
    if (!this.isConnected || requestId !== this.#loadRequestId) {
      return;
    }
    if (getActiveStoreId() !== loadStoreId) {
      // These are the settings of another store
      await this._loadConfiguration();
      return;
    }

    if (smtpResult.data) {
      this._smtpStatus = smtpResult.data;
    }

    if (countriesResult.data) {
      this._countries = countriesResult.data;
    }

    if (currenciesResult.data) {
      this._currencies = currenciesResult.data;
    }

    if (configurationResult.error || !configurationResult.data) {
      this._configuration = null;
      this._errorMessage =
        configurationResult.error?.message ??
        localizeTerm(
          this,
          "merchelloSettings_failedToLoadSettings",
          "Failed to load store settings.",
        );
      this._isLoading = false;
      this.#dispatchSaveState();
      this._setFallbackEditorConfig();
      return;
    }

    this._configuration = configurationResult.data;
    this.#loadedConfiguration = configurationResult.data;
    this._isDirty = false;
    this._resetDraftValidationState();

    const dataTypeKey = editorSettingsResult.data?.dataTypeKey ?? null;
    if (dataTypeKey) {
      if (this.#loadedDataTypeKey !== dataTypeKey || !this._descriptionEditorConfig) {
        this.#loadedDataTypeKey = dataTypeKey;
        await this._loadDataTypeConfig(dataTypeKey);
        if (!this.isConnected || requestId !== this.#loadRequestId || getActiveStoreId() !== loadStoreId) {
          return;
        }
      }
    } else if (!this._descriptionEditorConfig) {
      this._setFallbackEditorConfig();
    }

    this._isLoading = false;
    this.#syncDraftSession();
    this.#dispatchSaveState();
  }

  private async _loadDataTypeConfig(dataTypeKey: string): Promise<void> {
    try {
      const { error } = await this.#dataTypeRepository.requestByUnique(dataTypeKey);
      if (!this.isConnected) return;

      if (error) {
        this._setFallbackEditorConfig();
        return;
      }

      const observable = await this.#dataTypeRepository.byUnique(dataTypeKey);
      if (!this.isConnected) return;

      this.observe(
        observable,
        (dataType) => {
          if (!dataType) {
            this._setFallbackEditorConfig();
            return;
          }

          this._descriptionEditorConfig = new UmbPropertyEditorConfigCollection(dataType.values);
        },
        "_observeSettingsDescriptionDataType",
      );
    } catch {
      if (this.isConnected) {
        this._setFallbackEditorConfig();
      }
    }
  }

  private _setFallbackEditorConfig(): void {
    this._descriptionEditorConfig = new UmbPropertyEditorConfigCollection([
      {
        alias: "toolbar",
        value: [
          [
            ["Umb.Tiptap.Toolbar.Bold", "Umb.Tiptap.Toolbar.Italic", "Umb.Tiptap.Toolbar.Underline"],
            ["Umb.Tiptap.Toolbar.BulletList", "Umb.Tiptap.Toolbar.OrderedList"],
            ["Umb.Tiptap.Toolbar.Link", "Umb.Tiptap.Toolbar.Unlink"],
          ],
        ],
      },
      {
        alias: "extensions",
        value: [
          "Umb.Tiptap.RichTextEssentials",
          "Umb.Tiptap.Bold",
          "Umb.Tiptap.Italic",
          "Umb.Tiptap.Underline",
          "Umb.Tiptap.Link",
          "Umb.Tiptap.BulletList",
          "Umb.Tiptap.OrderedList",
        ],
      },
    ]);
  }

  private async _handleSave(): Promise<void> {
    if (!this._configuration || this._isLoading || this._isSaving) {
      return;
    }

    if (this._emailLogoMaxWidthInput !== null) {
      this._handleEmailLogoMaxWidthBlur();
    }
    const validationIssue = this._getFirstValidationIssue();
    if (validationIssue) {
      this._navigateToIssueTab(validationIssue.tab);
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_validationHeadline", "Validation"),
          message: validationIssue.message,
        },
      });
      return;
    }

    const saveLoadRequestId = this.#loadRequestId;
    const saveActiveStoreId = getActiveStoreId();
    const saveStoreKey = this._configuration.storeKey;
    const changes = buildSettingChanges(this.#loadedConfiguration ?? {}, this._configuration);

    this._isSaving = true;
    this.#dispatchSaveState();
    const { data, error } =
      changes.length > 0
        ? await MerchelloApi.changeStoreConfiguration({ storeKey: saveStoreKey, changes })
        : await MerchelloApi.getStoreConfiguration();
    if (!this.isConnected) return;

    // Discard stale responses if the active store switched or a newer load started while saving.
    const isStaleSave =
      saveLoadRequestId !== this.#loadRequestId ||
      getActiveStoreId() !== saveActiveStoreId ||
      (Boolean(data?.storeKey) &&
        Boolean(saveStoreKey) &&
        data!.storeKey.toLowerCase() !== saveStoreKey.toLowerCase());
    if (isStaleSave) {
      return;
    }

    if (error || !data) {
      if (error instanceof SettingConflictError && this.#loadedConfiguration) {
        this.#loadedConfiguration = acceptLiveSettings(this.#loadedConfiguration, error);
        this.#syncDraftSession();
      }
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_failedToSaveSettingsHeadline",
            "Failed to save settings",
          ),
          message:
            (error instanceof SettingConflictError
              ? localizeTerm(
                  this,
                  "merchelloSettings_settingsConflict",
                  "Somebody else changed these settings while you were editing: %0%. Nothing was saved. Save again to use your values instead.",
                  error.settingConflicts.map(describeConflict).join(", "),
                )
              : error?.message) ??
            localizeTerm(
              this,
              "merchelloSettings_failedToSaveSettingsUnknown",
              "An unknown error occurred while saving settings.",
            ),
        },
      });
      this._isSaving = false;
      this.#dispatchSaveState();
      return;
    }

    this._configuration = data;
    this.#loadedConfiguration = data;
    this._isDirty = false;
    this._resetDraftValidationState();
    this._errorMessage = null;
    this.#syncDraftSession();
    void refreshStoreSettings();
    window.dispatchEvent(new CustomEvent("merchello:ucp-settings-saved"));
    void this._mcpSettingsTab?.refreshData();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_settingsSavedHeadline",
          "Settings saved",
        ),
        message: localizeTerm(
          this,
          "merchelloSettings_settingsSavedMessage",
          "Store configuration has been updated.",
        ),
      },
    });

    this._isSaving = false;
    this.#dispatchSaveState();
  }

  #dispatchSaveState(): void {
    const showFooter = !SELF_SAVING_TABS.has(this._activeTab) || this._isDirty;
    const hasValidationError = Boolean(this._getFirstValidationIssue());
    window.dispatchEvent(
      new CustomEvent("merchello:settings-save-state", {
        detail: {
          isSaving: this._isSaving,
          canSave:
            showFooter &&
            Boolean(this._configuration) &&
            !this._isLoading &&
            !this._isSaving &&
            !hasValidationError,
          showFooter,
        },
      }),
    );
  }

  private async _handleDiscardChanges(): Promise<void> {
    if (!this._isDirty || this._isSaving) return;

    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_discardUnsavedHeadline",
            "Discard Unsaved Changes?",
          ),
          content: localizeTerm(
            this,
            "merchelloSettings_discardChangesConfirmContent",
            "Revert all unsaved Store Settings edits back to the last saved values?",
          ),
          confirmLabel: localizeTerm(this, "merchelloCommon_discardChanges", "Discard changes"),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }

    this.#areaWorkspaceContext?.clearDraftSession();
    await this._loadConfiguration();
  }

  private async _handleConfigImported(): Promise<void> {
    this.#areaWorkspaceContext?.clearDraftSession();
    this._isDirty = false;
    this._resetDraftValidationState();
    await refreshStoreSettings();
    if (!this.isConnected) return;
    await this._loadConfiguration();
  }

  private _handleMcpValidationChange(e: CustomEvent<{ isValid: boolean }>): void {
    this._hasMcpValidationError = !e.detail.isValid;
    this._markDirty();
  }

  private _setActiveTab(tab: SettingsTabKey): void {
    if (this._activeTab === tab) return;
    this._activeTab = tab;
    this.#dispatchSaveState();
  }

  private _getReturnsConfig(): StoreConfigurationReturnsDto {
    return {
      ...DEFAULT_RETURNS_CONFIG,
      ...(this._configuration?.returns ?? {}),
    };
  }

  private _updateReturnsConfig(patch: Partial<StoreConfigurationReturnsDto>): void {
    if (!this._configuration) return;
    if (patch.enableCustomerSelfServiceReturns === false) {
      this._clearNumericFieldState("returnsWindowDays");
    }
    this._configuration = {
      ...this._configuration,
      returns: {
        ...this._getReturnsConfig(),
        ...patch,
      },
    };
    this._markDirty();
  }

  private _getBackInStockConfig(): StoreConfigurationBackInStockDto {
    return {
      ...DEFAULT_BACK_IN_STOCK_CONFIG,
      ...(this._configuration?.backInStock ?? {}),
    };
  }

  private _updateBackInStockConfig(patch: Partial<StoreConfigurationBackInStockDto>): void {
    if (!this._configuration) return;
    if (patch.enabled === false) {
      this._clearNumericFieldState(
        "backInStockMinimumAvailableStock",
        "backInStockNotificationBatchSize",
        "backInStockMaxNotificationsPerRun",
        "backInStockExpireAfterDays",
      );
    }
    this._configuration = {
      ...this._configuration,
      backInStock: {
        ...this._getBackInStockConfig(),
        ...patch,
      },
    };
    this._markDirty();
  }

  private _toPropertyValueMap(values: UmbPropertyValueData[]): Record<string, unknown> {
    const map: Record<string, unknown> = {};
    for (const value of values) {
      map[value.alias] = value.value;
    }
    return map;
  }

  private _getStringFromPropertyValue(value: unknown): string {
    return typeof value === "string" ? value : "";
  }

  private _getStringOrNullFromPropertyValue(value: unknown): string | null {
    const normalized = this._getStringFromPropertyValue(value).trim();
    return normalized.length > 0 ? normalized : null;
  }

  private _getNumberFromPropertyValue(value: unknown, fallback: number): number {
    if (typeof value === "number" && Number.isFinite(value)) return value;
    if (typeof value === "string") {
      const parsed = Number(value);
      return Number.isFinite(parsed) ? parsed : fallback;
    }
    return fallback;
  }

  private _getBooleanFromPropertyValue(value: unknown, fallback: boolean): boolean {
    if (typeof value === "boolean") return value;
    if (typeof value === "string") {
      if (value.toLowerCase() === "true") return true;
      if (value.toLowerCase() === "false") return false;
    }
    return fallback;
  }

  private _getNullableBoolFromPropertyValue(value: unknown): boolean | null {
    if (typeof value === "boolean") return value;
    if (typeof value === "string") {
      if (value.toLowerCase() === "true") return true;
      if (value.toLowerCase() === "false") return false;
    }
    return null;
  }

  private _getNullableIntFromPropertyValue(value: unknown): number | null {
    if (typeof value === "number" && Number.isFinite(value)) return value;
    if (typeof value === "string" && value.trim() !== "") {
      const parsed = parseInt(value, 10);
      return Number.isFinite(parsed) ? parsed : null;
    }
    return null;
  }

  private _getFirstDropdownValue(value: unknown): string {
    if (Array.isArray(value)) {
      const first = value.find((x) => typeof x === "string");
      return typeof first === "string" ? first : "";
    }
    if (typeof value === "string") return value;
    return "";
  }

  private _getMediaKeysFromPropertyValue(value: unknown): string[] {
    if (!Array.isArray(value)) return [];

    return value
      .map((entry) => {
        if (!entry || typeof entry !== "object") return "";
        const mediaEntry = entry as { mediaKey?: unknown; key?: unknown };
        if (typeof mediaEntry.mediaKey === "string" && mediaEntry.mediaKey) return mediaEntry.mediaKey;
        if (typeof mediaEntry.key === "string" && mediaEntry.key) return mediaEntry.key;
        return "";
      })
      .filter(Boolean);
  }

  private _createMediaPickerValue(keys: string[]): Array<{ key: string; mediaKey: string }> {
    return keys.map((key) => ({ key, mediaKey: key }));
  }

  private _getSingleMediaPickerValue(value: unknown): string | null {
    return this._getMediaKeysFromPropertyValue(value)[0] ?? null;
  }

  private _deserializeRichTextPropertyValue(value: string | null | undefined): RichTextEditorValue {
    if (!value) {
      return { markup: "", blocks: null };
    }

    try {
      const parsed = JSON.parse(value) as Partial<RichTextEditorValue>;
      if (typeof parsed.markup === "string" || parsed.blocks !== undefined) {
        return {
          markup: parsed.markup ?? "",
          blocks: parsed.blocks ?? null,
        };
      }
    } catch {
      // Backwards compatibility: treat existing plain HTML as markup.
    }

    return {
      markup: value,
      blocks: null,
    };
  }

  private _serializeRichTextPropertyValue(value: unknown): string | null {
    if (value === null || value === undefined) return null;

    if (typeof value === "string") {
      return JSON.stringify({ markup: value, blocks: null } satisfies RichTextEditorValue);
    }

    if (typeof value === "object") {
      const parsed = value as Partial<RichTextEditorValue>;
      if (typeof parsed.markup === "string" || parsed.blocks !== undefined) {
        return JSON.stringify({
          markup: parsed.markup ?? "",
          blocks: parsed.blocks ?? null,
        } satisfies RichTextEditorValue);
      }
      return JSON.stringify(value);
    }

    return null;
  }

  private _getLogoPositionConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(this, "merchelloSettings_logoPositionLeft", "Left"),
            value: "Left",
          },
          {
            name: localizeTerm(this, "merchelloSettings_logoPositionCentre", "Centre"),
            value: "Center",
          },
          {
            name: localizeTerm(this, "merchelloSettings_logoPositionRight", "Right"),
            value: "Right",
          },
        ],
      },
    ];
  }

  private _getExpressCheckoutLayoutConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(
              this,
              "merchelloSettings_expressCheckoutLayoutAuto",
              "Auto (Full width for 1 button, 2 columns for multiple)",
            ),
            value: "Auto",
          },
          {
            name: localizeTerm(
              this,
              "merchelloSettings_expressCheckoutLayoutSingleColumn",
              "Single Column (Stacked full width)",
            ),
            value: "SingleColumn",
          },
          {
            name: localizeTerm(
              this,
              "merchelloSettings_expressCheckoutLayoutTwoColumns",
              "Two Columns (Collapses to full width for 1 button)",
            ),
            value: "TwoColumns",
          },
        ],
      },
    ];
  }

  private _getGuestCheckoutPolicyConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(this, "merchelloSettings_guestPolicyAllowGuest", "Allow guest & account checkout"),
            value: "AllowGuest",
          },
          {
            name: localizeTerm(this, "merchelloSettings_guestPolicyRequireAccount", "Require customer account"),
            value: "RequireAccount",
          },
          {
            name: localizeTerm(this, "merchelloSettings_guestPolicyGuestOnly", "Guest checkout only"),
            value: "GuestOnly",
          },
        ],
      },
    ];
  }

  private _getCompanyFieldModeConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(this, "merchelloSettings_fieldModeHidden", "Hidden"),
            value: "Hidden",
          },
          {
            name: localizeTerm(this, "merchelloSettings_fieldModeOptional", "Optional"),
            value: "Optional",
          },
          {
            name: localizeTerm(this, "merchelloSettings_fieldModeRequired", "Required"),
            value: "Required",
          },
        ],
      },
    ];
  }

  private _getFontFamilyConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(this, "merchelloSettings_fontSystemDefault", "System Default"),
            value: "system-ui",
          },
          { name: "Arial", value: "Arial, 'Helvetica Neue', Helvetica, sans-serif" },
          { name: "Georgia", value: "Georgia, 'Times New Roman', Times, serif" },
          { name: "Helvetica", value: "'Helvetica Neue', Helvetica, Arial, sans-serif" },
          { name: "Palatino", value: "'Palatino Linotype', Palatino, 'Book Antiqua', Georgia, serif" },
          { name: "Segoe UI", value: "'Segoe UI', Roboto, 'Helvetica Neue', Arial, sans-serif" },
          { name: "Times New Roman", value: "'Times New Roman', Times, Georgia, serif" },
          { name: "Trebuchet MS", value: "'Trebuchet MS', 'Lucida Grande', 'Lucida Sans', sans-serif" },
          { name: "Verdana", value: "Verdana, Geneva, Tahoma, sans-serif" },
        ],
      },
    ];
  }

  private _getEmailFontFamilyConfig(currentFont?: string): UmbPropertyEditorConfig {
    const items = [
      { name: "Helvetica Neue", value: "'Helvetica Neue', Helvetica, Arial, sans-serif" },
      { name: "Arial", value: "Arial, Helvetica, sans-serif" },
      { name: "Georgia", value: "Georgia, 'Times New Roman', Times, serif" },
      { name: "Verdana", value: "Verdana, Geneva, sans-serif" },
      { name: "Trebuchet MS", value: "'Trebuchet MS', Helvetica, sans-serif" },
      { name: "Tahoma", value: "Tahoma, Geneva, sans-serif" },
    ];

    if (currentFont && !items.some((i) => i.value === currentFont)) {
      items.unshift({
        name: localizeTerm(
          this,
          "merchelloSettings_customFontOption",
          "Custom (%0%)",
          currentFont,
        ),
        value: currentFont,
      });
    }

    return [{ alias: "items", value: items }];
  }

  private _getColorValueFromEvent(e: Event): string {
    return (e.target as HTMLInputElement).value?.trim() ?? "";
  }

  private _handleCheckoutColorChange(field: CheckoutColorField, e: Event): void {
    if (!this._configuration) return;
    const value = this._getColorValueFromEvent(e);

    switch (field) {
      case "headerBackgroundColor":
        this._configuration = {
          ...this._configuration,
          checkout: {
            ...this._configuration.checkout,
            headerBackgroundColor: value || null,
          },
        };
        return;
      case "primaryColor":
        this._configuration = {
          ...this._configuration,
          checkout: {
            ...this._configuration.checkout,
            primaryColor: value || this._configuration.checkout.primaryColor,
          },
        };
        return;
      case "accentColor":
        this._configuration = {
          ...this._configuration,
          checkout: {
            ...this._configuration.checkout,
            accentColor: value || this._configuration.checkout.accentColor,
          },
        };
        return;
      case "backgroundColor":
        this._configuration = {
          ...this._configuration,
          checkout: {
            ...this._configuration.checkout,
            backgroundColor: value || this._configuration.checkout.backgroundColor,
          },
        };
        return;
      case "textColor":
        this._configuration = {
          ...this._configuration,
          checkout: {
            ...this._configuration.checkout,
            textColor: value || this._configuration.checkout.textColor,
          },
        };
        return;
      case "errorColor":
        this._configuration = {
          ...this._configuration,
          checkout: {
            ...this._configuration.checkout,
            errorColor: value || this._configuration.checkout.errorColor,
          },
        };
        return;
    }
  }

  private _handleEmailHeaderBackgroundColorChange(e: Event): void {
    if (!this._configuration) return;
    const value = this._getColorValueFromEvent(e);
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        headerBackgroundColor: value || null,
      },
    };
    this._markDirty();
  }

  private _handleClearEmailHeaderBackgroundColor(): void {
    if (!this._configuration) return;
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        headerBackgroundColor: null,
      },
    };
    this._markDirty();
  }

  private _handleEmailLogoMaxWidthChange(e: Event): void {
    if (!this._configuration) return;
    const raw = (e.target as HTMLInputElement).value;
    this._emailLogoMaxWidthInput = raw;

    const trimmed = raw.trim();
    if (!/^\d+$/.test(trimmed)) {
      this._emailLogoMaxWidthError = localizeTerm(
        this,
        "merchelloSettings_emailLogoMaxWidthRangeError",
        "Enter a width between 40 and 400 pixels.",
      );
      this._markDirty();
      return;
    }

    const parsed = Number.parseInt(trimmed, 10);
    if (parsed < 40 || parsed > 400) {
      this._emailLogoMaxWidthError = localizeTerm(
        this,
        "merchelloSettings_emailLogoMaxWidthRangeError",
        "Enter a width between 40 and 400 pixels.",
      );
      this._markDirty();
      return;
    }

    this._emailLogoMaxWidthError = null;
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        logoMaxWidth: parsed,
      },
    };
    this._markDirty();
  }

  private _handleEmailLogoMaxWidthBlur(): void {
    if (!this._configuration || this._emailLogoMaxWidthInput === null) return;
    const trimmed = this._emailLogoMaxWidthInput.trim();
    if (!/^\d+$/.test(trimmed)) {
      this._emailLogoMaxWidthError = localizeTerm(
        this,
        "merchelloSettings_emailLogoMaxWidthRangeError",
        "Enter a width between 40 and 400 pixels.",
      );
      this.#dispatchSaveState();
      return;
    }

    const parsed = Number.parseInt(trimmed, 10);
    const clamped = Math.min(400, Math.max(40, parsed));
    this._emailLogoMaxWidthInput = String(clamped);
    this._emailLogoMaxWidthError = null;
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        logoMaxWidth: clamped,
      },
    };
    this.#dispatchSaveState();
  }

  private _handleAddEmailSocialLink(): void {
    if (!this._configuration) return;
    const existing = this._configuration.email.socialLinks ?? [];
    if (existing.length >= 10) return;
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        socialLinks: [...existing, { platform: "Website", label: "", url: "" }],
      },
    };
    this._markDirty();
  }

  private _handleUpdateEmailSocialLink(
    index: number,
    patch: Partial<StoreConfigurationEmailSocialLinkDto>,
  ): void {
    if (!this._configuration) return;
    const existing = this._configuration.email.socialLinks ?? [];
    if (index < 0 || index >= existing.length) return;
    const updated = existing.map((link, idx) => (idx === index ? { ...link, ...patch } : link));
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        socialLinks: updated,
      },
    };
    this._markDirty();
  }

  private _handleRemoveEmailSocialLink(index: number): void {
    if (!this._configuration) return;
    const existing = this._configuration.email.socialLinks ?? [];
    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        socialLinks: existing.filter((_, idx) => idx !== index),
      },
    };
    this._markDirty();
  }

  private _handleEmailThemeColorChange(field: EmailThemeColorField, e: Event): void {
    if (!this._configuration) return;
    const value = this._getColorValueFromEvent(e);
    if (!value) return;

    switch (field) {
      case "primaryColor":
        this._configuration = {
          ...this._configuration,
          email: {
            ...this._configuration.email,
            theme: {
              ...this._configuration.email.theme,
              primaryColor: value,
            },
          },
        };
        return;
      case "textColor":
        this._configuration = {
          ...this._configuration,
          email: {
            ...this._configuration.email,
            theme: {
              ...this._configuration.email.theme,
              textColor: value,
            },
          },
        };
        return;
      case "backgroundColor":
        this._configuration = {
          ...this._configuration,
          email: {
            ...this._configuration.email,
            theme: {
              ...this._configuration.email.theme,
              backgroundColor: value,
            },
          },
        };
        return;
      case "secondaryTextColor":
        this._configuration = {
          ...this._configuration,
          email: {
            ...this._configuration.email,
            theme: {
              ...this._configuration.email.theme,
              secondaryTextColor: value,
            },
          },
        };
        return;
      case "contentBackgroundColor":
        this._configuration = {
          ...this._configuration,
          email: {
            ...this._configuration.email,
            theme: {
              ...this._configuration.email.theme,
              contentBackgroundColor: value,
            },
          },
        };
        return;
    }
  }

  private _renderColorProperty(
    label: string,
    value: string,
    onChange: (event: Event) => void,
    description?: string,
    allowClear = false,
    onClear?: () => void,
  ): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    return html`
      <umb-property-layout .label=${label} .description=${description ?? ""}>
        <div slot="editor" class="color-picker-field">
          <uui-color-picker
            .label=${label}
            .value=${value}
            ?disabled=${!canWriteSettings}
            @change=${(e: Event) => {
              onChange(e);
              this._markDirty();
            }}>
          </uui-color-picker>
          ${value
            ? html`<code class="color-hex-value">${value}</code>`
            : html`<span class="color-hex-empty">${localizeTerm(
                this,
                "merchelloSettings_notSet",
                "Not set",
              )}</span>`}
          ${canWriteSettings && allowClear && value && onClear
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_clearFieldLabel",
                    "Clear %0%",
                    label,
                  )}
                  @click=${() => {
                    onClear();
                    this._markDirty();
                  }}>
                  ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                </uui-button>
              `
            : nothing}
        </div>
      </umb-property-layout>
    `;
  }

  private _getStoreSettingsDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    return [
      { alias: "invoiceNumberPrefix", value: configuration.store.invoiceNumberPrefix },
      { alias: "name", value: configuration.store.name },
      { alias: "email", value: configuration.store.email ?? "" },
      { alias: "phone", value: configuration.store.phone ?? "" },
      {
        alias: "logoMediaKey",
        value: configuration.store.logoMediaKey
          ? this._createMediaPickerValue([configuration.store.logoMediaKey])
          : [],
      },
      { alias: "websiteUrl", value: configuration.store.websiteUrl ?? "" },
      { alias: "address", value: configuration.store.address ?? "" },
      { alias: "taxRegistrationNumber", value: configuration.store.taxRegistrationNumber ?? "" },
      { alias: "documentFooterNotes", value: configuration.store.documentFooterNotes ?? "" },
      { alias: "displayPricesIncTax", value: configuration.store.displayPricesIncTax },
      { alias: "showStockLevels", value: configuration.store.showStockLevels },
      { alias: "lowStockThreshold", value: configuration.store.lowStockThreshold },
    ];
  }

  private _handleStoreSettingsDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const nextPrefix = this._getStringFromPropertyValue(values.invoiceNumberPrefix);
    if (nextPrefix !== this._configuration.store.invoiceNumberPrefix) {
      this._clearInvoiceNumberPreview();
    }

    this._configuration = {
      ...this._configuration,
      store: {
        ...this._configuration.store,
        invoiceNumberPrefix: nextPrefix,
        name: this._getStringFromPropertyValue(values.name),
        email: this._getStringOrNullFromPropertyValue(values.email),
        phone: this._getStringOrNullFromPropertyValue(values.phone),
        logoMediaKey: this._getSingleMediaPickerValue(values.logoMediaKey),
        websiteUrl: this._getStringOrNullFromPropertyValue(values.websiteUrl),
        address: this._getStringFromPropertyValue(values.address),
        taxRegistrationNumber: this._getStringOrNullFromPropertyValue(values.taxRegistrationNumber),
        documentFooterNotes: this._getStringOrNullFromPropertyValue(values.documentFooterNotes),
        displayPricesIncTax: this._getBooleanFromPropertyValue(
          values.displayPricesIncTax,
          this._configuration.store.displayPricesIncTax,
        ),
        showStockLevels: this._getBooleanFromPropertyValue(
          values.showStockLevels,
          this._configuration.store.showStockLevels,
        ),
        lowStockThreshold: this._getNumberFromPropertyValue(
          values.lowStockThreshold,
          this._configuration.store.lowStockThreshold,
        ),
      },
    };
    this._markDirty();
  }

  private _getInvoiceRemindersDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    return [
      { alias: "reminderDaysBeforeDue", value: configuration.invoiceReminders.reminderDaysBeforeDue },
      { alias: "overdueReminderIntervalDays", value: configuration.invoiceReminders.overdueReminderIntervalDays },
      { alias: "maxOverdueReminders", value: configuration.invoiceReminders.maxOverdueReminders },
      { alias: "checkIntervalHours", value: configuration.invoiceReminders.checkIntervalHours },
    ];
  }

  private _handleInvoiceRemindersDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    this._configuration = {
      ...this._configuration,
      invoiceReminders: {
        ...this._configuration.invoiceReminders,
        reminderDaysBeforeDue: this._getNumberFromPropertyValue(
          values.reminderDaysBeforeDue,
          this._configuration.invoiceReminders.reminderDaysBeforeDue,
        ),
        overdueReminderIntervalDays: this._getNumberFromPropertyValue(
          values.overdueReminderIntervalDays,
          this._configuration.invoiceReminders.overdueReminderIntervalDays,
        ),
        maxOverdueReminders: this._getNumberFromPropertyValue(
          values.maxOverdueReminders,
          this._configuration.invoiceReminders.maxOverdueReminders,
        ),
        checkIntervalHours: this._getNumberFromPropertyValue(
          values.checkIntervalHours,
          this._configuration.invoiceReminders.checkIntervalHours,
        ),
      },
    };
    this._markDirty();
  }

  private _getPoliciesDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    return [
      { alias: "termsUrl", value: configuration.policies.termsUrl ?? configuration.ucp.termsUrl ?? "" },
      { alias: "privacyUrl", value: configuration.policies.privacyUrl ?? configuration.ucp.privacyUrl ?? "" },
      { alias: "refundPolicyUrl", value: configuration.policies.refundPolicyUrl ?? "" },
      { alias: "shippingPolicyUrl", value: configuration.policies.shippingPolicyUrl ?? "" },
      { alias: "termsContent", value: this._deserializeRichTextPropertyValue(configuration.policies.termsContent) },
      { alias: "privacyContent", value: this._deserializeRichTextPropertyValue(configuration.policies.privacyContent) },
      {
        alias: "refundPolicyContent",
        value: this._deserializeRichTextPropertyValue(configuration.policies.refundPolicyContent),
      },
      {
        alias: "shippingPolicyContent",
        value: this._deserializeRichTextPropertyValue(configuration.policies.shippingPolicyContent),
      },
    ];
  }

  private _handlePoliciesDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const has = (alias: string): boolean => Object.prototype.hasOwnProperty.call(values, alias);

    const termsUrl = has("termsUrl")
      ? this._getStringOrNullFromPropertyValue(values.termsUrl)
      : this._configuration.policies.termsUrl;
    const privacyUrl = has("privacyUrl")
      ? this._getStringOrNullFromPropertyValue(values.privacyUrl)
      : this._configuration.policies.privacyUrl;
    const refundPolicyUrl = has("refundPolicyUrl")
      ? this._getStringOrNullFromPropertyValue(values.refundPolicyUrl)
      : this._configuration.policies.refundPolicyUrl;
    const shippingPolicyUrl = has("shippingPolicyUrl")
      ? this._getStringOrNullFromPropertyValue(values.shippingPolicyUrl)
      : this._configuration.policies.shippingPolicyUrl;

    this._configuration = {
      ...this._configuration,
      policies: {
        ...this._configuration.policies,
        termsUrl,
        privacyUrl,
        refundPolicyUrl,
        shippingPolicyUrl,
        termsContent: has("termsContent")
          ? this._serializeRichTextPropertyValue(values.termsContent)
          : this._configuration.policies.termsContent,
        privacyContent: has("privacyContent")
          ? this._serializeRichTextPropertyValue(values.privacyContent)
          : this._configuration.policies.privacyContent,
        refundPolicyContent: has("refundPolicyContent")
          ? this._serializeRichTextPropertyValue(values.refundPolicyContent)
          : this._configuration.policies.refundPolicyContent,
        shippingPolicyContent: has("shippingPolicyContent")
          ? this._serializeRichTextPropertyValue(values.shippingPolicyContent)
          : this._configuration.policies.shippingPolicyContent,
      },
      ucp: {
        ...this._configuration.ucp,
        termsUrl,
        privacyUrl,
      },
    };
    this._markDirty();
  }

  private _getCheckoutBrandingDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    return [
      {
        alias: "headerBackgroundImageMediaKey",
        value: configuration.checkout.headerBackgroundImageMediaKey
          ? this._createMediaPickerValue([configuration.checkout.headerBackgroundImageMediaKey])
          : [],
      },
      { alias: "logoPosition", value: [configuration.checkout.logoPosition] },
      { alias: "logoMaxWidth", value: configuration.checkout.logoMaxWidth },
      { alias: "expressCheckoutLayout", value: [configuration.checkout.expressCheckoutLayout ?? "Auto"] },
      { alias: "headingFontFamily", value: [configuration.checkout.headingFontFamily] },
      { alias: "bodyFontFamily", value: [configuration.checkout.bodyFontFamily] },
      { alias: "guestCheckoutPolicy", value: [configuration.checkout.guestCheckoutPolicy ?? "AllowGuest"] },
      { alias: "companyFieldMode", value: [configuration.checkout.companyFieldMode ?? "Optional"] },
      { alias: "showAddressTwoField", value: configuration.checkout.showAddressTwoField ?? true },
      { alias: "billingPhoneRequired", value: configuration.checkout.billingPhoneRequired },
      { alias: "showMarketingOptIn", value: configuration.checkout.showMarketingOptIn ?? true },
      { alias: "defaultMarketingOptIn", value: configuration.checkout.defaultMarketingOptIn ?? false },
      { alias: "requireMarketingDoubleOptIn", value: configuration.checkout.requireMarketingDoubleOptIn ?? false },
      { alias: "hideGiftCardInputWhenUnused", value: configuration.checkout.hideGiftCardInputWhenUnused ?? false },
      { alias: "showOrderNotes", value: configuration.checkout.showOrderNotes ?? false },
      { alias: "showDeliveryInstructions", value: configuration.checkout.showDeliveryInstructions ?? false },
      { alias: "showGiftOptions", value: configuration.checkout.showGiftOptions ?? false },
      { alias: "confirmationRedirectUrl", value: configuration.checkout.confirmationRedirectUrl ?? "" },
      { alias: "customScriptUrl", value: configuration.checkout.customScriptUrl ?? "" },
      { alias: "orderTermsShowCheckbox", value: configuration.checkout.orderTerms.showCheckbox },
      { alias: "orderTermsCheckboxText", value: configuration.checkout.orderTerms.checkboxText },
      { alias: "orderTermsCheckboxRequired", value: configuration.checkout.orderTerms.checkboxRequired },
    ];
  }

  private _handleCheckoutBrandingDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const has = (alias: string): boolean => Object.prototype.hasOwnProperty.call(values, alias);
    const current = this._configuration.checkout;

    const logoPosition = has("logoPosition")
      ? this._getFirstDropdownValue(values.logoPosition) || current.logoPosition
      : current.logoPosition;
    const expressCheckoutLayout = has("expressCheckoutLayout")
      ? this._getFirstDropdownValue(values.expressCheckoutLayout) || current.expressCheckoutLayout || "Auto"
      : current.expressCheckoutLayout || "Auto";
    const headingFontFamily = has("headingFontFamily")
      ? this._getFirstDropdownValue(values.headingFontFamily) || current.headingFontFamily
      : current.headingFontFamily;
    const bodyFontFamily = has("bodyFontFamily")
      ? this._getFirstDropdownValue(values.bodyFontFamily) || current.bodyFontFamily
      : current.bodyFontFamily;
    const guestCheckoutPolicy = has("guestCheckoutPolicy")
      ? this._getFirstDropdownValue(values.guestCheckoutPolicy) || current.guestCheckoutPolicy || "AllowGuest"
      : current.guestCheckoutPolicy || "AllowGuest";
    const companyFieldMode = has("companyFieldMode")
      ? this._getFirstDropdownValue(values.companyFieldMode) || current.companyFieldMode || "Optional"
      : current.companyFieldMode || "Optional";

    this._isDirty = true;
    this._configuration = {
      ...this._configuration,
      checkout: {
        ...current,
        headerBackgroundImageMediaKey: has("headerBackgroundImageMediaKey")
          ? this._getSingleMediaPickerValue(values.headerBackgroundImageMediaKey)
          : current.headerBackgroundImageMediaKey,
        logoPosition,
        logoMaxWidth: has("logoMaxWidth")
          ? this._getNumberFromPropertyValue(values.logoMaxWidth, current.logoMaxWidth)
          : current.logoMaxWidth,
        expressCheckoutLayout,
        headingFontFamily,
        bodyFontFamily,
        guestCheckoutPolicy,
        companyFieldMode,
        showAddressTwoField: has("showAddressTwoField")
          ? this._getBooleanFromPropertyValue(values.showAddressTwoField, current.showAddressTwoField ?? true)
          : (current.showAddressTwoField ?? true),
        billingPhoneRequired: has("billingPhoneRequired")
          ? this._getBooleanFromPropertyValue(values.billingPhoneRequired, current.billingPhoneRequired)
          : current.billingPhoneRequired,
        showMarketingOptIn: has("showMarketingOptIn")
          ? this._getBooleanFromPropertyValue(values.showMarketingOptIn, current.showMarketingOptIn ?? true)
          : (current.showMarketingOptIn ?? true),
        defaultMarketingOptIn: has("defaultMarketingOptIn")
          ? this._getBooleanFromPropertyValue(values.defaultMarketingOptIn, current.defaultMarketingOptIn ?? false)
          : (current.defaultMarketingOptIn ?? false),
        requireMarketingDoubleOptIn: has("requireMarketingDoubleOptIn")
          ? this._getBooleanFromPropertyValue(
              values.requireMarketingDoubleOptIn,
              current.requireMarketingDoubleOptIn ?? false,
            )
          : (current.requireMarketingDoubleOptIn ?? false),
        hideGiftCardInputWhenUnused: has("hideGiftCardInputWhenUnused")
          ? this._getBooleanFromPropertyValue(
              values.hideGiftCardInputWhenUnused,
              current.hideGiftCardInputWhenUnused ?? false,
            )
          : (current.hideGiftCardInputWhenUnused ?? false),
        showOrderNotes: has("showOrderNotes")
          ? this._getBooleanFromPropertyValue(values.showOrderNotes, current.showOrderNotes ?? false)
          : (current.showOrderNotes ?? false),
        showDeliveryInstructions: has("showDeliveryInstructions")
          ? this._getBooleanFromPropertyValue(
              values.showDeliveryInstructions,
              current.showDeliveryInstructions ?? false,
            )
          : (current.showDeliveryInstructions ?? false),
        showGiftOptions: has("showGiftOptions")
          ? this._getBooleanFromPropertyValue(values.showGiftOptions, current.showGiftOptions ?? false)
          : (current.showGiftOptions ?? false),
        confirmationRedirectUrl: has("confirmationRedirectUrl")
          ? this._getStringOrNullFromPropertyValue(values.confirmationRedirectUrl)
          : current.confirmationRedirectUrl,
        customScriptUrl: has("customScriptUrl")
          ? this._getStringOrNullFromPropertyValue(values.customScriptUrl)
          : current.customScriptUrl,
        orderTerms: {
          ...current.orderTerms,
          showCheckbox: has("orderTermsShowCheckbox")
            ? this._getBooleanFromPropertyValue(values.orderTermsShowCheckbox, current.orderTerms.showCheckbox)
            : current.orderTerms.showCheckbox,
          checkboxText: has("orderTermsCheckboxText")
            ? ((typeof values.orderTermsCheckboxText === "string"
                ? values.orderTermsCheckboxText
                : undefined) ?? current.orderTerms.checkboxText)
            : current.orderTerms.checkboxText,
          checkboxRequired: has("orderTermsCheckboxRequired")
            ? this._getBooleanFromPropertyValue(
                values.orderTermsCheckboxRequired,
                current.orderTerms.checkboxRequired,
              )
            : current.orderTerms.checkboxRequired,
        },
      },
    };
    this._markDirty();
  }

  private _getAbandonedCheckoutDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    return [
      { alias: "enabled", value: configuration.abandonedCheckout.enabled },
      { alias: "requireMarketingConsent", value: configuration.abandonedCheckout.requireMarketingConsent },
      { alias: "abandonmentThresholdHours", value: configuration.abandonedCheckout.abandonmentThresholdHours },
      { alias: "recoveryExpiryDays", value: configuration.abandonedCheckout.recoveryExpiryDays },
      { alias: "checkIntervalMinutes", value: configuration.abandonedCheckout.checkIntervalMinutes },
      { alias: "firstEmailDelayHours", value: configuration.abandonedCheckout.firstEmailDelayHours },
      { alias: "reminderEmailDelayHours", value: configuration.abandonedCheckout.reminderEmailDelayHours },
      { alias: "finalEmailDelayHours", value: configuration.abandonedCheckout.finalEmailDelayHours },
      { alias: "maxRecoveryEmails", value: configuration.abandonedCheckout.maxRecoveryEmails },
      { alias: "finishedRetentionDays", value: configuration.abandonedCheckout.finishedRetentionDays },
    ];
  }

  private _handleAbandonedCheckoutDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    this._isDirty = true;

    const rawMaxEmails = this._getNumberFromPropertyValue(
      values.maxRecoveryEmails,
      this._configuration.abandonedCheckout.maxRecoveryEmails,
    );

    const rawRetentionDays = this._getNumberFromPropertyValue(
      values.finishedRetentionDays,
      this._configuration.abandonedCheckout.finishedRetentionDays,
    );

    this._configuration = {
      ...this._configuration,
      abandonedCheckout: {
        ...this._configuration.abandonedCheckout,
        enabled: this._getBooleanFromPropertyValue(
          values.enabled,
          this._configuration.abandonedCheckout.enabled,
        ),
        requireMarketingConsent: this._getBooleanFromPropertyValue(
          values.requireMarketingConsent,
          this._configuration.abandonedCheckout.requireMarketingConsent,
        ),
        abandonmentThresholdHours: this._getNumberFromPropertyValue(
          values.abandonmentThresholdHours,
          this._configuration.abandonedCheckout.abandonmentThresholdHours,
        ),
        recoveryExpiryDays: this._getNumberFromPropertyValue(
          values.recoveryExpiryDays,
          this._configuration.abandonedCheckout.recoveryExpiryDays,
        ),
        checkIntervalMinutes: this._getNumberFromPropertyValue(
          values.checkIntervalMinutes,
          this._configuration.abandonedCheckout.checkIntervalMinutes,
        ),
        firstEmailDelayHours: this._getNumberFromPropertyValue(
          values.firstEmailDelayHours,
          this._configuration.abandonedCheckout.firstEmailDelayHours,
        ),
        reminderEmailDelayHours: this._getNumberFromPropertyValue(
          values.reminderEmailDelayHours,
          this._configuration.abandonedCheckout.reminderEmailDelayHours,
        ),
        finalEmailDelayHours: this._getNumberFromPropertyValue(
          values.finalEmailDelayHours,
          this._configuration.abandonedCheckout.finalEmailDelayHours,
        ),
        maxRecoveryEmails: Math.max(0, Math.min(3, Math.trunc(rawMaxEmails))),
        finishedRetentionDays: Math.max(0, Math.min(3650, Math.trunc(rawRetentionDays))),
      },
    };
    this._markDirty();
  }

  private _getEmailSettingsDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    return [
      { alias: "defaultFromAddress", value: configuration.email.defaultFromAddress ?? "" },
      { alias: "defaultFromName", value: configuration.email.defaultFromName ?? "" },
      { alias: "defaultReplyToAddress", value: configuration.email.defaultReplyToAddress ?? "" },
      {
        alias: "headerLogoMediaKey",
        value: configuration.email.headerLogoMediaKey
          ? this._createMediaPickerValue([configuration.email.headerLogoMediaKey])
          : [],
      },
      { alias: "defaultFooterText", value: configuration.email.defaultFooterText ?? "" },
      { alias: "themeFontFamily", value: [configuration.email.theme.fontFamily] },
    ];
  }

  private _handleEmailSettingsDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    this._isDirty = true;
    const fontFamily =
      this._getFirstDropdownValue(values.themeFontFamily) || this._configuration.email.theme.fontFamily;

    this._configuration = {
      ...this._configuration,
      email: {
        ...this._configuration.email,
        defaultFromAddress: this._getStringOrNullFromPropertyValue(values.defaultFromAddress),
        defaultFromName: this._getStringOrNullFromPropertyValue(values.defaultFromName),
        defaultReplyToAddress: this._getStringOrNullFromPropertyValue(values.defaultReplyToAddress),
        headerLogoMediaKey: this._getSingleMediaPickerValue(values.headerLogoMediaKey),
        defaultFooterText: this._getStringOrNullFromPropertyValue(values.defaultFooterText),
        theme: {
          ...this._configuration.email.theme,
          fontFamily,
        },
      },
    };
    this._markDirty();
  }

  private _getUcpDatasetValue(): UmbPropertyValueData[] {
    const configuration = this._configuration!;
    const ucp = configuration.ucp;
    return [
      { alias: "publicBaseUrl", value: ucp.publicBaseUrl ?? "" },
      { alias: "allowedAgents", value: ucp.allowedAgents?.join("\n") ?? "" },
      { alias: "capabilityCheckout", value: ucp.capabilityCheckout ?? UCP_TOGGLE_DEFAULTS.capabilityCheckout },
      { alias: "capabilityOrder", value: ucp.capabilityOrder ?? UCP_TOGGLE_DEFAULTS.capabilityOrder },
      { alias: "capabilityCart", value: ucp.capabilityCart ?? UCP_TOGGLE_DEFAULTS.capabilityCart },
      { alias: "capabilityIdentityLinking", value: ucp.capabilityIdentityLinking ?? UCP_TOGGLE_DEFAULTS.capabilityIdentityLinking },
      { alias: "capabilityCatalogSearch", value: ucp.capabilityCatalogSearch ?? UCP_TOGGLE_DEFAULTS.capabilityCatalogSearch },
      { alias: "capabilityCatalogLookup", value: ucp.capabilityCatalogLookup ?? UCP_TOGGLE_DEFAULTS.capabilityCatalogLookup },
      { alias: "extensionDiscount", value: ucp.extensionDiscount ?? UCP_TOGGLE_DEFAULTS.extensionDiscount },
      { alias: "extensionFulfillment", value: ucp.extensionFulfillment ?? UCP_TOGGLE_DEFAULTS.extensionFulfillment },
      { alias: "extensionBuyerConsent", value: ucp.extensionBuyerConsent ?? UCP_TOGGLE_DEFAULTS.extensionBuyerConsent },
      { alias: "extensionAp2Mandates", value: ucp.extensionAp2Mandates ?? UCP_TOGGLE_DEFAULTS.extensionAp2Mandates },
      { alias: "webhookTimeoutSeconds", value: ucp.webhookTimeoutSeconds ?? "" },
    ];
  }

  private _handleUcpDatasetChange(e: Event): void {
    if (!this._configuration) return;
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const existing = this._configuration.ucp;

    const rawAgents = this._getStringOrNullFromPropertyValue(values.allowedAgents);
    const allowedAgents = rawAgents
      ? rawAgents.split(/[\n,]+/).map((s) => s.trim()).filter((s) => s.length > 0)
      : null;

    this._isDirty = true;
    this._configuration = {
      ...this._configuration,
      ucp: {
        ...existing,
        publicBaseUrl: this._getStringOrNullFromPropertyValue(values.publicBaseUrl),
        allowedAgents,
        capabilityCheckout: this._getNullableBoolFromPropertyValue(values.capabilityCheckout),
        capabilityOrder: this._getNullableBoolFromPropertyValue(values.capabilityOrder),
        capabilityCart: this._getNullableBoolFromPropertyValue(values.capabilityCart),
        capabilityIdentityLinking: this._getNullableBoolFromPropertyValue(values.capabilityIdentityLinking),
        capabilityCatalogSearch: this._getNullableBoolFromPropertyValue(values.capabilityCatalogSearch),
        capabilityCatalogLookup: this._getNullableBoolFromPropertyValue(values.capabilityCatalogLookup),
        extensionDiscount: this._getNullableBoolFromPropertyValue(values.extensionDiscount),
        extensionFulfillment: this._getNullableBoolFromPropertyValue(values.extensionFulfillment),
        extensionBuyerConsent: this._getNullableBoolFromPropertyValue(values.extensionBuyerConsent),
        extensionAp2Mandates: this._getNullableBoolFromPropertyValue(values.extensionAp2Mandates),
        webhookTimeoutSeconds: this._getNullableIntFromPropertyValue(values.webhookTimeoutSeconds),
      },
    };
    this._markDirty();
  }

  private async _handleSwitchStoreMode(targetMode: StoreModeValue): Promise<void> {
    if (!this._configuration || this._isLoading || this._isSwitchingMode) return;

    const switchLoadRequestId = this.#loadRequestId;
    const switchActiveStoreId = getActiveStoreId();

    const isUpgrading = targetMode === "advanced";
    const confirmModal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: isUpgrading
          ? localizeTerm(
              this,
              "merchelloSettings_upgradeToEnterpriseHeadline",
              "Upgrade to Multi-Warehouse / Enterprise Mode",
            )
          : localizeTerm(
              this,
              "merchelloSettings_switchToSimpleModeHeadline",
              "Switch to Simple Mode",
            ),
        content: isUpgrading
          ? localizeTerm(
              this,
              "merchelloSettings_upgradeToEnterpriseContent",
              "This enables Warehouses, Suppliers, per-warehouse inventory, and 3PL Fulfilment Providers. Your existing store location, products, and shipping rates stay completely intact.",
            )
          : localizeTerm(
              this,
              "merchelloSettings_switchToSimpleModeContent",
              "This simplifies the backoffice to a single managed Shipping section and unified product inventory. Requires one or fewer active warehouses.",
            ),
        confirmLabel: isUpgrading
          ? localizeTerm(
              this,
              "merchelloSettings_upgradeToEnterpriseButton",
              "Upgrade to Enterprise",
            )
          : localizeTerm(
              this,
              "merchelloSettings_switchToSimpleModeHeadline",
              "Switch to Simple Mode",
            ),
        color: isUpgrading ? "positive" : undefined,
      },
    });

    try {
      await confirmModal?.onSubmit();
    } catch {
      return;
    }

    if (!this.isConnected || switchLoadRequestId !== this.#loadRequestId || getActiveStoreId() !== switchActiveStoreId) {
      return;
    }
    this._isSwitchingMode = true;

    const { data, error } = await MerchelloApi.switchStoreMode(targetMode);
    if (!this.isConnected) return;
    this._isSwitchingMode = false;

    if (
      switchLoadRequestId !== this.#loadRequestId ||
      getActiveStoreId() !== switchActiveStoreId ||
      !this._configuration
    ) {
      return;
    }

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_couldNotSwitchModeHeadline",
            "Could not switch store mode",
          ),
          message:
            error?.message ??
            localizeTerm(
              this,
              "merchelloSettings_couldNotSwitchModeMessage",
              "Store mode could not be updated.",
            ),
        },
      });
      return;
    }

    // Preserve any unsaved edits across tabs while updating store mode state.
    this._configuration = {
      ...this._configuration,
      store: {
        ...this._configuration.store,
        storeMode: data.store.storeMode,
        defaultWarehouseId: data.store.defaultWarehouseId,
        setupCompleted: data.store.setupCompleted,
      },
    };
    await refreshStoreSettings();
    requestMerchelloTreeReload(this);

    this.#notificationContext?.peek("positive", {
      data: {
        headline: isUpgrading
          ? localizeTerm(
              this,
              "merchelloSettings_enterpriseModeEnabledHeadline",
              "Enterprise mode enabled",
            )
          : localizeTerm(
              this,
              "merchelloSettings_simpleModeEnabledHeadline",
              "Simple mode enabled",
            ),
        message: isUpgrading
          ? localizeTerm(
              this,
              "merchelloSettings_enterpriseModeEnabledMessage",
              "Warehouses, Suppliers, and Fulfilment Providers are now available in the sidebar.",
            )
          : localizeTerm(
              this,
              "merchelloSettings_simpleModeEnabledMessage",
              "Backoffice simplified to single-location Shipping and Inventory.",
            ),
      },
    });
  }

  private _renderStoreTab(): unknown {
    const store = this._configuration!.store;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const isSimple = store.storeMode !== "advanced";
    const currencyOptions = this._currencies.map((c) => ({
      name: `${c.code} (${c.symbol}) — ${c.name}`,
      value: c.code,
      selected: c.code.toUpperCase() === (store.storeCurrencyCode ?? "USD").toUpperCase(),
    }));
    const countryOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_useDefaultFallback", "Use default fallback"),
        value: "",
        selected: !store.defaultShippingCountry,
      },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code.toUpperCase() === (store.defaultShippingCountry ?? "").toUpperCase(),
      })),
    ];

    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloSettings_storeModeHeadline", "Store Mode")}>
        <div class="store-mode-row">
          <div class="store-mode-info">
            <div class="store-mode-title">
              <strong>
                ${isSimple
                  ? localizeTerm(this, "merchelloSettings_simpleStoreTitle", "Simple Store")
                  : localizeTerm(
                      this,
                      "merchelloSettings_enterpriseStoreTitle",
                      "Multi-Warehouse / Enterprise",
                    )}
              </strong>
              <uui-tag color=${isSimple ? "positive" : "default"} look="secondary">
                ${isSimple
                  ? localizeTerm(
                      this,
                      "merchelloSettings_simpleStoreTag",
                      "Single Location + Split Shipments",
                    )
                  : localizeTerm(
                      this,
                      "merchelloSettings_enterpriseStoreTag",
                      "Full Enterprise",
                    )}
              </uui-tag>
            </div>
            <p class="store-mode-description">
              ${isSimple
                ? localizeTerm(
                    this,
                    "merchelloSettings_simpleStoreDescription",
                    "Using a single managed shipping location with simplified Shipping and Inventory screens. Multiple split shipments per order remain fully supported.",
                  )
                : localizeTerm(
                    this,
                    "merchelloSettings_enterpriseStoreDescription",
                    "Full access to Warehouses, Suppliers, multi-warehouse stock routing, and 3PL Fulfilment Providers.",
                  )}
            </p>
          </div>
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <div class="store-mode-actions">
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_openOverviewAndSetupLabel",
                      "Open Overview & Setup",
                    )}
                    href=${getOverviewDashboardHref()}>
                    ${localizeTerm(
                      this,
                      "merchelloSettings_overviewAndSetup",
                      "Overview & Setup",
                    )}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    label=${isSimple
                      ? localizeTerm(
                          this,
                          "merchelloSettings_upgradeToEnterpriseAria",
                          "Upgrade to Multi-Warehouse / Enterprise",
                        )
                      : localizeTerm(
                          this,
                          "merchelloSettings_switchToSimpleModeHeadline",
                          "Switch to Simple Mode",
                        )}
                    .state=${this._isSwitchingMode ? "waiting" : undefined}
                    ?disabled=${this._isSwitchingMode}
                    @click=${() => this._handleSwitchStoreMode(isSimple ? "advanced" : "simple")}>
                    ${isSimple
                      ? localizeTerm(
                          this,
                          "merchelloSettings_upgradeToEnterpriseButton",
                          "Upgrade to Enterprise",
                        )
                      : localizeTerm(
                          this,
                          "merchelloSettings_switchToSimpleModeHeadline",
                          "Switch to Simple Mode",
                        )}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloCommon_store", "Store")}>
        <umb-property-layout
          label=${localizeTerm(this, "merchelloSettings_baseCurrencyLabel", "Base Currency")}
          description=${store.isCurrencyLocked
            ? localizeTerm(
                this,
                "merchelloSettings_baseCurrencyLockedDescription",
                "Currency is locked because orders already exist in this store.",
              )
            : localizeTerm(
                this,
                "merchelloSettings_baseCurrencyDescription",
                "Store currency used for product prices, basket storage, and accounting reports.",
              )}>
          <div slot="editor">
            ${store.isCurrencyLocked
              ? html`
                  <div
                    class="locked-field-value"
                    aria-label=${localizeTerm(
                      this,
                      "merchelloSettings_baseCurrencyLockedAria",
                      "Base Currency (locked)",
                    )}>
                    <uui-icon name="icon-lock"></uui-icon>
                    <span>
                      ${currencyOptions.find((o) => o.selected)?.name ??
                        (store.storeCurrencyCode ?? "USD").toUpperCase()}
                    </span>
                    <uui-tag look="secondary">
                      ${localizeTerm(this, "merchelloSettings_lockedTag", "Locked")}
                    </uui-tag>
                  </div>
                `
              : html`
                  <uui-select
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_baseCurrencyLabel",
                      "Base Currency",
                    )}
                    ?disabled=${!canWriteSettings}
                    .options=${currencyOptions}
                    @change=${(e: Event) => {
                      if (!canWriteSettings || !this._configuration) return;
                      const code = (e.target as HTMLSelectElement).value;
                      this._configuration = {
                        ...this._configuration,
                        store: {
                          ...this._configuration.store,
                          storeCurrencyCode: code,
                        },
                      };
                      this._markDirty();
                    }}>
                  </uui-select>
                `}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(
            this,
            "merchelloSettings_defaultShippingCountryLabel",
            "Default Shipping Country",
          )}
          description=${localizeTerm(
            this,
            "merchelloSettings_defaultShippingCountryDescription",
            "Default destination country used for initial storefront pricing and shipping estimates.",
          )}>
          <div slot="editor">
            <uui-select
              label=${localizeTerm(
                this,
                "merchelloSettings_defaultShippingCountryLabel",
                "Default Shipping Country",
              )}
              ?disabled=${!canWriteSettings}
              .options=${countryOptions}
              @change=${(e: Event) => {
                if (!canWriteSettings || !this._configuration) return;
                const code = (e.target as HTMLSelectElement).value || null;
                this._configuration = {
                  ...this._configuration,
                  store: {
                    ...this._configuration.store,
                    defaultShippingCountry: code,
                  },
                };
                this._markDirty();
              }}>
            </uui-select>
          </div>
        </umb-property-layout>

        <umb-property-dataset
          .value=${this._getStoreSettingsDatasetValue()}
          @change=${this._handleStoreSettingsDatasetChange}>
          <umb-property
            alias="invoiceNumberPrefix"
            label=${localizeTerm(this, "merchelloSettings_invoicePrefixLabel", "Invoice Prefix")}
            description=${localizeTerm(
              this,
              "merchelloSettings_invoicePrefixDescription",
              "Prefix used when generating invoice numbers.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>

          <umb-property
            alias="name"
            label=${localizeTerm(this, "merchelloSettings_storeNameLabel", "Store Name")}
            description=${localizeTerm(
              this,
              "merchelloSettings_storeNameDescription",
              "Displayed in checkout and customer-facing views.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>

          <umb-property
            alias="email"
            label=${localizeTerm(this, "merchelloSettings_storeEmailLabel", "Store Email")}
            description=${localizeTerm(
              this,
              "merchelloSettings_storeEmailDescription",
              "Primary contact email used for store communications and support contact links.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="phone"
            label=${localizeTerm(this, "merchelloCommon_phone", "Phone")}
            description=${localizeTerm(
              this,
              "merchelloSettings_storePhoneDescription",
              "Store contact number shown in customer-facing checkout and email footer areas.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>

          <umb-property
            alias="logoMediaKey"
            label=${localizeTerm(this, "merchelloSettings_logoLabel", "Logo")}
            description=${localizeTerm(
              this,
              "merchelloSettings_logoDescription",
              "Media item used as the store logo. Use PNG or JPEG for PDF invoices, packing slips, and quotes (SVG and WebP are not supported in PDFs).",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.MediaPicker.Single"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationLimit", value: { min: 0, max: 1 } }]}>
          </umb-property>

          <umb-property
            alias="websiteUrl"
            label=${localizeTerm(this, "merchelloSettings_websiteUrlLabel", "Website URL")}
            description=${localizeTerm(
              this,
              "merchelloSettings_websiteUrlDescription",
              "Public storefront base URL. Leave blank to automatically use the current store URL from the active request.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="address"
            label=${localizeTerm(this, "merchelloCommon_address", "Address")}
            description=${localizeTerm(
              this,
              "merchelloSettings_storeAddressDescription",
              "Store address shown in email footers and customer statement PDFs.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="taxRegistrationNumber"
            label=${localizeTerm(
              this,
              "merchelloSettings_taxRegistrationNumberLabel",
              "VAT / Tax Registration Number",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_taxRegistrationNumberDescription",
              "Optional VAT, GST, or tax registration number printed on PDF invoices, packing slips, and quotes.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="documentFooterNotes"
            label=${localizeTerm(
              this,
              "merchelloSettings_documentFooterNotesLabel",
              "PDF Document Footer Notes",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_documentFooterNotesDescription",
              "Optional notes printed in the footer of PDF invoices, packing slips, and quotes (up to 1,000 characters; up to 6 wrapped lines appear on PDFs).",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
            ?readonly=${!canWriteSettings}>
          </umb-property>

          <umb-property
            alias="displayPricesIncTax"
            label=${localizeTerm(
              this,
              "merchelloSettings_displayPricesIncTaxLabel",
              "Display Prices Inc Tax",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_displayPricesIncTaxDescription",
              "Controls whether storefront prices are shown including tax by default.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="showStockLevels"
            label=${localizeTerm(
              this,
              "merchelloSettings_showStockLevelsLabel",
              "Show Stock Levels",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_showStockLevelsDescription",
              "Shows available stock quantities on product-facing views when enabled.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="lowStockThreshold"
            label=${localizeTerm(
              this,
              "merchelloSettings_lowStockThresholdLabel",
              "Low Stock Threshold",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_lowStockThresholdDescription",
              "Inventory count at or below this value is considered low stock.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 0 } }]}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      ${this._renderOrderCalculationAndNumberingBox()}

      ${this._renderBackInStockBox()}

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_invoiceRemindersHeadline",
          "Invoice Reminders",
        )}>
        <umb-property-dataset
          .value=${this._getInvoiceRemindersDatasetValue()}
          @change=${this._handleInvoiceRemindersDatasetChange}>
          <umb-property
            alias="reminderDaysBeforeDue"
            label=${localizeTerm(
              this,
              "merchelloSettings_reminderDaysBeforeDueLabel",
              "Reminder Days Before Due",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_reminderDaysBeforeDueDescription",
              "How many days before an invoice due date to send the first reminder.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 0 } }]}>
          </umb-property>
          <umb-property
            alias="overdueReminderIntervalDays"
            label=${localizeTerm(
              this,
              "merchelloSettings_overdueReminderIntervalLabel",
              "Overdue Reminder Interval Days",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_overdueReminderIntervalDescription",
              "Number of days between overdue reminder emails.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 1 } }]}>
          </umb-property>
          <umb-property
            alias="maxOverdueReminders"
            label=${localizeTerm(
              this,
              "merchelloSettings_maxOverdueRemindersLabel",
              "Max Overdue Reminders",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_maxOverdueRemindersDescription",
              "Maximum number of overdue reminders to send per invoice.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 0 } }]}>
          </umb-property>
          <umb-property
            alias="checkIntervalHours"
            label=${localizeTerm(
              this,
              "merchelloSettings_checkIntervalHoursLabel",
              "Check Interval Hours",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_checkIntervalHoursDescription",
              "How often the reminder job checks for invoices that need reminder emails.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 1 } }]}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

    `;
  }

  private _renderBackInStockBox(): unknown {
    const bis = this._getBackInStockConfig();
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const enabledLabel = localizeTerm(
      this,
      "merchelloSettings_backInStockEnabledLabel",
      "Enable Back-in-Stock Waitlist",
    );
    const minStockLabel = localizeTerm(
      this,
      "merchelloSettings_backInStockMinStockLabel",
      "Minimum Available Stock to Notify",
    );
    const batchSizeLabel = localizeTerm(
      this,
      "merchelloSettings_backInStockBatchSizeLabel",
      "Notification Batch Size",
    );
    const maxPerRunLabel = localizeTerm(
      this,
      "merchelloSettings_backInStockMaxPerRunLabel",
      "Max Notifications Per Run",
    );
    const expireDaysLabel = localizeTerm(
      this,
      "merchelloSettings_backInStockExpireDaysLabel",
      "Expire Subscriptions After (Days)",
    );
    const finishedRetentionDaysLabel = localizeTerm(
      this,
      "merchelloSettings_backInStockFinishedRetentionDaysLabel",
      "Delete Finished Records After (Days)",
    );

    const manageWaitlistLabel = localizeTerm(
      this,
      "merchelloSettings_manageWaitlistLink",
      "Manage Waitlist",
    );

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_backInStockHeadline",
          "Back-in-Stock Waitlist",
        )}>
        <div slot="header-actions">
          <uui-button look="secondary" compact label=${manageWaitlistLabel} href=${getInventoryWaitlistHref()}>
            ${manageWaitlistLabel}
          </uui-button>
        </div>
        <umb-property-layout
          label=${enabledLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_backInStockEnabledDescription",
            "Allow shoppers to sign up for email alerts on out-of-stock products and automatically send batched restock emails when stock returns.",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${enabledLabel}
              .checked=${bis.enabled}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                this._updateBackInStockConfig({
                  enabled: (e.target as HTMLInputElement).checked,
                })}>
              <uui-visually-hidden>${enabledLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        ${bis.enabled
          ? html`
              <umb-property-layout
                label=${minStockLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_backInStockMinStockDescription",
                  "Minimum sellable units required before restock alert emails are triggered.",
                )}>
                <div slot="editor">
                  <uui-input
                    label=${minStockLabel}
                    type="number"
                    min="1"
                    max="10000"
                    ?disabled=${!canWriteSettings}
                    ?error=${Boolean(this._numericErrors.backInStockMinimumAvailableStock)}
                    .value=${this._numericDrafts.backInStockMinimumAvailableStock ?? String(bis.minimumAvailableStock)}
                    @input=${(e: Event) =>
                      this._handleIntegerDraftInput(
                        "backInStockMinimumAvailableStock",
                        (e.target as HTMLInputElement).value,
                        1,
                        10000,
                        localizeTerm(
                          this,
                          "merchelloSettings_rangeErrorMin1Max10000",
                          "Enter a whole number between 1 and 10,000.",
                        ),
                        (val) => this._updateBackInStockConfig({ minimumAvailableStock: val }),
                      )}
                  ></uui-input>
                  ${this._numericErrors.backInStockMinimumAvailableStock
                    ? html`<div class="field-error" role="alert">${this._numericErrors.backInStockMinimumAvailableStock}</div>`
                    : nothing}
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${batchSizeLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_backInStockBatchSizeDescription",
                  "Maximum waitlisted shoppers to notify per product per restock batch (oldest sign-ups first).",
                )}>
                <div slot="editor">
                  <uui-input
                    label=${batchSizeLabel}
                    type="number"
                    min="1"
                    max="1000"
                    ?disabled=${!canWriteSettings}
                    ?error=${Boolean(this._numericErrors.backInStockNotificationBatchSize)}
                    .value=${this._numericDrafts.backInStockNotificationBatchSize ?? String(bis.notificationBatchSize)}
                    @input=${(e: Event) =>
                      this._handleIntegerDraftInput(
                        "backInStockNotificationBatchSize",
                        (e.target as HTMLInputElement).value,
                        1,
                        1000,
                        localizeTerm(
                          this,
                          "merchelloSettings_rangeErrorMin1Max1000",
                          "Enter a whole number between 1 and 1,000.",
                        ),
                        (val) => this._updateBackInStockConfig({ notificationBatchSize: val }),
                      )}
                  ></uui-input>
                  ${this._numericErrors.backInStockNotificationBatchSize
                    ? html`<div class="field-error" role="alert">${this._numericErrors.backInStockNotificationBatchSize}</div>`
                    : nothing}
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${maxPerRunLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_backInStockMaxPerRunDescription",
                  "Total restock emails sent per background run across all products to protect sender reputation.",
                )}>
                <div slot="editor">
                  <uui-input
                    label=${maxPerRunLabel}
                    type="number"
                    min="1"
                    max="5000"
                    ?disabled=${!canWriteSettings}
                    ?error=${Boolean(this._numericErrors.backInStockMaxNotificationsPerRun)}
                    .value=${this._numericDrafts.backInStockMaxNotificationsPerRun ?? String(bis.maxNotificationsPerRun)}
                    @input=${(e: Event) =>
                      this._handleIntegerDraftInput(
                        "backInStockMaxNotificationsPerRun",
                        (e.target as HTMLInputElement).value,
                        1,
                        5000,
                        localizeTerm(
                          this,
                          "merchelloSettings_rangeErrorMin1Max5000",
                          "Enter a whole number between 1 and 5,000.",
                        ),
                        (val) => this._updateBackInStockConfig({ maxNotificationsPerRun: val }),
                      )}
                  ></uui-input>
                  ${this._numericErrors.backInStockMaxNotificationsPerRun
                    ? html`<div class="field-error" role="alert">${this._numericErrors.backInStockMaxNotificationsPerRun}</div>`
                    : nothing}
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${expireDaysLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_backInStockExpireDaysDescription",
                  "Automatically expire unnotified waitlist entries after this many days (0 = never expire).",
                )}>
                <div slot="editor">
                  <uui-input
                    label=${expireDaysLabel}
                    type="number"
                    min="0"
                    max="3650"
                    ?disabled=${!canWriteSettings}
                    ?error=${Boolean(this._numericErrors.backInStockExpireAfterDays)}
                    .value=${this._numericDrafts.backInStockExpireAfterDays ?? String(bis.expireAfterDays)}
                    @input=${(e: Event) =>
                      this._handleIntegerDraftInput(
                        "backInStockExpireAfterDays",
                        (e.target as HTMLInputElement).value,
                        0,
                        3650,
                        localizeTerm(
                          this,
                          "merchelloSettings_rangeErrorMin0Max3650",
                          "Enter a whole number between 0 and 3,650.",
                        ),
                        (val) => this._updateBackInStockConfig({ expireAfterDays: val }),
                      )}
                  ></uui-input>
                  ${this._numericErrors.backInStockExpireAfterDays
                    ? html`<div class="field-error" role="alert">${this._numericErrors.backInStockExpireAfterDays}</div>`
                    : nothing}
                </div>
              </umb-property-layout>
            `
          : nothing}

        <umb-property-layout
          label=${finishedRetentionDaysLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_backInStockFinishedRetentionDaysDescription",
            "Automatically delete notified, unsubscribed, and expired waitlist entries after this many days (0 = keep forever).",
          )}>
          <div slot="editor">
            <uui-input
              label=${finishedRetentionDaysLabel}
              type="number"
              min="0"
              max="3650"
              ?disabled=${!canWriteSettings}
              ?error=${Boolean(this._numericErrors.backInStockFinishedRetentionDays)}
              .value=${this._numericDrafts.backInStockFinishedRetentionDays ?? String(bis.finishedRetentionDays)}
              @input=${(e: Event) =>
                this._handleIntegerDraftInput(
                  "backInStockFinishedRetentionDays",
                  (e.target as HTMLInputElement).value,
                  0,
                  3650,
                  localizeTerm(
                    this,
                    "merchelloSettings_rangeErrorMin0Max3650",
                    "Enter a whole number between 0 and 3,650.",
                  ),
                  (val) => this._updateBackInStockConfig({ finishedRetentionDays: val }),
                )}
            ></uui-input>
            ${this._numericErrors.backInStockFinishedRetentionDays
              ? html`<div class="field-error" role="alert">${this._numericErrors.backInStockFinishedRetentionDays}</div>`
              : nothing}
          </div>
        </umb-property-layout>
      </uui-box>
    `;
  }

  private _getPolicyPreviewHref(configuredUrl: string | null | undefined, builtInPath: string): string {
    const trimmed = configuredUrl?.trim();
    if (trimmed) {
      if (trimmed.startsWith("/") && !trimmed.startsWith("//")) {
        return trimmed;
      }
      if (/^https?:\/\//i.test(trimmed)) {
        return trimmed;
      }
    }
    const base = this._configuration?.store.websiteUrl?.trim().replace(/\/+$/, "");
    if (base && /^https?:\/\//i.test(base)) {
      return `${base}${builtInPath}`;
    }
    return builtInPath;
  }

  private _renderPolicyPreviewTermsText(rawText: string, accentColor: string): unknown {
    const tokenPattern = /\{(terms|privacy|refund|shipping):([^}]+)\}/gi;
    const parts: unknown[] = [];
    let lastIndex = 0;
    let match: RegExpExecArray | null;
    while ((match = tokenPattern.exec(rawText)) !== null) {
      if (match.index > lastIndex) {
        parts.push(rawText.slice(lastIndex, match.index));
      }
      parts.push(
        html`<span class="checkout-preview-policy-link" style=${`color:${accentColor};`}>${match[2]}</span>`,
      );
      lastIndex = match.index + match[0].length;
    }
    if (lastIndex < rawText.length) {
      parts.push(rawText.slice(lastIndex));
    }
    return parts;
  }

  private _renderPoliciesTab(): unknown {
    const configuration = this._configuration!;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const datasetValue = this._getPoliciesDatasetValue();
    const refundPreviewHref = this._getPolicyPreviewHref(
      configuration.policies.refundPolicyUrl,
      "/checkout/refund-policy",
    );
    const shippingPreviewHref = this._getPolicyPreviewHref(
      configuration.policies.shippingPolicyUrl,
      "/checkout/shipping-policy",
    );

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSettings_termsPolicyHeadline", "Terms & Conditions")}>
        <umb-property-dataset
          .value=${datasetValue.filter((v) => v.alias === "termsUrl" || v.alias === "termsContent")}
          @change=${this._handlePoliciesDatasetChange}>
          <umb-property
            alias="termsUrl"
            label=${localizeTerm(
              this,
              "merchelloSettings_termsUrlLabel",
              "Terms & Conditions URL",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_termsUrlDescription",
              "Public URL or path (e.g. /terms) linked in the checkout footer and UCP sessions.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="termsContent"
            label=${localizeTerm(this, "merchelloSettings_termsContentLabel", "Terms Content")}
            description=${localizeTerm(
              this,
              "merchelloSettings_termsContentDescription",
              "Rich content rendered in the checkout Terms side-pane modal when using the {terms:...} checkbox token.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Tiptap"
            ?readonly=${!canWriteSettings}
            .config=${this._descriptionEditorConfig}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloSettings_privacyPolicyHeadline", "Privacy Policy")}>
        <umb-property-dataset
          .value=${datasetValue.filter((v) => v.alias === "privacyUrl" || v.alias === "privacyContent")}
          @change=${this._handlePoliciesDatasetChange}>
          <umb-property
            alias="privacyUrl"
            label=${localizeTerm(
              this,
              "merchelloSettings_privacyUrlLabel",
              "Privacy Policy URL",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_privacyUrlDescription",
              "Public URL or path (e.g. /privacy) linked in the checkout footer and UCP sessions.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="privacyContent"
            label=${localizeTerm(
              this,
              "merchelloSettings_privacyContentLabel",
              "Privacy Content",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_privacyContentDescription",
              "Rich content rendered in the checkout Privacy side-pane modal when using the {privacy:...} checkbox token.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Tiptap"
            ?readonly=${!canWriteSettings}
            .config=${this._descriptionEditorConfig}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloSettings_refundPolicyHeadline", "Refund Policy")}>
        <uui-button
          slot="header-actions"
          look="secondary"
          compact
          href=${refundPreviewHref}
          target="_blank"
          rel="noopener noreferrer"
          label=${localizeTerm(this, "merchelloSettings_previewPolicyPage", "Preview page")}>
          <uui-icon name="icon-out"></uui-icon>
          ${localizeTerm(this, "merchelloSettings_previewPolicyPage", "Preview page")}
        </uui-button>
        <umb-property-dataset
          .value=${datasetValue.filter((v) => v.alias === "refundPolicyUrl" || v.alias === "refundPolicyContent")}
          @change=${this._handlePoliciesDatasetChange}>
          <umb-property
            alias="refundPolicyUrl"
            label=${localizeTerm(
              this,
              "merchelloSettings_refundPolicyUrlLabel",
              "Refund Policy URL",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_refundPolicyUrlDescription",
              "Optional public URL or path (e.g. /refund-policy) linked in the checkout footer. Leave blank to link to the built-in refund policy page when content is configured.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="refundPolicyContent"
            label=${localizeTerm(
              this,
              "merchelloSettings_refundPolicyContentLabel",
              "Refund Policy Content",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_refundPolicyContentDescription",
              "Rich content rendered on the built-in refund policy page (/checkout/refund-policy) and in the checkout side-pane modal when using the {refund:...} checkbox token.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Tiptap"
            ?readonly=${!canWriteSettings}
            .config=${this._descriptionEditorConfig}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloSettings_shippingPolicyHeadline", "Shipping Policy")}>
        <uui-button
          slot="header-actions"
          look="secondary"
          compact
          href=${shippingPreviewHref}
          target="_blank"
          rel="noopener noreferrer"
          label=${localizeTerm(this, "merchelloSettings_previewPolicyPage", "Preview page")}>
          <uui-icon name="icon-out"></uui-icon>
          ${localizeTerm(this, "merchelloSettings_previewPolicyPage", "Preview page")}
        </uui-button>
        <umb-property-dataset
          .value=${datasetValue.filter((v) => v.alias === "shippingPolicyUrl" || v.alias === "shippingPolicyContent")}
          @change=${this._handlePoliciesDatasetChange}>
          <umb-property
            alias="shippingPolicyUrl"
            label=${localizeTerm(
              this,
              "merchelloSettings_shippingPolicyUrlLabel",
              "Shipping Policy URL",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_shippingPolicyUrlDescription",
              "Optional public URL or path (e.g. /shipping-policy) linked in the checkout footer. Leave blank to link to the built-in shipping policy page when content is configured.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="shippingPolicyContent"
            label=${localizeTerm(
              this,
              "merchelloSettings_shippingPolicyContentLabel",
              "Shipping Policy Content",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_shippingPolicyContentDescription",
              "Rich content rendered on the built-in shipping policy page (/checkout/shipping-policy) and in the checkout side-pane modal when using the {shipping:...} checkbox token.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Tiptap"
            ?readonly=${!canWriteSettings}
            .config=${this._descriptionEditorConfig}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>
    `;
  }

  private _renderReturnsTab(): unknown {
    return html`
      ${this._renderReturnsPolicyBox()}
      <div class="instant-save-section-note" role="note">
        <uui-icon name="icon-info"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloSettings_returnReasonsInstantSaveNote",
            "Return reasons below save immediately as you add, edit, or reorder them. Returns & RMA Policy settings above are saved with Save settings.",
          )}
        </span>
      </div>
      <merchello-return-reasons-tab></merchello-return-reasons-tab>
    `;
  }

  private _renderReturnsPolicyBox(): unknown {
    const returns = this._getReturnsConfig();
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const selfServiceDisabled = !canWriteSettings || !returns.enableCustomerSelfServiceReturns;
    const enableSelfServiceLabel = localizeTerm(
      this,
      "merchelloSettings_enableSelfServiceReturnsLabel",
      "Customer Self-Service Returns",
    );
    const returnWindowLabel = localizeTerm(
      this,
      "merchelloSettings_returnWindowDaysLabel",
      "Return Window (Days)",
    );
    const requireShippedLabel = localizeTerm(
      this,
      "merchelloSettings_requireShippedForSelfServiceLabel",
      "Require Order Shipped",
    );
    const restockingFeeLabel = localizeTerm(
      this,
      "merchelloSettings_defaultRestockingFeeLabel",
      "Default Restocking Fee (%)",
    );
    const autoRestockLabel = localizeTerm(
      this,
      "merchelloSettings_autoRestockDefaultLabel",
      "Auto-Restock Resellable Items by Default",
    );
    const resolutionError = this._hasReturnsResolutionError()
      ? localizeTerm(
          this,
          "merchelloSettings_returnsResolutionRequiredError",
          "Enable at least one self-service return resolution (Refund, Store Credit, or Exchange).",
        )
      : null;

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_returnsPolicyHeadline",
          "Returns & RMA Policy",
        )}
      >
        <umb-property-layout
          label=${enableSelfServiceLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_enableSelfServiceReturnsDescription",
            "Allow signed-in customers to request returns and submit return tracking from the Account Portal.",
          )}
        >
          <div slot="editor">
            <uui-toggle
              label=${enableSelfServiceLabel}
              .checked=${returns.enableCustomerSelfServiceReturns}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                this._updateReturnsConfig({
                  enableCustomerSelfServiceReturns: (e.target as HTMLInputElement).checked,
                })}
            >
              <uui-visually-hidden>${enableSelfServiceLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <div class="dependent-group ${returns.enableCustomerSelfServiceReturns ? "" : "dependent-group--disabled"}">
          <umb-property-layout
            label=${returnWindowLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_returnWindowDaysDescription",
              "Number of days after delivery or shipment that customers can request a return. Set to 0 for no time limit.",
            )}
          >
            <div slot="editor">
              <uui-input
                type="number"
                min="0"
                max="3650"
                label=${returnWindowLabel}
                .value=${this._numericDrafts.returnsWindowDays ?? String(returns.returnWindowDays)}
                ?error=${Boolean(this._numericErrors.returnsWindowDays)}
                ?disabled=${selfServiceDisabled}
                @input=${(e: Event) =>
                  this._handleIntegerDraftInput(
                    "returnsWindowDays",
                    (e.target as HTMLInputElement).value,
                    0,
                    3650,
                    localizeTerm(
                      this,
                      "merchelloSettings_rangeErrorMin0Max3650",
                      "Enter a whole number between 0 and 3,650.",
                    ),
                    (val) => this._updateReturnsConfig({ returnWindowDays: val }),
                  )}
              ></uui-input>
              ${this._numericErrors.returnsWindowDays
                ? html`<div class="field-error" role="alert">${this._numericErrors.returnsWindowDays}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${requireShippedLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_requireShippedForSelfServiceDescription",
              "Only allow customer self-service returns once the order has been shipped or completed.",
            )}
          >
            <div slot="editor">
              <uui-toggle
                label=${requireShippedLabel}
                .checked=${returns.requireShippedForSelfService}
                ?disabled=${selfServiceDisabled}
                @change=${(e: Event) =>
                  this._updateReturnsConfig({
                    requireShippedForSelfService: (e.target as HTMLInputElement).checked,
                  })}
              >
                <uui-visually-hidden>${requireShippedLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(
              this,
              "merchelloSettings_allowedReturnResolutionsLabel",
              "Allowed Self-Service Resolutions",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_allowedReturnResolutionsDescription",
              "Choose which return resolution types customers may request in the Account Portal.",
            )}
          >
            <div slot="editor">
              <div class="returns-resolution-toggles">
                <uui-toggle
                  label=${localizeTerm(this, "merchelloReturns_typeRefund", "Refund")}
                  .checked=${returns.allowRefundResolution}
                  ?disabled=${selfServiceDisabled}
                  @change=${(e: Event) =>
                    this._updateReturnsConfig({
                      allowRefundResolution: (e.target as HTMLInputElement).checked,
                    })}
                ></uui-toggle>
                <uui-toggle
                  label=${localizeTerm(this, "merchelloReturns_typeStoreCredit", "Store Credit")}
                  .checked=${returns.allowStoreCreditResolution}
                  ?disabled=${selfServiceDisabled}
                  @change=${(e: Event) =>
                    this._updateReturnsConfig({
                      allowStoreCreditResolution: (e.target as HTMLInputElement).checked,
                    })}
                ></uui-toggle>
                <uui-toggle
                  label=${localizeTerm(this, "merchelloReturns_typeExchange", "Exchange")}
                  .checked=${returns.allowExchangeResolution}
                  ?disabled=${selfServiceDisabled}
                  @change=${(e: Event) =>
                    this._updateReturnsConfig({
                      allowExchangeResolution: (e.target as HTMLInputElement).checked,
                    })}
                ></uui-toggle>
              </div>
              ${resolutionError
                ? html`<div class="field-error" role="alert">${resolutionError}</div>`
                : nothing}
            </div>
          </umb-property-layout>
        </div>

        <umb-property-layout
          label=${restockingFeeLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_defaultRestockingFeeDescription",
            "Optional percentage (0–100) pre-filled when settling returns in the backoffice.",
          )}
        >
          <div slot="editor">
            <uui-input
              type="number"
              step="0.5"
              min="0"
              max="100"
              label=${restockingFeeLabel}
              .value=${this._numericDrafts.returnsRestockingFeePercentage ?? String(returns.defaultRestockingFeePercentage)}
              ?error=${Boolean(this._numericErrors.returnsRestockingFeePercentage)}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) =>
                this._handleDecimalDraftInput(
                  "returnsRestockingFeePercentage",
                  (e.target as HTMLInputElement).value,
                  0,
                  100,
                  localizeTerm(
                    this,
                    "merchelloSettings_rangeErrorMin0Max100Percent",
                    "Enter a percentage between 0 and 100.",
                  ),
                  (val) => this._updateReturnsConfig({ defaultRestockingFeePercentage: val }),
                )}
            ></uui-input>
            ${this._numericErrors.returnsRestockingFeePercentage
              ? html`<div class="field-error" role="alert">${this._numericErrors.returnsRestockingFeePercentage}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${autoRestockLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_autoRestockDefaultDescription",
            "Default state for automatically restocking resellable items during return inspection.",
          )}
        >
          <div slot="editor">
            <uui-toggle
              label=${autoRestockLabel}
              .checked=${returns.autoRestockResellableByDefault}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                this._updateReturnsConfig({
                  autoRestockResellableByDefault: (e.target as HTMLInputElement).checked,
                })}
            >
              <uui-visually-hidden>${autoRestockLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(
            this,
            "merchelloSettings_returnAddressOverrideLabel",
            "Return Shipping Address Override",
          )}
          description=${localizeTerm(
            this,
            "merchelloSettings_returnAddressOverrideDescription",
            "Optional warehouse/returns address printed in Return Approved emails. Leave blank to use your main Store Address.",
          )}
        >
          <div slot="editor">
            <uui-textarea
              rows="3"
              label=${localizeTerm(
                this,
                "merchelloSettings_returnAddressOverrideLabel",
                "Return Shipping Address Override",
              )}
              .value=${returns.returnAddressOverride ?? ""}
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => {
                const val = (e.target as HTMLTextAreaElement).value;
                this._updateReturnsConfig({ returnAddressOverride: val.trim() ? val : null });
              }}
            ></uui-textarea>
          </div>
        </umb-property-layout>
      </uui-box>
    `;
  }

  private _getContrastingTextColor(hexColor: string | null | undefined, fallbackTextColor: string): string {
    const parseHex = (value: string | null | undefined): [number, number, number] | null => {
      if (!value) return null;
      const trimmed = value.trim();
      const match = trimmed.match(/^#([0-9a-f]{3}|[0-9a-f]{6})$/i);
      if (!match) return null;
      let hex = match[1];
      if (hex.length === 3) {
        hex = hex[0] + hex[0] + hex[1] + hex[1] + hex[2] + hex[2];
      }
      return [
        Number.parseInt(hex.slice(0, 2), 16),
        Number.parseInt(hex.slice(2, 4), 16),
        Number.parseInt(hex.slice(4, 6), 16),
      ];
    };

    const luminance = ([r, g, b]: [number, number, number]): number => {
      const linearize = (ch: number): number => {
        const s = ch / 255;
        return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
      };
      return 0.2126 * linearize(r) + 0.7152 * linearize(g) + 0.0722 * linearize(b);
    };

    const bgRgb = parseHex(hexColor);
    if (!bgRgb) return fallbackTextColor;
    if (luminance(bgRgb) < 0.35) return "#FFFFFF";

    const fallbackRgb = parseHex(fallbackTextColor);
    if (fallbackRgb && luminance(fallbackRgb) >= 0.5) return "#111827";
    return fallbackTextColor;
  }

  private _renderCheckoutAppearanceSection(): unknown {
    const configuration = this._configuration!;
    const checkout = configuration.checkout;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const activeStore = this.#storeController.activeStore;
    const previewStoreKey = activeStore?.storeKey || configuration.storeKey || "default";
    const previewStoreName =
      configuration.store.name ||
      activeStore?.displayName ||
      localizeTerm(this, "merchelloSettings_yourStoreNamePlaceholder", "Your Store Name");
    const previewLogoAlign =
      checkout.logoPosition === "Center"
        ? "center"
        : checkout.logoPosition === "Right"
          ? "flex-end"
          : "flex-start";
    const previewHeaderBg = checkout.headerBackgroundColor || checkout.backgroundColor;
    const previewHeaderText = this._getContrastingTextColor(previewHeaderBg, checkout.textColor);
    const previewPrimaryText = this._getContrastingTextColor(checkout.primaryColor, "#FFFFFF");
    const previewLogoKey = configuration.store.logoMediaKey;
    const previewHeaderBgImageKey = checkout.headerBackgroundImageMediaKey;
    const previewLogoMaxWidth = Math.min(240, Math.max(40, checkout.logoMaxWidth || 160));

    const checkoutDataset = this._getCheckoutBrandingDatasetValue();
    const subset = (aliases: readonly string[]): UmbPropertyValueData[] =>
      checkoutDataset.filter((item) => aliases.includes(item.alias));

    return html`
      ${isMultiStore && activeStore
        ? html`
            <div class="developer-scope-callout" role="note">
              <uui-icon name="icon-brush"></uui-icon>
              <div>
                <strong>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_perStoreCheckoutTitle",
                    "Per-store checkout customisation for %0%",
                    activeStore.displayName,
                  )}
                </strong>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_perStoreCheckoutBodyPrefix",
                    "Branding, colours, fonts, policies, scripts, and confirmation redirects saved here apply only to",
                  )}
                  <strong>${activeStore.displayName}</strong>${localizeTerm(
                    this,
                    "merchelloSettings_perStoreCheckoutBodyMiddle",
                    ". For store-specific Razor markup or layout overrides, place files at",
                  )}
                  <code>~/Views/Checkout/${previewStoreKey}/SinglePage.cshtml</code>
                  ${localizeTerm(this, "merchelloSettings_perStoreCheckoutBodyOr", "(or")}
                  <code>_Layout.cshtml</code>${localizeTerm(
                    this,
                    "merchelloSettings_perStoreCheckoutBodyScopeCss",
                    ") or scope CSS with",
                  )}
                  <code>body[data-store-key="${previewStoreKey}"]</code>.
                </p>
              </div>
            </div>
          `
        : nothing}

      <div class="checkout-branding-split">
        <div class="checkout-branding-column">
          <uui-box headline=${localizeTerm(this, "merchelloSettings_checkoutBrandingHeadline", "Branding & Appearance")}>
        <umb-property-dataset
          .value=${subset([
            "headerBackgroundImageMediaKey",
            "logoPosition",
            "logoMaxWidth",
            "expressCheckoutLayout",
            "headingFontFamily",
            "bodyFontFamily",
          ])}
          @change=${this._handleCheckoutBrandingDatasetChange}>
          <umb-property
            alias="headerBackgroundImageMediaKey"
            label=${localizeTerm(
              this,
              "merchelloSettings_headerBgImageLabel",
              "Header Background Image",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_headerBgImageDescription",
              "Background image displayed behind the checkout header area.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.MediaPicker.Single"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationLimit", value: { min: 0, max: 1 } }]}>
          </umb-property>
          ${this._renderColorProperty(
            localizeTerm(
              this,
              "merchelloSettings_headerBgColorLabel",
              "Header Background Colour",
            ),
            configuration.checkout.headerBackgroundColor ?? "",
            (e: Event) => this._handleCheckoutColorChange("headerBackgroundColor", e),
            localizeTerm(
              this,
              "merchelloSettings_headerBgColorDescription",
              "Background colour for the checkout header. Used when no image is set.",
            ),
            true,
            () => {
              if (!this._configuration) return;
              this._configuration = {
                ...this._configuration,
                checkout: {
                  ...this._configuration.checkout,
                  headerBackgroundColor: null,
                },
              };
            },
          )}
          <umb-property
            alias="logoPosition"
            label=${localizeTerm(this, "merchelloSettings_logoPositionLabel", "Logo Position")}
            description=${localizeTerm(
              this,
              "merchelloSettings_logoPositionDescription",
              "Horizontal alignment of the store logo in the checkout header.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getLogoPositionConfig()}>
          </umb-property>
          <umb-property
            alias="logoMaxWidth"
            label=${localizeTerm(this, "merchelloSettings_logoMaxWidthLabel", "Logo Max Width")}
            description=${localizeTerm(
              this,
              "merchelloSettings_logoMaxWidthDescription",
              "Maximum width in pixels for the store logo image.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 1 } }]}>
          </umb-property>
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_primaryColorLabel", "Primary Colour"),
            configuration.checkout.primaryColor,
            (e: Event) => this._handleCheckoutColorChange("primaryColor", e),
            localizeTerm(
              this,
              "merchelloSettings_checkoutPrimaryColorDescription",
              "Main brand colour used for buttons and primary interactive elements.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_accentColorLabel", "Accent Colour"),
            configuration.checkout.accentColor,
            (e: Event) => this._handleCheckoutColorChange("accentColor", e),
            localizeTerm(
              this,
              "merchelloSettings_accentColorDescription",
              "Secondary colour used for links, focus states, and highlighted elements.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_backgroundColorLabel", "Background Colour"),
            configuration.checkout.backgroundColor,
            (e: Event) => this._handleCheckoutColorChange("backgroundColor", e),
            localizeTerm(
              this,
              "merchelloSettings_checkoutBgColorDescription",
              "Page background colour for the checkout.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_textColorLabel", "Text Colour"),
            configuration.checkout.textColor,
            (e: Event) => this._handleCheckoutColorChange("textColor", e),
            localizeTerm(
              this,
              "merchelloSettings_checkoutTextColorDescription",
              "Default text colour used throughout the checkout.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_errorColorLabel", "Error Colour"),
            configuration.checkout.errorColor,
            (e: Event) => this._handleCheckoutColorChange("errorColor", e),
            localizeTerm(
              this,
              "merchelloSettings_errorColorDescription",
              "Colour used for error messages and validation feedback.",
            ),
          )}
          <umb-property
            alias="headingFontFamily"
            label=${localizeTerm(
              this,
              "merchelloSettings_headingFontFamilyLabel",
              "Heading Font Family",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_headingFontFamilyDescription",
              "Font used for headings, section titles, and the store name.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getFontFamilyConfig()}>
          </umb-property>
          <umb-property
            alias="bodyFontFamily"
            label=${localizeTerm(this, "merchelloSettings_bodyFontFamilyLabel", "Body Font Family")}
            description=${localizeTerm(
              this,
              "merchelloSettings_bodyFontFamilyDescription",
              "Font used for body text, form labels, and all other checkout text.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getFontFamilyConfig()}>
          </umb-property>
          <umb-property
            alias="expressCheckoutLayout"
            label=${localizeTerm(
              this,
              "merchelloSettings_expressCheckoutLayoutLabel",
              "Express Checkout Layout",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_expressCheckoutLayoutDescription",
              "Control how express checkout wallet buttons (Apple Pay, Google Pay, PayPal, Link) are arranged on the checkout page.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getExpressCheckoutLayoutConfig()}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>
        </div>

        <aside class="checkout-preview-column">
          <uui-box
            headline=${localizeTerm(
              this,
              "merchelloSettings_liveCheckoutPreviewHeadline",
              "Live Checkout Preview",
            )}>
            <div
              class="checkout-theme-preview"
              style=${`background:${checkout.backgroundColor};color:${checkout.textColor};font-family:${checkout.bodyFontFamily}, system-ui, sans-serif;`}>
              <div
                class="checkout-preview-header"
                style=${`background:${previewHeaderBg};justify-content:${previewLogoAlign};border-bottom:1px solid color-mix(in srgb, ${checkout.textColor} 14%, ${checkout.backgroundColor});`}>
                ${previewHeaderBgImageKey
                  ? html`
                      <umb-imaging-thumbnail
                        class="checkout-preview-header-bg"
                        .unique=${previewHeaderBgImageKey}
                        .width=${640}
                        .height=${140}
                        icon="icon-picture"
                        aria-hidden="true"></umb-imaging-thumbnail>
                    `
                  : nothing}
                <div class="checkout-preview-brand-wrap">
                  ${previewLogoKey
                    ? html`
                        <umb-imaging-thumbnail
                          class="checkout-preview-logo"
                          .unique=${previewLogoKey}
                          .width=${previewLogoMaxWidth}
                          .height=${48}
                          icon="icon-picture"
                          title=${previewStoreName}
                          style=${`max-width:${previewLogoMaxWidth}px;`}></umb-imaging-thumbnail>
                      `
                    : html`
                        <span
                          class="checkout-preview-brand"
                          style=${`font-family:${checkout.headingFontFamily}, system-ui, sans-serif;color:${previewHeaderText};`}>
                          ${previewStoreName}
                        </span>
                      `}
                </div>
              </div>
              <div class="checkout-preview-grid">
                <div class="checkout-preview-main">
                  <h4
                    class="checkout-preview-heading"
                    style=${`font-family:${checkout.headingFontFamily}, system-ui, sans-serif;color:${checkout.textColor};`}>
                    ${localizeTerm(
                      this,
                      "merchelloSettings_previewContactDelivery",
                      "Contact & Delivery",
                    )}
                  </h4>
                  <div
                    class="checkout-preview-input"
                    style=${`border-color:color-mix(in srgb, ${checkout.textColor} 20%, ${checkout.backgroundColor});`}>
                    customer@example.com
                  </div>
                  <div class="checkout-preview-error" style=${`color:${checkout.errorColor};`}>
                    ${localizeTerm(
                      this,
                      "merchelloSettings_previewValidationMessage",
                      "Example validation message",
                    )}
                  </div>
                  ${checkout.orderTerms.showCheckbox
                    ? html`
                        <div class="checkout-preview-terms">
                          <span
                            class="checkout-preview-checkbox"
                            style=${`border-color:${checkout.accentColor};`}></span>
                          <span>
                            ${this._renderPolicyPreviewTermsText(
                              checkout.orderTerms.checkboxText,
                              checkout.accentColor,
                            )}
                          </span>
                        </div>
                      `
                    : nothing}
                  <div class="checkout-preview-actions">
                    <span class="checkout-preview-cta" style=${`background:${checkout.primaryColor};color:${previewPrimaryText};`}>
                      ${localizeTerm(this, "merchelloSettings_previewPayNow", "Pay Now")}
                    </span>
                    <span class="checkout-preview-link" style=${`color:${checkout.accentColor};`}>
                      ${localizeTerm(
                        this,
                        "merchelloSettings_previewReturnToStore",
                        "Return to store",
                      )}
                    </span>
                  </div>
                </div>
                <div
                  class="checkout-preview-summary"
                  style=${`background:color-mix(in srgb, ${checkout.textColor} 4%, ${checkout.backgroundColor});border-color:color-mix(in srgb, ${checkout.textColor} 14%, ${checkout.backgroundColor});`}>
                  <strong style=${`font-family:${checkout.headingFontFamily}, system-ui, sans-serif;`}>
                    ${localizeTerm(this, "merchelloSettings_previewOrderSummary", "Order Summary")}
                  </strong>
                  <div class="checkout-preview-summary-line">
                    <span>${localizeTerm(this, "merchelloCommon_subtotal", "Subtotal")}</span>
                    <span>${formatCurrency(49.99, configuration.store.storeCurrencyCode)}</span>
                  </div>
                  <div class="checkout-preview-summary-line checkout-preview-summary-total">
                    <span>${localizeTerm(this, "merchelloCommon_total", "Total")}</span>
                    <span>${formatCurrency(49.99, configuration.store.storeCurrencyCode)}</span>
                  </div>
                </div>
              </div>
            </div>
          </uui-box>
        </aside>
      </div>
    `;
  }

  private _renderCheckoutFlowSection(): unknown {
    const configuration = this._configuration!;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const hasWebsiteUrl = Boolean(configuration.store.websiteUrl?.trim());
    const checkoutDataset = this._getCheckoutBrandingDatasetValue();
    const subset = (aliases: readonly string[]): UmbPropertyValueData[] =>
      checkoutDataset.filter((item) => aliases.includes(item.alias));

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSettings_checkoutCustomerFieldsHeadline", "Guest & Customer Fields")}>
        <umb-property-dataset
          .value=${subset([
            "guestCheckoutPolicy",
            "companyFieldMode",
            "showAddressTwoField",
            "billingPhoneRequired",
            "hideGiftCardInputWhenUnused",
          ])}
          @change=${this._handleCheckoutBrandingDatasetChange}>
          <umb-property
            alias="guestCheckoutPolicy"
            label=${localizeTerm(
              this,
              "merchelloSettings_guestCheckoutPolicyLabel",
              "Guest Checkout Policy",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_guestCheckoutPolicyDescription",
              "Control whether shoppers can check out as guests, must sign in or create an account, or check out as guests only.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getGuestCheckoutPolicyConfig()}>
          </umb-property>
          <umb-property
            alias="companyFieldMode"
            label=${localizeTerm(
              this,
              "merchelloSettings_companyFieldModeLabel",
              "Company Field",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_companyFieldModeDescription",
              "Choose whether the Company input on billing and shipping addresses is hidden, optional, or required.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getCompanyFieldModeConfig()}>
          </umb-property>
          <umb-property
            alias="showAddressTwoField"
            label=${localizeTerm(
              this,
              "merchelloSettings_showAddressTwoFieldLabel",
              "Show Address Line 2",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_showAddressTwoFieldDescription",
              "Show the optional apartment, suite, or building field in checkout address forms.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="billingPhoneRequired"
            label=${localizeTerm(
              this,
              "merchelloSettings_billingPhoneRequiredLabel",
              "Billing Phone Required",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_billingPhoneRequiredDescription",
              "Require a phone number in the billing address form.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="hideGiftCardInputWhenUnused"
            label=${localizeTerm(
              this,
              "merchelloSettings_hideGiftCardInputWhenUnusedLabel",
              "Hide Gift Card Input When Unused",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_hideGiftCardInputWhenUnusedDescription",
              "Hide the gift card redemption input on checkout when this store has no active gift cards with remaining balance.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloSettings_checkoutOrderNotesHeadline", "Order Notes & Gift Options")}>
        <umb-property-dataset
          .value=${subset([
            "showOrderNotes",
            "showDeliveryInstructions",
            "showGiftOptions",
          ])}
          @change=${this._handleCheckoutBrandingDatasetChange}>
          <umb-property
            alias="showOrderNotes"
            label=${localizeTerm(
              this,
              "merchelloSettings_showOrderNotesLabel",
              "Enable Order Notes",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_showOrderNotesDescription",
              "Allow shoppers to attach a note to their order during checkout (printed on packing slips, emails, and 3PL payloads).",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="showDeliveryInstructions"
            label=${localizeTerm(
              this,
              "merchelloSettings_showDeliveryInstructionsLabel",
              "Enable Delivery Instructions",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_showDeliveryInstructionsDescription",
              "Allow shoppers to enter delivery instructions (e.g., gate code or safe place) during checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="showGiftOptions"
            label=${localizeTerm(
              this,
              "merchelloSettings_showGiftOptionsLabel",
              "Enable Gift Mode & Gift Message",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_showGiftOptionsDescription",
              "Allow shoppers to mark an order as a gift with an optional message. Packing slips automatically hide prices on gift orders.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloSettings_checkoutConsentTermsHeadline", "Marketing Consent & Order Terms")}>
        <umb-property-dataset
          .value=${subset([
            "showMarketingOptIn",
            "defaultMarketingOptIn",
            "requireMarketingDoubleOptIn",
            "orderTermsShowCheckbox",
            "orderTermsCheckboxText",
            "orderTermsCheckboxRequired",
          ])}
          @change=${this._handleCheckoutBrandingDatasetChange}>
          <umb-property
            alias="showMarketingOptIn"
            label=${localizeTerm(
              this,
              "merchelloSettings_showMarketingOptInLabel",
              "Show Marketing Opt-In Checkbox",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_showMarketingOptInDescription",
              "Display the email marketing consent checkbox during checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          ${(configuration.checkout.showMarketingOptIn ?? true)
            ? html`
                <umb-property
                  alias="defaultMarketingOptIn"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_defaultMarketingOptInLabel",
                    "Pre-Check Marketing Opt-In",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_defaultMarketingOptInDescription",
                    "Pre-select the marketing opt-in checkbox for new checkout sessions. Leave off for GDPR/UK-GDPR explicit opt-in.",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
                  ?readonly=${!canWriteSettings}>
                </umb-property>
              `
            : nothing}
          <umb-property
            alias="requireMarketingDoubleOptIn"
            label=${localizeTerm(
              this,
              "merchelloSettings_requireMarketingDoubleOptInLabel",
              "Require Marketing Double Opt-In",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_requireMarketingDoubleOptInDescription",
              "Optional. When enabled, customers who opt in to marketing receive a confirmation email link before their subscription is activated.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          ${configuration.checkout.requireMarketingDoubleOptIn
            ? html`
                <div class="box-hint double-optin-notice" role="note">
                  <p class="double-optin-notice-line">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_doubleOptInEmailNoticePrefix",
                      "Double opt-in requires an enabled Customer Marketing Confirmation email configuration. Manage and enable it in",
                    )}
                    <a href=${getEmailsListHref()}>
                      ${localizeTerm(
                        this,
                        "merchelloSettings_abandonedCheckoutEmailsLink",
                        "Merchello > Emails",
                      )}
                    </a>.
                  </p>
                  ${!hasWebsiteUrl
                    ? html`
                        <div class="double-optin-warning" role="alert">
                          <uui-icon name="icon-alert"></uui-icon>
                          <span>
                            ${localizeTerm(
                              this,
                              "merchelloSettings_doubleOptInWebsiteUrlWarning",
                              "Store Website URL is currently blank (Store tab). Configure an absolute store URL so double opt-in confirmation links work in customer emails.",
                            )}
                          </span>
                        </div>
                      `
                    : nothing}
                </div>
              `
            : nothing}
          <umb-property
            alias="orderTermsShowCheckbox"
            label=${localizeTerm(
              this,
              "merchelloSettings_orderTermsShowCheckboxLabel",
              "Order Terms Checkbox",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_orderTermsShowCheckboxDescription",
              "Show a terms and conditions checkbox before payment.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          ${configuration.checkout.orderTerms.showCheckbox
            ? html`
                <umb-property
                  alias="orderTermsCheckboxText"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_orderTermsCheckboxTextLabel",
                    "Order Terms Checkbox Text",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_orderTermsCheckboxTextDescription",
                    "Text next to the terms checkbox. Use {terms:Link Text}, {privacy:Link Text}, {refund:Link Text}, and {shipping:Link Text} to insert policy links.",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
                  ?readonly=${!canWriteSettings}>
                </umb-property>
                <umb-property
                  alias="orderTermsCheckboxRequired"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_orderTermsCheckboxRequiredLabel",
                    "Order Terms Checkbox Required",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_orderTermsCheckboxRequiredDescription",
                    "Require customers to accept terms before completing payment.",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
                  ?readonly=${!canWriteSettings}>
                </umb-property>
              `
            : nothing}
        </umb-property-dataset>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloSettings_checkoutAdvancedHeadline", "Advanced Redirects & Scripts")}>
        <umb-property-dataset
          .value=${subset(["confirmationRedirectUrl", "customScriptUrl"])}
          @change=${this._handleCheckoutBrandingDatasetChange}>
          <umb-property
            alias="confirmationRedirectUrl"
            label=${localizeTerm(
              this,
              "merchelloSettings_confirmationRedirectUrlLabel",
              "Confirmation Redirect URL",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_confirmationRedirectUrlDescription",
              "Redirect customers to this URL after order confirmation. Leave empty to use the built-in confirmation page.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="customScriptUrl"
            label=${localizeTerm(
              this,
              "merchelloSettings_customScriptUrlLabel",
              "Custom Script URL",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_customScriptUrlDescription",
              "URL to a custom JavaScript file loaded on checkout pages. Useful for analytics or tracking scripts.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_abandonedCheckoutHeadline",
          "Abandoned Checkout",
        )}>
        <div class="box-hint">
          <span>
            ${localizeTerm(
              this,
              "merchelloSettings_abandonedCheckoutHintPrefix",
              "Configure detection thresholds, consent policy, and recovery timing. Recovery email templates and delivery status are managed in",
            )}
            <a href=${getEmailsListHref()}>
              ${localizeTerm(
                this,
                "merchelloSettings_abandonedCheckoutEmailsLink",
                "Merchello > Emails",
              )}
            </a>.
          </span>
        </div>
        <umb-property-dataset
          .value=${this._getAbandonedCheckoutDatasetValue()}
          @change=${this._handleAbandonedCheckoutDatasetChange}>
          <umb-property
            alias="enabled"
            label=${localizeTerm(
              this,
              "merchelloSettings_enableAbandonedRecoveryLabel",
              "Enable Abandoned Checkout Recovery",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_enableAbandonedRecoveryDescription",
              "When enabled, Merchello tracks abandoned checkouts and dispatches scheduled recovery emails.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}>
          </umb-property>
          <umb-property
            alias="requireMarketingConsent"
            label=${localizeTerm(
              this,
              "merchelloSettings_requireMarketingConsentLabel",
              "Require Marketing Consent",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_requireMarketingConsentDescription",
              "Off (default): send recovery emails unless the customer unsubscribes via the one-click link. On: send only to customers who explicitly opted into marketing.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}>
          </umb-property>
          ${configuration.abandonedCheckout.enabled
            ? html`
                <umb-property
                  alias="abandonmentThresholdHours"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_abandonmentThresholdHoursLabel",
                    "Abandonment Threshold Hours",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_abandonmentThresholdHoursDescription",
                    "Time after last activity before a checkout is considered abandoned.",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Decimal"
                  ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                  .config=${[{ alias: "validationRange", value: { min: 0.5 } }]}>
                </umb-property>
                <umb-property
                  alias="recoveryExpiryDays"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_recoveryExpiryDaysLabel",
                    "Recovery Expiry Days",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_recoveryExpiryDaysDescription",
                    "Days after abandonment before recovery links expire and attempts stop.",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                  ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                  .config=${[{ alias: "validationRange", value: { min: 1 } }]}>
                </umb-property>
                <umb-property
                  alias="checkIntervalMinutes"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_checkIntervalMinutesLabel",
                    "Check Interval Minutes",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_checkIntervalMinutesDescription",
                    "How often the background job checks for abandoned checkouts and scheduled emails.",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                  ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                  .config=${[{ alias: "validationRange", value: { min: 5 } }]}>
                </umb-property>
                <umb-property
                  alias="maxRecoveryEmails"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_maxRecoveryEmailsLabel",
                    "Max Recovery Emails",
                  )}
                  description=${localizeTerm(
                    this,
                    "merchelloSettings_maxRecoveryEmailsDescription",
                    "Maximum number of recovery emails in the sequence (0 to 3).",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                  ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                  .config=${[{ alias: "validationRange", value: { min: 0, max: 3 } }]}>
                </umb-property>
                ${configuration.abandonedCheckout.maxRecoveryEmails >= 1
                  ? html`
                      <umb-property
                        alias="firstEmailDelayHours"
                        label=${localizeTerm(
                          this,
                          "merchelloSettings_firstEmailDelayHoursLabel",
                          "First Email Delay Hours",
                        )}
                        description=${localizeTerm(
                          this,
                          "merchelloSettings_firstEmailDelayHoursDescription",
                          "Hours after abandonment before the first recovery email is sent.",
                        )}
                        property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                        ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                        .config=${[{ alias: "validationRange", value: { min: 0 } }]}>
                      </umb-property>
                    `
                  : nothing}
                ${configuration.abandonedCheckout.maxRecoveryEmails >= 2
                  ? html`
                      <umb-property
                        alias="reminderEmailDelayHours"
                        label=${localizeTerm(
                          this,
                          "merchelloSettings_reminderEmailDelayHoursLabel",
                          "Reminder Email Delay Hours",
                        )}
                        description=${localizeTerm(
                          this,
                          "merchelloSettings_reminderEmailDelayHoursDescription",
                          "Hours after the first email before the follow-up reminder is sent.",
                        )}
                        property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                        ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                        .config=${[{ alias: "validationRange", value: { min: 0 } }]}>
                      </umb-property>
                    `
                  : nothing}
                ${configuration.abandonedCheckout.maxRecoveryEmails >= 3
                  ? html`
                      <umb-property
                        alias="finalEmailDelayHours"
                        label=${localizeTerm(
                          this,
                          "merchelloSettings_finalEmailDelayHoursLabel",
                          "Final Email Delay Hours",
                        )}
                        description=${localizeTerm(
                          this,
                          "merchelloSettings_finalEmailDelayHoursDescription",
                          "Hours after the reminder before the final recovery email is sent.",
                        )}
                        property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                        ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
                        .config=${[{ alias: "validationRange", value: { min: 0 } }]}>
                      </umb-property>
                    `
                  : nothing}
              `
            : nothing}
          <umb-property
            alias="finishedRetentionDays"
            label=${localizeTerm(
              this,
              "merchelloSettings_abandonedFinishedRetentionDaysLabel",
              "Delete Finished Records After (Days)",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_abandonedFinishedRetentionDaysDescription",
              "Automatically delete expired and converted abandoned checkouts after this many days (0 = keep forever).",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
            .config=${[{ alias: "min", value: 0 }, { alias: "max", value: 3650 }]}>
          </umb-property>
        </umb-property-dataset>
      </uui-box>
    `;
  }

  private _renderCheckoutTab(): unknown {
    return html`
      ${this._renderCheckoutAppearanceSection()}
      ${this._renderCheckoutFlowSection()}
    `;
  }

  private _renderEmailTab(): unknown {
    const configuration = this._configuration!;
    const theme = configuration.email.theme;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const storeNameFallback = localizeTerm(
      this,
      "merchelloSettings_yourStoreNamePlaceholder",
      "Your Store Name",
    );
    const emailHeaderBg = configuration.email.headerBackgroundColor || theme.primaryColor;
    const emailHeaderText = this._getContrastingTextColor(emailHeaderBg, "#FFFFFF");
    const emailButtonText = this._getContrastingTextColor(theme.primaryColor, "#FFFFFF");
    const previewLogoKey = configuration.email.headerLogoMediaKey || configuration.store.logoMediaKey;
    const previewLogoMaxWidth = Math.min(240, Math.max(40, configuration.email.logoMaxWidth ?? 150));

    return html`
      ${this._smtpStatus
        ? html`
            <uui-box
              headline=${localizeTerm(
                this,
                "merchelloSettings_mailTransportHeadline",
                "Mail Transport (Umbraco SMTP)",
              )}>
              <div class="smtp-status-row">
                <uui-tag color=${this._smtpStatus.isConfigured ? "positive" : "warning"} look="secondary">
                  ${this._smtpStatus.isConfigured
                    ? localizeTerm(this, "merchelloSettings_smtpConfiguredTag", "Configured")
                    : localizeTerm(
                        this,
                        "merchelloSettings_smtpNotConfiguredTag",
                        "Not Configured",
                      )}
                </uui-tag>
                <span class="smtp-status-message">${this._smtpStatus.message}</span>
              </div>
            </uui-box>
          `
        : nothing}

      <uui-box headline=${localizeTerm(this, "merchelloCommon_email", "Email")}>
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label=${localizeTerm(
              this,
              "merchelloSettings_manageEmailTemplatesLink",
              "Manage Email Templates",
            )}
            href=${getEmailsListHref()}>
            <uui-icon name="icon-message"></uui-icon>
            ${localizeTerm(
              this,
              "merchelloSettings_manageEmailTemplatesLink",
              "Manage Email Templates",
            )}
          </uui-button>
        </div>
        <umb-property-dataset
          .value=${this._getEmailSettingsDatasetValue()}
          @change=${this._handleEmailSettingsDatasetChange}>
          <umb-property
            alias="defaultFromAddress"
            label=${localizeTerm(
              this,
              "merchelloSettings_defaultFromAddressLabel",
              "Default From Address",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_defaultFromAddressDescription",
              "Email address used as the sender for all outgoing store emails.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="defaultFromName"
            label=${localizeTerm(
              this,
              "merchelloSettings_defaultFromNameLabel",
              "Default From Name",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_defaultFromNameDescription",
              "Display name shown alongside the from address in customer emails.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="defaultReplyToAddress"
            label=${localizeTerm(
              this,
              "merchelloSettings_defaultReplyToAddressLabel",
              "Default Reply-To Address",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_defaultReplyToAddressDescription",
              "Optional Reply-To email address applied when an individual email configuration does not override it.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_primaryColorLabel", "Primary Colour"),
            theme.primaryColor,
            (e: Event) => this._handleEmailThemeColorChange("primaryColor", e),
            localizeTerm(
              this,
              "merchelloSettings_emailPrimaryColorDescription",
              "Brand colour used for buttons, links, and key highlights in emails.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_textColorLabel", "Text Colour"),
            theme.textColor,
            (e: Event) => this._handleEmailThemeColorChange("textColor", e),
            localizeTerm(
              this,
              "merchelloSettings_emailTextColorDescription",
              "Default text colour used throughout email templates.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(this, "merchelloSettings_backgroundColorLabel", "Background Colour"),
            theme.backgroundColor,
            (e: Event) => this._handleEmailThemeColorChange("backgroundColor", e),
            localizeTerm(
              this,
              "merchelloSettings_emailBgColorDescription",
              "Outer background colour surrounding the email content area.",
            ),
          )}
          <umb-property
            alias="themeFontFamily"
            label=${localizeTerm(this, "merchelloSettings_fontFamilyLabel", "Font Family")}
            description=${localizeTerm(
              this,
              "merchelloSettings_emailFontFamilyDescription",
              "Font used for all text in email templates.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            ?readonly=${!canWriteSettings}
            .config=${this._getEmailFontFamilyConfig(theme.fontFamily)}>
          </umb-property>
          ${this._renderColorProperty(
            localizeTerm(
              this,
              "merchelloSettings_secondaryTextColorLabel",
              "Secondary Text Colour",
            ),
            theme.secondaryTextColor,
            (e: Event) => this._handleEmailThemeColorChange("secondaryTextColor", e),
            localizeTerm(
              this,
              "merchelloSettings_secondaryTextColorDescription",
              "Colour used for supporting text such as footers and captions.",
            ),
          )}
          ${this._renderColorProperty(
            localizeTerm(
              this,
              "merchelloSettings_contentBgColorLabel",
              "Content Background Colour",
            ),
            theme.contentBackgroundColor,
            (e: Event) => this._handleEmailThemeColorChange("contentBackgroundColor", e),
            localizeTerm(
              this,
              "merchelloSettings_contentBgColorDescription",
              "Background colour of the main content area within emails.",
            ),
          )}
          <umb-property
            alias="headerLogoMediaKey"
            label=${localizeTerm(this, "merchelloSettings_emailHeaderLogoLabel", "Header Logo")}
            description=${localizeTerm(
              this,
              "merchelloSettings_emailHeaderLogoDescription",
              "Optional logo shown in email headers. Falls back to the Store Logo when empty.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.MediaPicker.Single"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationLimit", value: { min: 0, max: 1 } }]}>
          </umb-property>
          ${this._renderColorProperty(
            localizeTerm(
              this,
              "merchelloSettings_emailHeaderBgColorLabel",
              "Email Header Background Colour",
            ),
            configuration.email.headerBackgroundColor ?? "",
            (e: Event) => this._handleEmailHeaderBackgroundColorChange(e),
            localizeTerm(
              this,
              "merchelloSettings_emailHeaderBgColorDescription",
              "Optional background colour behind the email header logo/title. Leave empty to use the Primary Colour.",
            ),
            true,
            () => this._handleClearEmailHeaderBackgroundColor(),
          )}
          <umb-property-layout
            label=${localizeTerm(this, "merchelloSettings_emailLogoMaxWidthLabel", "Logo Max Width (px)")}
            description=${localizeTerm(
              this,
              "merchelloSettings_emailLogoMaxWidthDescription",
              "Maximum width of the header logo in pixels (40–400).",
            )}>
            <div slot="editor">
              <uui-input
                type="number"
                min="40"
                max="400"
                label=${localizeTerm(this, "merchelloSettings_emailLogoMaxWidthLabel", "Logo Max Width (px)")}
                .value=${this._emailLogoMaxWidthInput ?? String(configuration.email.logoMaxWidth ?? 150)}
                ?disabled=${!canWriteSettings}
                @input=${this._handleEmailLogoMaxWidthChange}
                @blur=${this._handleEmailLogoMaxWidthBlur}>
              </uui-input>
              ${this._emailLogoMaxWidthError
                ? html`<div class="field-error" role="alert">${this._emailLogoMaxWidthError}</div>`
                : nothing}
            </div>
          </umb-property-layout>
          <umb-property
            alias="defaultFooterText"
            label=${localizeTerm(this, "merchelloSettings_emailDefaultFooterLabel", "Default Footer Copy")}
            description=${localizeTerm(
              this,
              "merchelloSettings_emailDefaultFooterDescription",
              "Optional footer text (such as company registration, support hours, or legal notice) appended to store emails.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
            ?readonly=${!canWriteSettings}>
          </umb-property>
        </umb-property-dataset>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloSettings_emailSocialLinksLabel", "Social Links")}
          description=${localizeTerm(
            this,
            "merchelloSettings_emailSocialLinksDescription",
            "Optional social and website links rendered in the footer of outgoing store emails (up to 10 links).",
          )}>
          <div slot="editor" class="social-links-editor">
            ${(configuration.email.socialLinks ?? []).map((link, index) => {
              const urlError = this._getSocialLinkUrlError(link.url);
              return html`
                <div class="social-link-item">
                  <div class="social-link-row">
                    <uui-select
                      label=${localizeTerm(this, "merchelloSettings_socialPlatformLabel", "Platform")}
                      ?disabled=${!canWriteSettings}
                      .options=${[
                        {
                          value: "Website",
                          name: localizeTerm(this, "merchelloSettings_socialPlatformWebsite", "Website"),
                        },
                        { value: "Instagram", name: "Instagram" },
                        { value: "Facebook", name: "Facebook" },
                        { value: "X", name: "X" },
                        { value: "LinkedIn", name: "LinkedIn" },
                        { value: "TikTok", name: "TikTok" },
                        { value: "YouTube", name: "YouTube" },
                        { value: "Pinterest", name: "Pinterest" },
                        {
                          value: "Custom",
                          name: localizeTerm(this, "merchelloSettings_socialPlatformCustom", "Custom"),
                        },
                      ].map((platform) => ({
                        name: platform.name,
                        value: platform.value,
                        selected: (link.platform || "Website").toLowerCase() === platform.value.toLowerCase(),
                      }))}
                      @change=${(e: Event) =>
                        this._handleUpdateEmailSocialLink(index, {
                          platform: (e.target as HTMLSelectElement).value,
                        })}>
                    </uui-select>
                    <uui-input
                      type="text"
                      label=${localizeTerm(this, "merchelloSettings_socialLinkLabel", "Display Label")}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloSettings_socialLinkLabelPlaceholder",
                        "Label (optional)",
                      )}
                      .value=${link.label ?? ""}
                      ?disabled=${!canWriteSettings}
                      @input=${(e: Event) =>
                        this._handleUpdateEmailSocialLink(index, {
                          label: (e.target as HTMLInputElement).value,
                        })}>
                    </uui-input>
                    <uui-input
                      type="url"
                      label=${localizeTerm(this, "merchelloSettings_socialLinkUrl", "URL")}
                      placeholder="https://..."
                      .value=${link.url ?? ""}
                      ?error=${Boolean(urlError)}
                      ?disabled=${!canWriteSettings}
                      @input=${(e: Event) =>
                        this._handleUpdateEmailSocialLink(index, {
                          url: (e.target as HTMLInputElement).value,
                        })}>
                    </uui-input>
                    <uui-button
                      compact
                      look="secondary"
                      color="danger"
                      label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                      ?disabled=${!canWriteSettings}
                      @click=${() => this._handleRemoveEmailSocialLink(index)}>
                      <uui-icon name="icon-trash"></uui-icon>
                      ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                    </uui-button>
                  </div>
                  ${urlError ? html`<div class="field-error" role="alert">${urlError}</div>` : nothing}
                </div>
              `;
            })}
            ${(configuration.email.socialLinks ?? []).length < 10
              ? html`
                  <div>
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloSettings_addSocialLink", "Add Social Link")}
                      ?disabled=${!canWriteSettings}
                      @click=${this._handleAddEmailSocialLink}>
                      <uui-icon name="icon-add"></uui-icon>
                      ${localizeTerm(this, "merchelloSettings_addSocialLink", "Add Social Link")}
                    </uui-button>
                  </div>
                `
              : nothing}
          </div>
        </umb-property-layout>
      </uui-box>

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_liveEmailThemePreviewHeadline",
          "Live Email Theme Preview",
        )}>
        <div
          class="email-theme-preview"
          style=${`background:${theme.backgroundColor};font-family:${theme.fontFamily};`}>
          <div
            class="preview-header"
            style=${`background:${emailHeaderBg};color:${emailHeaderText};`}>
            ${previewLogoKey
              ? html`
                  <div class="preview-header-logo-wrap" title=${configuration.store.name || storeNameFallback}>
                    <umb-imaging-thumbnail
                      class="preview-header-logo"
                      .unique=${previewLogoKey}
                      .width=${previewLogoMaxWidth}
                      .height=${60}
                      icon="icon-picture"
                      style=${`max-width:${previewLogoMaxWidth}px;`}></umb-imaging-thumbnail>
                  </div>
                `
              : configuration.store.name || storeNameFallback}
          </div>
          <div
            class="preview-body"
            style=${`background:${theme.contentBackgroundColor};color:${theme.textColor};`}>
            <h4 style="margin:0 0 8px 0;">
              ${localizeTerm(this, "merchelloSettings_emailPreviewHeading", "Order Confirmed")}
            </h4>
            <p style="margin:0 0 12px 0;">
              ${localizeTerm(
                this,
                "merchelloSettings_emailPreviewBody",
                "Thank you for your order! Your items are being prepared for dispatch.",
              )}
            </p>
            <span
              class="preview-button"
              style=${`background:${theme.primaryColor};color:${emailButtonText};`}>
              ${localizeTerm(this, "merchelloSettings_emailPreviewButton", "View Order")}
            </span>
          </div>
          <div class="preview-footer" style=${`color:${theme.secondaryTextColor};`}>
            <div>
              ${configuration.store.name || storeNameFallback} · ${configuration.store.email || "support@example.com"}
            </div>
            ${configuration.email.defaultFooterText
              ? html`<div class="preview-footer-copy">${configuration.email.defaultFooterText}</div>`
              : nothing}
            ${(configuration.email.socialLinks ?? []).filter((l) => l.url?.trim()).length > 0
              ? html`
                  <div class="preview-social-links">
                    ${(configuration.email.socialLinks ?? [])
                      .filter((l) => l.url?.trim())
                      .map(
                        (l) => html`
                          <span style=${`color:${theme.primaryColor};`}>
                            ${l.label?.trim() || l.platform || l.url}
                          </span>
                        `,
                      )}
                  </div>
                `
              : nothing}
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderUcpTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    return html`
      <div class="developer-scope-callout" role="note">
        <uui-icon name="icon-globe"></uui-icon>
        <div>
          <strong>
            ${localizeTerm(
              this,
              "merchelloSettings_ucpIntroTitle",
              "What is Universal Commerce Protocol (UCP)?",
            )}
          </strong>
          <p>
            ${localizeTerm(
              this,
              "merchelloSettings_ucpIntroBody",
              "UCP is an open agentic-commerce standard that lets AI shopping assistants and partner platforms discover your catalogue, calculate shipping and discounts, and complete checkouts via standardised endpoints. Most merchants can keep the defaults unless integrating with external UCP shopping agents.",
            )}
          </p>
        </div>
      </div>

      <umb-property-dataset
        .value=${this._getUcpDatasetValue()}
        @change=${this._handleUcpDatasetChange}>

        <uui-box .headline=${localizeTerm(this, "merchello_settingsUcpHeadline", "UCP")}>
          <umb-property
            alias="publicBaseUrl"
            label=${localizeTerm(this, "merchelloSettings_publicBaseUrlLabel", "Public Base URL")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpPublicBaseUrlDescription",
              "Override the public base URL used in UCP manifest URLs and strict mode. Leave empty to use the store website URL.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="allowedAgents"
            label=${localizeTerm(
              this,
              "merchelloSettings_ucpAllowedAgentsLabel",
              "Allowed Agents",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpAllowedAgentsDescription",
              "Restrict access to specific agent profile URIs (one per line). Use * to allow all agents.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="webhookTimeoutSeconds"
            label=${localizeTerm(
              this,
              "merchelloSettings_ucpWebhookTimeoutLabel",
              "Webhook Timeout (seconds)",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpWebhookTimeoutDescription",
              "Timeout in seconds (1–300) for outbound UCP agent webhook calls.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
            ?readonly=${!canWriteSettings}
            .config=${[{ alias: "validationRange", value: { min: 1, max: 300 } }]}>
          </umb-property>
        </uui-box>

        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_ucpCapabilitiesHeadline",
            "Capabilities",
          )}>
          <umb-property
            alias="capabilityCheckout"
            label=${localizeTerm(this, "merchelloSettings_tabCheckout", "Checkout")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityCheckoutDesc",
              "Allow agents to create and manage checkout sessions.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="capabilityOrder"
            label=${localizeTerm(this, "merchelloSettings_ucpCapabilityOrderLabel", "Order")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityOrderDesc",
              "Allow agents to retrieve order details and status after checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="capabilityCart"
            label=${localizeTerm(this, "merchelloSettings_ucpCapabilityCartLabel", "Cart")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityCartDesc",
              "Allow agents to create and manage shopping carts prior to checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="capabilityIdentityLinking"
            label=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityIdentityLabel",
              "Identity Linking",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityIdentityDesc",
              "Allow agents to link external buyer identities via OAuth 2.0.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="capabilityCatalogSearch"
            label=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityCatalogSearchLabel",
              "Catalogue Search",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityCatalogSearchDesc",
              "Allow agents to search products with query filters and pagination.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="capabilityCatalogLookup"
            label=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityCatalogLookupLabel",
              "Catalogue Lookup",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpCapabilityCatalogLookupDesc",
              "Allow agents to look up products by ID/SKU and inspect interactive variants.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
        </uui-box>

        <uui-box
          headline=${localizeTerm(this, "merchelloSettings_ucpExtensionsHeadline", "Extensions")}>
          <umb-property
            alias="extensionDiscount"
            label=${localizeTerm(this, "merchelloCommon_discount", "Discount")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpExtensionDiscountDesc",
              "Expose discount and promotional code support to agents during checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="extensionFulfillment"
            label=${localizeTerm(this, "merchello_fulfilment", "Fulfilment")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpExtensionFulfilmentDesc",
              "Expose shipping and fulfilment options to agents during checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="extensionBuyerConsent"
            label=${localizeTerm(
              this,
              "merchelloSettings_ucpExtensionBuyerConsentLabel",
              "Buyer Consent",
            )}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpExtensionBuyerConsentDesc",
              "Expose buyer consent purposes such as marketing opt-in during checkout.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
          <umb-property
            alias="extensionAp2Mandates"
            label=${localizeTerm(this, "merchelloSettings_ucpExtensionAp2Label", "AP2 Mandates")}
            description=${localizeTerm(
              this,
              "merchelloSettings_ucpExtensionAp2Desc",
              "Enable AP2 cryptographic mandate verification (merchant_authorization and checkout_mandate).",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle"
            ?readonly=${!canWriteSettings}>
          </umb-property>
        </uui-box>

      </umb-property-dataset>

      ${this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage)
        ? html`
            <uui-box
              .headline=${localizeTerm(
                this,
                "merchello_settingsUcpFlowTesterHeadline",
                "UCP Flow Tester",
              )}>
              <merchello-ucp-flow-tester></merchello-ucp-flow-tester>
            </uui-box>
          `
        : nothing}

    `;
  }

  private _handleMcpConfigChange(e: CustomEvent<StoreConfigurationMcpDto>): void {
    if (!this._configuration) return;
    this._configuration = {
      ...this._configuration,
      mcp: e.detail,
    };
    this._markDirty();
  }

  private _renderMcpTab(): unknown {
    const mcp: StoreConfigurationMcpDto = this._configuration!.mcp ?? {
      enabled: false,
      allowWriteProposals: false,
      publicBaseUrl: null,
      dailyToolCallQuota: 2000,
      defaultRateLimitPerMinute: 60,
      allowedScopes: [],
    };

    return html`
      <merchello-mcp-settings-tab
        .mcpConfig=${mcp}
        .canWriteSettings=${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)}
        @mcp-config-change=${this._handleMcpConfigChange}
        @mcp-validation-change=${this._handleMcpValidationChange}>
      </merchello-mcp-settings-tab>
    `;
  }

  private _getReviewsConfig(): StoreConfigurationReviewsDto {
    const existing = this._configuration?.reviews;
    return {
      enabled: existing?.enabled ?? true,
      autoApproveVerified: existing?.autoApproveVerified ?? true,
      autoApproveUnverified: existing?.autoApproveUnverified ?? false,
      allowGuestReviews: existing?.allowGuestReviews ?? true,
      requireVerifiedToReview: existing?.requireVerifiedToReview ?? false,
      allowPhotoUploads: existing?.allowPhotoUploads ?? true,
      maxPhotosPerReview: existing?.maxPhotosPerReview ?? 4,
      maxPhotoSizeMb: existing?.maxPhotoSizeMb ?? 5,
      enableReviewInvitations: existing?.enableReviewInvitations ?? false,
      invitationTrigger: existing?.invitationTrigger ?? 0,
      invitationDelayDays: existing?.invitationDelayDays ?? 7,
      sendReminderEmail: existing?.sendReminderEmail ?? true,
      reminderDelayDays: existing?.reminderDelayDays ?? 7,
      requireMarketingConsent: existing?.requireMarketingConsent ?? false,
      defaultSort: existing?.defaultSort ?? 0,
    };
  }

  private _normalizeInvitationTriggerValue(value: number | string | undefined): number {
    if (typeof value === "number" && Number.isFinite(value)) return value;
    switch (value) {
      case "OrderDelivered":
      case "1":
        return 1;
      case "OrderPaid":
      case "2":
        return 2;
      default:
        return 0;
    }
  }

  private _normalizeDefaultSortValue(value: number | string | undefined): number {
    if (typeof value === "number" && Number.isFinite(value)) return value;
    switch (value) {
      case "HighestRated":
      case "1":
        return 1;
      case "LowestRated":
      case "2":
        return 2;
      case "MostHelpful":
      case "3":
        return 3;
      default:
        return 0;
    }
  }

  private _updateReviewsConfig(patch: Partial<StoreConfigurationReviewsDto>): void {
    if (!this._configuration) return;
    if (patch.enabled === false) {
      this._clearNumericFieldState(
        "reviewsMaxPhotosPerReview",
        "reviewsMaxPhotoSizeMb",
        "reviewsInvitationDelayDays",
        "reviewsReminderDelayDays",
      );
    } else {
      if (patch.allowPhotoUploads === false) {
        this._clearNumericFieldState("reviewsMaxPhotosPerReview", "reviewsMaxPhotoSizeMb");
      }
      if (patch.enableReviewInvitations === false) {
        this._clearNumericFieldState("reviewsInvitationDelayDays", "reviewsReminderDelayDays");
      } else if (patch.sendReminderEmail === false) {
        this._clearNumericFieldState("reviewsReminderDelayDays");
      }
    }
    this._configuration = {
      ...this._configuration,
      reviews: {
        ...this._getReviewsConfig(),
        ...patch,
      },
    };
    this._markDirty();
  }

  private _renderReviewsTab(): unknown {
    const reviews = this._getReviewsConfig();
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const reviewsChildrenDisabled = !canWriteSettings || !reviews.enabled;
    const triggerValue = String(this._normalizeInvitationTriggerValue(reviews.invitationTrigger));
    const sortValue = String(this._normalizeDefaultSortValue(reviews.defaultSort));
    const reviewsEnabledLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsEnabledLabel",
      "Enable Product Reviews",
    );
    const autoApproveVerifiedLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsAutoApproveVerifiedLabel",
      "Auto-Approve Verified Buyer Reviews",
    );
    const autoApproveUnverifiedLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsAutoApproveUnverifiedLabel",
      "Auto-Approve Unverified Reviews",
    );
    const allowGuestLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsAllowGuestLabel",
      "Allow Guest Reviews",
    );
    const requireVerifiedLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsRequireVerifiedLabel",
      "Require Verified Purchase",
    );
    const allowPhotosLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsAllowPhotosLabel",
      "Allow Photo Uploads",
    );
    const maxPhotosLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsMaxPhotosLabel",
      "Max Photos per Review",
    );
    const maxPhotoSizeLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsMaxPhotoSizeLabel",
      "Max Photo Size (MB)",
    );
    const enableInvitationsLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsEnableInvitationsLabel",
      "Enable Review Invitation Emails",
    );
    const invitationDelayLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsInvitationDelayDaysLabel",
      "Invitation Delay (Days)",
    );
    const sendReminderLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsSendReminderLabel",
      "Send Follow-Up Reminder",
    );
    const reminderDelayLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsReminderDelayDaysLabel",
      "Reminder Delay (Days)",
    );
    const requireConsentLabel = localizeTerm(
      this,
      "merchelloSettings_reviewsRequireConsentLabel",
      "Require Marketing Consent",
    );

    const triggerOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_reviewsTriggerShipmentCreated", "When shipment is created"),
        value: "0",
        selected: triggerValue === "0",
      },
      {
        name: localizeTerm(this, "merchelloSettings_reviewsTriggerOrderDelivered", "When order is delivered"),
        value: "1",
        selected: triggerValue === "1",
      },
      {
        name: localizeTerm(this, "merchelloSettings_reviewsTriggerOrderPaid", "When order is paid"),
        value: "2",
        selected: triggerValue === "2",
      },
    ];

    const sortOptions = [
      {
        name: localizeTerm(this, "merchelloReviews_sortMostRecent", "Most recent"),
        value: "0",
        selected: sortValue === "0",
      },
      {
        name: localizeTerm(this, "merchelloReviews_sortHighestRated", "Highest rated"),
        value: "1",
        selected: sortValue === "1",
      },
      {
        name: localizeTerm(this, "merchelloReviews_sortLowestRated", "Lowest rated"),
        value: "2",
        selected: sortValue === "2",
      },
      {
        name: localizeTerm(this, "merchelloReviews_sortMostHelpful", "Most helpful"),
        value: "3",
        selected: sortValue === "3",
      },
    ];

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_reviewsModerationHeadline",
          "Product Reviews & Moderation",
        )}>
        <umb-property-layout
          label=${reviewsEnabledLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_reviewsEnabledDescription",
            "Show product reviews and star ratings on the storefront and accept new submissions.",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${reviewsEnabledLabel}
              .checked=${reviews.enabled}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                this._updateReviewsConfig({ enabled: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>${reviewsEnabledLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <div class="dependent-group ${reviews.enabled ? "" : "dependent-group--disabled"}">
          <umb-property-layout
            label=${autoApproveVerifiedLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsAutoApproveVerifiedDescription",
              "Automatically publish reviews submitted by verified purchasers without manual moderation.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${autoApproveVerifiedLabel}
                .checked=${reviews.autoApproveVerified}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ autoApproveVerified: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${autoApproveVerifiedLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${autoApproveUnverifiedLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsAutoApproveUnverifiedDescription",
              "Automatically publish reviews when no matching order is found. Recommended off to prevent spam.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${autoApproveUnverifiedLabel}
                .checked=${reviews.autoApproveUnverified}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ autoApproveUnverified: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${autoApproveUnverifiedLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${allowGuestLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsAllowGuestDescription",
              "Allow shoppers who are not signed into a customer account to submit product reviews.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${allowGuestLabel}
                .checked=${reviews.allowGuestReviews}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ allowGuestReviews: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${allowGuestLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${requireVerifiedLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsRequireVerifiedDescription",
              "Only accept reviews from verified buyers (either via invitation token or matched email/order history).",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${requireVerifiedLabel}
                .checked=${reviews.requireVerifiedToReview}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ requireVerifiedToReview: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${requireVerifiedLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloSettings_reviewsDefaultSortLabel", "Default Review Sort Order")}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsDefaultSortDescription",
              "Initial sort order used by storefront product review widgets.",
            )}>
            <div slot="editor">
              <uui-select
                label=${localizeTerm(this, "merchelloSettings_reviewsDefaultSortLabel", "Default Review Sort Order")}
                .options=${sortOptions}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({
                    defaultSort: Number((e.target as HTMLSelectElement).value) || 0,
                  })}>
              </uui-select>
            </div>
          </umb-property-layout>
        </div>
      </uui-box>

      <div class="dependent-group dependent-box-stack ${reviews.enabled ? "" : "dependent-group--disabled"}">
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_reviewsPhotosHeadline",
            "Customer Photo Uploads",
          )}>
          <umb-property-layout
            label=${allowPhotosLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsAllowPhotosDescription",
              "Let reviewers attach product photos (JPEG, PNG, or WebP) validated by magic bytes.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${allowPhotosLabel}
                .checked=${reviews.allowPhotoUploads}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ allowPhotoUploads: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${allowPhotosLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${maxPhotosLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsMaxPhotosDescription",
              "Maximum number of photos a reviewer can attach to a single review (1–10).",
            )}>
            <div slot="editor">
              <uui-input
                type="number"
                min="1"
                max="10"
                label=${maxPhotosLabel}
                .value=${this._numericDrafts.reviewsMaxPhotosPerReview ?? String(reviews.maxPhotosPerReview)}
                ?error=${Boolean(this._numericErrors.reviewsMaxPhotosPerReview)}
                ?disabled=${reviewsChildrenDisabled || !reviews.allowPhotoUploads}
                @input=${(e: Event) =>
                  this._handleIntegerDraftInput(
                    "reviewsMaxPhotosPerReview",
                    (e.target as HTMLInputElement).value,
                    1,
                    10,
                    localizeTerm(
                      this,
                      "merchelloSettings_rangeErrorMin1Max10",
                      "Enter a whole number between 1 and 10.",
                    ),
                    (val) => this._updateReviewsConfig({ maxPhotosPerReview: val }),
                  )}>
              </uui-input>
              ${this._numericErrors.reviewsMaxPhotosPerReview
                ? html`<div class="field-error" role="alert">${this._numericErrors.reviewsMaxPhotosPerReview}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${maxPhotoSizeLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsMaxPhotoSizeDescription",
              "Maximum upload size per review photo in megabytes (1–25 MB).",
            )}>
            <div slot="editor">
              <uui-input
                type="number"
                min="1"
                max="25"
                label=${maxPhotoSizeLabel}
                .value=${this._numericDrafts.reviewsMaxPhotoSizeMb ?? String(reviews.maxPhotoSizeMb)}
                ?error=${Boolean(this._numericErrors.reviewsMaxPhotoSizeMb)}
                ?disabled=${reviewsChildrenDisabled || !reviews.allowPhotoUploads}
                @input=${(e: Event) =>
                  this._handleIntegerDraftInput(
                    "reviewsMaxPhotoSizeMb",
                    (e.target as HTMLInputElement).value,
                    1,
                    25,
                    localizeTerm(
                      this,
                      "merchelloSettings_rangeErrorMin1Max25",
                      "Enter a whole number between 1 and 25.",
                    ),
                    (val) => this._updateReviewsConfig({ maxPhotoSizeMb: val }),
                  )}>
              </uui-input>
              ${this._numericErrors.reviewsMaxPhotoSizeMb
                ? html`<div class="field-error" role="alert">${this._numericErrors.reviewsMaxPhotoSizeMb}</div>`
                : nothing}
            </div>
          </umb-property-layout>
        </uui-box>

        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_reviewsInvitationsHeadline",
            "Automated Post-Purchase Invitations",
          )}>
          <umb-property-layout
            label=${enableInvitationsLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsEnableInvitationsDescription",
              "Automatically schedule verified review request emails after fulfilment or payment.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${enableInvitationsLabel}
                .checked=${reviews.enableReviewInvitations}
                ?disabled=${reviewsChildrenDisabled}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ enableReviewInvitations: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${enableInvitationsLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloSettings_reviewsInvitationTriggerLabel", "Invitation Trigger")}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsInvitationTriggerDescription",
              "Order lifecycle event that schedules the post-purchase review invitation.",
            )}>
            <div slot="editor">
              <uui-select
                label=${localizeTerm(this, "merchelloSettings_reviewsInvitationTriggerLabel", "Invitation Trigger")}
                .options=${triggerOptions}
                ?disabled=${reviewsChildrenDisabled || !reviews.enableReviewInvitations}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({
                    invitationTrigger: Number((e.target as HTMLSelectElement).value) || 0,
                  })}>
              </uui-select>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${invitationDelayLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsInvitationDelayDaysDescription",
              "Number of days after the trigger event before sending the initial review request.",
            )}>
            <div slot="editor">
              <uui-input
                type="number"
                min="0"
                max="90"
                label=${invitationDelayLabel}
                .value=${this._numericDrafts.reviewsInvitationDelayDays ?? String(reviews.invitationDelayDays)}
                ?error=${Boolean(this._numericErrors.reviewsInvitationDelayDays)}
                ?disabled=${reviewsChildrenDisabled || !reviews.enableReviewInvitations}
                @input=${(e: Event) =>
                  this._handleIntegerDraftInput(
                    "reviewsInvitationDelayDays",
                    (e.target as HTMLInputElement).value,
                    0,
                    90,
                    localizeTerm(
                      this,
                      "merchelloSettings_rangeErrorMin0Max90",
                      "Enter a whole number between 0 and 90.",
                    ),
                    (val) => this._updateReviewsConfig({ invitationDelayDays: val }),
                  )}>
              </uui-input>
              ${this._numericErrors.reviewsInvitationDelayDays
                ? html`<div class="field-error" role="alert">${this._numericErrors.reviewsInvitationDelayDays}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${sendReminderLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsSendReminderDescription",
              "Send one polite reminder if the customer has not reviewed after the first email.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${sendReminderLabel}
                .checked=${reviews.sendReminderEmail}
                ?disabled=${reviewsChildrenDisabled || !reviews.enableReviewInvitations}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ sendReminderEmail: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${sendReminderLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${reminderDelayLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsReminderDelayDaysDescription",
              "Days after the first invitation email before sending a single reminder.",
            )}>
            <div slot="editor">
              <uui-input
                type="number"
                min="1"
                max="60"
                label=${reminderDelayLabel}
                .value=${this._numericDrafts.reviewsReminderDelayDays ?? String(reviews.reminderDelayDays)}
                ?error=${Boolean(this._numericErrors.reviewsReminderDelayDays)}
                ?disabled=${reviewsChildrenDisabled || !reviews.enableReviewInvitations || !reviews.sendReminderEmail}
                @input=${(e: Event) =>
                  this._handleIntegerDraftInput(
                    "reviewsReminderDelayDays",
                    (e.target as HTMLInputElement).value,
                    1,
                    60,
                    localizeTerm(
                      this,
                      "merchelloSettings_rangeErrorMin1Max60",
                      "Enter a whole number between 1 and 60.",
                    ),
                    (val) => this._updateReviewsConfig({ reminderDelayDays: val }),
                  )}>
              </uui-input>
              ${this._numericErrors.reviewsReminderDelayDays
                ? html`<div class="field-error" role="alert">${this._numericErrors.reviewsReminderDelayDays}</div>`
                : nothing}
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${requireConsentLabel}
            description=${localizeTerm(
              this,
              "merchelloSettings_reviewsRequireConsentDescription",
              "Only send review invitations to customers who opted into marketing communications.",
            )}>
            <div slot="editor">
              <uui-toggle
                label=${requireConsentLabel}
                .checked=${reviews.requireMarketingConsent}
                ?disabled=${reviewsChildrenDisabled || !reviews.enableReviewInvitations}
                @change=${(e: Event) =>
                  this._updateReviewsConfig({ requireMarketingConsent: (e.target as HTMLInputElement).checked })}>
                <uui-visually-hidden>${requireConsentLabel}</uui-visually-hidden>
              </uui-toggle>
            </div>
          </umb-property-layout>
        </uui-box>
      </div>
    `;
  }

  private _renderInstantSaveNote(): unknown {
    return html`
      <div class="instant-save-section-note" role="note">
        <uui-icon name="icon-check"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloSettings_instantSaveSectionNote",
            "Changes in this section save immediately without clicking Save settings.",
          )}
        </span>
      </div>
    `;
  }

  private _renderCurrentTab(): unknown {
    switch (this._activeTab) {
      case "store":
        return this._renderStoreTab();
      case "policies":
        return this._renderPoliciesTab();
      case "checkout-appearance":
        return this._renderCheckoutAppearanceSection();
      case "checkout-flow":
        return this._renderCheckoutFlowSection();
      case "checkout":
        return this._renderCheckoutTab();
      case "returns":
        return this._renderReturnsTab();
      case "email":
        return this._renderEmailTab();
      case "reviews":
        return this._renderReviewsTab();
      case "ucp":
        return this._renderUcpTab();
      case "mcp":
        return this._renderMcpTab();
      case "order-statuses":
        return html`
          ${this._renderInstantSaveNote()}
          <merchello-custom-order-statuses-tab></merchello-custom-order-statuses-tab>
        `;
      case "document-templates":
        return html`
          ${this._renderInstantSaveNote()}
          <merchello-document-templates-tab></merchello-document-templates-tab>
        `;
      case "config-sync":
        return html`
          ${this._renderInstantSaveNote()}
          <merchello-config-sync-tab
            .hasUnsavedSettings=${this._isDirty}
            @config-imported=${this._handleConfigImported}>
          </merchello-config-sync-tab>
        `;
      default:
        return nothing;
    }
  }

  private async _refreshInvoiceNumberPreview(template?: string | null, prefix?: string | null): Promise<void> {
    const requestId = ++this.#invoicePreviewRequestId;
    const previewStoreId = getActiveStoreId();
    const { data } = await MerchelloApi.getInvoiceNumberPreview(template, prefix);
    if (!this.isConnected || requestId !== this.#invoicePreviewRequestId || getActiveStoreId() !== previewStoreId) {
      return;
    }
    if (data) {
      this._invoiceNumberPreview = data;
    }
  }

  private _renderOrderCalculationAndNumberingBox(): unknown {
    if (!this._configuration) return nothing;
    const store = this._configuration.store;
    const roundingMode = store.orderRoundingMode ?? 0;
    const taxSource = store.taxCalculationSource ?? 0;
    const measurementSystem = store.measurementSystem ?? 0;
    const freezePrices = store.freezeBasketPrices ?? false;
    const freezeDuration = store.priceFreezeDurationMinutes ?? 1440;
    const pricesIncludeTax = store.pricesIncludeTax ?? false;
    const shippingPricesIncludeTax = store.shippingPricesIncludeTax ?? false;
    const enableCrossBorderDynamicVat = store.enableCrossBorderDynamicVat ?? false;
    const vatPreview = calculateGrossVatPreview(this._vatPreviewPrice, this._vatPreviewRate, pricesIncludeTax);
    const homeCountryOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloSettings_useDefaultShippingCountry",
          "Use Default Shipping Country",
        ),
        value: "",
        selected: !store.homeTaxCountryCode,
      },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code.toUpperCase() === (store.homeTaxCountryCode ?? "").toUpperCase(),
      })),
    ];

    const roundingOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloSettings_roundingDefault",
          "Default (Standard Merchello)",
        ),
        value: "0",
        selected: roundingMode === 0,
      },
      {
        name: localizeTerm(
          this,
          "merchelloSettings_roundingUnit",
          "Unit (Round each unit before multiplying qty)",
        ),
        value: "10",
        selected: roundingMode === 10,
      },
      {
        name: localizeTerm(
          this,
          "merchelloSettings_roundingLine",
          "Line (Round each line total individually)",
        ),
        value: "20",
        selected: roundingMode === 20,
      },
      {
        name: localizeTerm(
          this,
          "merchelloSettings_roundingTotal",
          "Total (Sum exact values, round order totals)",
        ),
        value: "30",
        selected: roundingMode === 30,
      },
    ];

    const taxSourceOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloSettings_taxSourceDestination",
          "Destination (Customer shipping address)",
        ),
        value: "0",
        selected: taxSource === 0,
      },
      {
        name: localizeTerm(
          this,
          "merchelloSettings_taxSourceOrigin",
          "Origin (Warehouse / store address)",
        ),
        value: "10",
        selected: taxSource === 10,
      },
    ];

    const measurementOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_measurementMetric", "Metric (kg / cm)"),
        value: "0",
        selected: measurementSystem === 0,
      },
      {
        name: localizeTerm(this, "merchelloSettings_measurementImperial", "Imperial (lb / in)"),
        value: "10",
        selected: measurementSystem === 10,
      },
    ];

    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const updateStorePatch = (patch: Partial<StoreConfigurationDto["store"]>) => {
      if (!canWriteSettings || !this._configuration) return;
      if (patch.freezeBasketPrices === false) {
        this._clearNumericFieldState("priceFreezeDurationMinutes");
      }
      this._configuration = {
        ...this._configuration,
        store: {
          ...this._configuration.store,
          ...patch,
        },
      };
      this._markDirty();
    };

    const invoiceTemplateLabel = localizeTerm(
      this,
      "merchelloSettings_invoiceNumberTemplateLabel",
      "Invoice Number Template",
    );
    const roundingLabel = localizeTerm(
      this,
      "merchelloSettings_orderRoundingModeLabel",
      "Order Rounding Mode",
    );
    const taxSourceLabel = localizeTerm(
      this,
      "merchelloSettings_taxCalculationSourceLabel",
      "Tax Calculation Source",
    );
    const measurementLabel = localizeTerm(
      this,
      "merchelloSettings_measurementSystemLabel",
      "Measurement System",
    );
    const discountSelectionModeLabel = localizeTerm(
      this,
      "merchelloSettings_discountSelectionModeLabel",
      "Discount Selection Mode",
    );
    const currentDiscountMode =
      store.discountSelectionMode === "BestDiscountWins" || store.discountSelectionMode === 10
        ? "BestDiscountWins"
        : "Priority";
    const discountSelectionModeOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloSettings_discountSelectionModePriority",
          "Priority Order (default)",
        ),
        value: "Priority",
        selected: currentDiscountMode === "Priority",
      },
      {
        name: localizeTerm(
          this,
          "merchelloSettings_discountSelectionModeBest",
          "Best Discount Wins (highest savings for shopper)",
        ),
        value: "BestDiscountWins",
        selected: currentDiscountMode === "BestDiscountWins",
      },
    ];
    const freezePricesLabel = localizeTerm(
      this,
      "merchelloSettings_freezeBasketPricesLabel",
      "Freeze Basket Prices",
    );
    const catalogPricesIncludeTaxLabel = localizeTerm(
      this,
      "merchelloSettings_catalogPricesIncludeTaxLabel",
      "Catalogue Prices Include Tax (Gross Pricing)",
    );
    const shippingPricesIncludeTaxLabel = localizeTerm(
      this,
      "merchelloSettings_shippingPricesIncludeTaxLabel",
      "Shipping Prices Include Tax",
    );
    const homeTaxCountryLabel = localizeTerm(
      this,
      "merchelloSettings_homeTaxCountryLabel",
      "Home Tax Country",
    );

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_orderCalculationHeadline",
          "Order Calculation, Numbering & Measurements",
        )}>
        <umb-property-layout
          label=${invoiceTemplateLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_invoiceNumberTemplateDescription",
            "Optional dynamic pattern supporting {PREFIX}, {YYYY}, {YY}, {MM}, {DD}, {SEQ:00000}, and {RAND:4}. Leave blank to use the standard Invoice Prefix + sequence.",
          )}>
          <div slot="editor" class="template-preview-row">
            <uui-input
              label=${invoiceTemplateLabel}
              .value=${store.invoiceNumberTemplate ?? ""}
              placeholder="${store.invoiceNumberPrefix || 'INV-'}{YYYY}-{SEQ:00000}"
              ?disabled=${!canWriteSettings}
              @input=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value;
                this._clearInvoiceNumberPreview();
                updateStorePatch({ invoiceNumberTemplate: val || null });
              }}
            ></uui-input>
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloCommon_preview", "Preview")}
              @click=${() => void this._refreshInvoiceNumberPreview(store.invoiceNumberTemplate, store.invoiceNumberPrefix)}>
              ${localizeTerm(this, "merchelloCommon_preview", "Preview")}
            </uui-button>
            ${this._invoiceNumberPreview
              ? html`
                  <uui-tag
                    color=${this._invoiceNumberPreview.preview ? "positive" : "danger"}
                    look="secondary">
                    ${this._invoiceNumberPreview.preview
                      ? localizeTerm(
                          this,
                          "merchelloSettings_invoiceNumberTemplateExample",
                          "Example: %0%",
                          this._invoiceNumberPreview.preview,
                        )
                      : localizeTerm(
                          this,
                          "merchelloSettings_invalidTemplate",
                          "Invalid template",
                        )}
                  </uui-tag>
                `
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${roundingLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_orderRoundingModeDescription",
            "Controls where tax and line totals are rounded to match ERP or local VAT accounting rules.",
          )}>
          <div slot="editor">
            <uui-select
              label=${roundingLabel}
              ?disabled=${!canWriteSettings}
              .options=${roundingOptions}
              @change=${(e: Event) =>
                updateStorePatch({ orderRoundingMode: Number((e.target as HTMLSelectElement).value) })}
            ></uui-select>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${taxSourceLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_taxCalculationSourceDescription",
            "Choose whether centralised tax rates and shipping tax resolve from the customer's destination address or your origin warehouse address.",
          )}>
          <div slot="editor">
            <uui-select
              label=${taxSourceLabel}
              ?disabled=${!canWriteSettings}
              .options=${taxSourceOptions}
              @change=${(e: Event) =>
                updateStorePatch({ taxCalculationSource: Number((e.target as HTMLSelectElement).value) })}
            ></uui-select>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${discountSelectionModeLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_discountSelectionModeDescription",
            "Controls how non-combinable discounts compete at checkout. Priority Order uses lowest priority number first; Best Discount Wins evaluates valid combinations and applies whichever saves the shopper the most.",
          )}>
          <div slot="editor" class="editor-with-link">
            <uui-select
              label=${discountSelectionModeLabel}
              .options=${discountSelectionModeOptions}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                updateStorePatch({
                  discountSelectionMode: (e.target as HTMLSelectElement).value as "Priority" | "BestDiscountWins",
                })}
            ></uui-select>
            <a class="inline-nav-link" href=${getDiscountsListHref()}>
              ${localizeTerm(this, "merchelloSettings_manageDiscountsLink", "Manage Discounts")}
            </a>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${measurementLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_measurementSystemDescription",
            "Display weight and dimensions in Metric (kg/cm) or Imperial (lb/in) across Backoffice product & shipping editors. Values always persist canonically in metric.",
          )}>
          <div slot="editor">
            <uui-select
              label=${measurementLabel}
              ?disabled=${!canWriteSettings}
              .options=${measurementOptions}
              @change=${(e: Event) =>
                updateStorePatch({ measurementSystem: Number((e.target as HTMLSelectElement).value) })}
            ></uui-select>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${freezePricesLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_freezeBasketPricesDescription",
            "Locks product unit prices when added to a basket so mid-checkout catalogue edits do not change totals during the freeze window.",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${freezePricesLabel}
              .checked=${freezePrices}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                updateStorePatch({ freezeBasketPrices: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>${freezePricesLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        ${freezePrices
          ? html`
              <umb-property-layout
                label=${localizeTerm(
                  this,
                  "merchelloSettings_priceFreezeDurationLabel",
                  "Price Freeze Duration (Minutes)",
                )}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_priceFreezeDurationDescription",
                  "How long frozen basket prices remain valid before automatically thawing to current catalogue prices (default 1440 = 24 hours).",
                )}>
                <div slot="editor">
                  <uui-input
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_priceFreezeDurationInputLabel",
                      "Price freeze duration in minutes",
                    )}
                    type="number"
                    min="1"
                    ?disabled=${!canWriteSettings}
                    ?error=${Boolean(this._numericErrors.priceFreezeDurationMinutes)}
                    .value=${this._numericDrafts.priceFreezeDurationMinutes ?? String(freezeDuration)}
                    @input=${(e: Event) =>
                      this._handleIntegerDraftInput(
                        "priceFreezeDurationMinutes",
                        (e.target as HTMLInputElement).value,
                        1,
                        undefined,
                        localizeTerm(
                          this,
                          "merchelloSettings_rangeErrorMin1",
                          "Enter a whole number of at least 1.",
                        ),
                        (val) => updateStorePatch({ priceFreezeDurationMinutes: val }),
                      )}
                  ></uui-input>
                  ${this._numericErrors.priceFreezeDurationMinutes
                    ? html`<div class="field-error" role="alert">${this._numericErrors.priceFreezeDurationMinutes}</div>`
                    : nothing}
                </div>
              </umb-property-layout>
            `
          : nothing}

        <div class="developer-scope-callout tax-pricing-callout" role="note">
          <uui-icon name="icon-info"></uui-icon>
          <div>
            <strong>
              ${localizeTerm(
                this,
                "merchelloSettings_grossVsDisplayTaxTitle",
                "Gross Pricing vs Display Prices Inc Tax",
              )}
            </strong>
            <p>
              ${localizeTerm(
                this,
                "merchelloSettings_grossVsDisplayTaxBody",
                "Catalogue Prices Include Tax (Gross Pricing) controls how product prices are stored and calculated (VAT/GST backed out from stored gross prices vs added on top of net prices). Display Prices Inc Tax above controls only whether storefront shoppers see tax-inclusive prices by default.",
              )}
            </p>
          </div>
        </div>

        <umb-property-layout
          label=${catalogPricesIncludeTaxLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_catalogPricesIncludeTaxDescription",
            "When enabled, catalogue prices are stored inclusive of VAT/GST (e.g. UK/EU retail). Tax is extracted cleanly via penny-accurate back-out instead of added on top.",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${catalogPricesIncludeTaxLabel}
              .checked=${pricesIncludeTax}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                updateStorePatch({ pricesIncludeTax: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>${catalogPricesIncludeTaxLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${shippingPricesIncludeTaxLabel}
          description=${localizeTerm(
            this,
            "merchelloSettings_shippingPricesIncludeTaxDescription",
            "When enabled, flat-rate shipping prices are entered inclusive of VAT/GST and tax is backed out rather than added on top.",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${shippingPricesIncludeTaxLabel}
              .checked=${shippingPricesIncludeTax}
              ?disabled=${!canWriteSettings}
              @change=${(e: Event) =>
                updateStorePatch({ shippingPricesIncludeTax: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>${shippingPricesIncludeTaxLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        ${pricesIncludeTax
          ? html`
              <umb-property-layout
                label=${localizeTerm(
                  this,
                  "merchelloSettings_crossBorderDynamicVatLabel",
                  "Cross-Border Dynamic VAT",
                )}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_crossBorderDynamicVatDescription",
                  "For gross catalogues selling across VAT jurisdictions, strip home VAT to derive the net base price and re-apply the destination country's VAT rate (OSS/IOSS).",
                )}>
                <div slot="editor">
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_enableCrossBorderDynamicVatAria",
                      "Enable cross-border dynamic VAT",
                    )}
                    .checked=${enableCrossBorderDynamicVat}
                    ?disabled=${!canWriteSettings}
                    @change=${(e: Event) =>
                      updateStorePatch({ enableCrossBorderDynamicVat: (e.target as HTMLInputElement).checked })}>
                    <uui-visually-hidden>
                      ${localizeTerm(
                        this,
                        "merchelloSettings_enableCrossBorderDynamicVatAria",
                        "Enable cross-border dynamic VAT",
                      )}
                    </uui-visually-hidden>
                  </uui-toggle>
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${homeTaxCountryLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSettings_homeTaxCountryDescription",
                  "Country whose VAT rate is embedded in your gross catalogue prices (used for B2B Tax-Exempt VAT stripping and Cross-Border Dynamic VAT).",
                )}>
                <div slot="editor">
                  <uui-select
                    label=${homeTaxCountryLabel}
                    ?disabled=${!canWriteSettings}
                    .options=${homeCountryOptions}
                    @change=${(e: Event) =>
                      updateStorePatch({ homeTaxCountryCode: (e.target as HTMLSelectElement).value || null })}
                  ></uui-select>
                </div>
              </umb-property-layout>
            `
          : nothing}

        <div class="vat-preview-box">
          <div class="vat-preview-header">
            <strong>
              ${pricesIncludeTax
                ? localizeTerm(
                    this,
                    "merchelloSettings_liveTaxPreviewGross",
                    "Live Tax Preview (Gross / Tax-Inclusive)",
                  )
                : localizeTerm(
                    this,
                    "merchelloSettings_liveTaxPreviewNet",
                    "Live Tax Preview (Net / Tax-Exclusive)",
                  )}
            </strong>
            <div class="vat-preview-inputs">
              <label>
                ${localizeTerm(this, "merchelloCommon_price", "Price")}
                <uui-input
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_sampleCatalogPriceAria",
                    "Sample catalogue price",
                  )}
                  type="number"
                  step="0.01"
                  .value=${String(this._vatPreviewPrice)}
                  @input=${(e: Event) => {
                    const n = Number((e.target as HTMLInputElement).value);
                    if (Number.isFinite(n) && n >= 0) this._vatPreviewPrice = n;
                  }}></uui-input>
              </label>
              <label>
                ${localizeTerm(this, "merchelloSettings_vatPercentLabel", "VAT %")}
                <uui-input
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_sampleTaxRateAria",
                    "Sample tax rate percent",
                  )}
                  type="number"
                  step="0.0001"
                  .value=${String(this._vatPreviewRate)}
                  @input=${(e: Event) => {
                    const n = Number((e.target as HTMLInputElement).value);
                    if (Number.isFinite(n) && n >= 0) this._vatPreviewRate = n;
                  }}></uui-input>
              </label>
            </div>
          </div>
          <div class="vat-preview-results">
            <span>
              ${localizeTerm(this, "merchelloSettings_vatPreviewNet", "Net:")}
              <strong>${formatCurrency(vatPreview.netPrice, store.storeCurrencyCode)}</strong>
            </span>
            <span>
              ${localizeTerm(
                this,
                "merchelloSettings_vatPreviewTax",
                "Tax (%0%%):",
                vatPreview.taxRatePercent,
              )}
              <strong>${formatCurrency(vatPreview.taxAmount, store.storeCurrencyCode)}</strong>
            </span>
            <span>
              ${localizeTerm(
                this,
                "merchelloSettings_vatPreviewCustomerTotal",
                "Customer Total:",
              )}
              <strong>${formatCurrency(vatPreview.grossTotal, store.storeCurrencyCode)}</strong>
            </span>
            <span>
              ${localizeTerm(
                this,
                "merchelloSettings_vatPreviewB2bTaxExempt",
                "B2B Tax-Exempt:",
              )}
              <strong>${formatCurrency(vatPreview.b2bTaxExemptTotal, store.storeCurrencyCode)}</strong>
            </span>
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderErrorBanner(): unknown {
    if (!this._errorMessage) {
      return nothing;
    }

    return html`
      <uui-box class="error-box" role="alert">
        <div class="error-message">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
        </div>
      </uui-box>
    `;
  }

  private _renderAllStoresPicker(): unknown {
    const stores = this.#storeController.stores;
    const manageStoresLabel = localizeTerm(
      this,
      "merchelloSettings_manageStores",
      "Manage Stores",
    );
    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_selectStoreToConfigureHeadline",
          "Select a Store to Configure",
        )}>
        <div slot="header-actions">
          <uui-button look="secondary" compact label=${manageStoresLabel} href=${getStoresListHref()}>
            ${manageStoresLabel}
          </uui-button>
        </div>

        <p class="all-stores-intro">
          ${localizeTerm(
            this,
            "merchelloSettings_allStoresIntro",
            "Store settings — including base currency, store identity, checkout branding, policies, email theme, order statuses, and document templates — are configured individually per store. Choose a store below to edit its settings.",
          )}
        </p>

        <div class="store-picker-grid">
          ${stores.map(
            (store) => html`
              <div class="store-picker-card">
                <div class="store-picker-meta">
                  <div class="store-picker-title">
                    <strong>${store.displayName}</strong>
                    ${store.isDefault
                      ? html`<uui-tag color="positive" look="primary">${localizeTerm(
                          this,
                          "merchelloCommon_default",
                          "Default",
                        )}</uui-tag>`
                      : nothing}
                  </div>
                  <div class="store-picker-sub">
                    <code>${store.storeKey}</code>
                    <span>·</span>
                    <span>${store.storeCurrencyCode} (${store.storeCurrencySymbol})</span>
                    <span>·</span>
                    <span>${formatStoreModeLabel(store.storeMode)}</span>
                  </div>
                </div>
                <uui-button
                  look="primary"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_configureNamedStore",
                    "Configure %0%",
                    store.displayName,
                  )}
                  @click=${() => void this._handleInlineStoreSwitch(store.id)}>
                  ${localizeTerm(this, "merchelloCommon_configure", "Configure")}
                </uui-button>
              </div>
            `,
          )}
        </div>
      </uui-box>
    `;
  }

  override render() {
    if (this._isAllStoresSelectedInMultiStore()) {
      return this._renderAllStoresPicker();
    }

    if (this._isLoading) {
      return html`
        <div class="loading">
          <uui-loader></uui-loader>
        </div>
      `;
    }

    if (!this._configuration) {
      const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
      return html`
        ${this._renderErrorBanner()}
        <div class="retry-actions">
          <uui-button label=${retryLabel} look="secondary" @click=${this._loadConfiguration}>
            ${retryLabel}
          </uui-button>
        </div>
      `;
    }

    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const activeStore = this.#storeController.activeStore;
    const switchOptions = this.#storeController.stores.map((s) => ({
      name: `${s.displayName} (${s.storeCurrencyCode})`,
      value: s.id,
      selected: Boolean(activeStore && s.id.toLowerCase() === activeStore.id.toLowerCase()),
    }));
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const manageStoresLabel = localizeTerm(
      this,
      "merchelloSettings_manageStores",
      "Manage Stores",
    );
    const firstIssue = this._getFirstValidationIssue();
    const canSaveNow = this.#canSaveConfiguration();
    const saveChangesLabel = this._isSaving
      ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
      : localizeTerm(this, "merchelloSettings_saveChangesButton", "Save Changes");
    const discardLabel = localizeTerm(this, "merchelloCommon_discard", "Discard");

    return html`
      ${isMultiStore && activeStore
        ? html`
            <div class="store-context-banner" role="status">
              <div class="store-context-left">
                <div class="store-context-icon">
                  <uui-icon name="icon-globe-alt"></uui-icon>
                </div>
                <div class="store-context-copy">
                  <span class="store-context-kicker">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_perStoreConfigKicker",
                      "Per-store configuration",
                    )}
                  </span>
                  <div class="store-context-title">
                    <strong>${activeStore.displayName}</strong>
                    <code class="store-key-chip">${activeStore.storeKey}</code>
                    <uui-tag look="secondary">${activeStore.storeCurrencyCode} (${activeStore.storeCurrencySymbol})</uui-tag>
                    <uui-tag look="secondary">${formatStoreModeLabel(activeStore.storeMode)}</uui-tag>
                    ${activeStore.isDefault
                      ? html`<uui-tag color="positive" look="primary">${localizeTerm(
                          this,
                          "merchelloCommon_default",
                          "Default",
                        )}</uui-tag>`
                      : nothing}
                  </div>
                </div>
              </div>
              <div class="store-context-actions">
                ${this.#storeController.canSwitchStores
                  ? html`
                      <uui-select
                        class="inline-store-select"
                        label=${localizeTerm(
                          this,
                          "merchelloSettings_switchStoreToConfigureLabel",
                          "Switch store to configure",
                        )}
                        .options=${switchOptions}
                        @change=${(e: Event) =>
                          void this._handleInlineStoreSwitch((e.target as HTMLSelectElement).value)}>
                      </uui-select>
                    `
                  : nothing}
                <uui-button look="outline" compact label=${manageStoresLabel} href=${getStoresListHref()}>
                  ${manageStoresLabel}
                </uui-button>
              </div>
            </div>
          `
        : nothing}

      ${this._redirectedFromSearchTab
        ? html`
            <div class="developer-scope-callout search-moved-banner" role="status">
              <uui-icon name="icon-search"></uui-icon>
              <div class="search-moved-copy">
                <strong>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_searchMovedTitle",
                    "Search Providers have moved to Providers",
                  )}
                </strong>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_searchMovedBody",
                    "Configure search providers and index health alongside Payments, Shipping, Tax, and Address Lookup.",
                  )}
                </p>
              </div>
              <uui-button
                look="primary"
                compact
                label=${localizeTerm(this, "merchelloSettings_openSearchProviders", "Open Search Providers")}
                href=${getProvidersViewHref("search")}>
                ${localizeTerm(this, "merchelloSettings_openSearchProviders", "Open Search Providers")}
              </uui-button>
            </div>
          `
        : nothing}

      ${this._renderErrorBanner()}

      ${this._isDirty
        ? html`
            <div class="unsaved-banner ${firstIssue ? "unsaved-banner--error" : ""}" role="status">
              <div class="unsaved-banner-message">
                <uui-icon name=${firstIssue ? "icon-alert" : "icon-edit"}></uui-icon>
                <span>
                  ${firstIssue
                    ? firstIssue.message
                    : localizeTerm(
                        this,
                        "merchelloSettings_unsavedChangesBanner",
                        "You have unsaved configuration changes.",
                      )}
                </span>
              </div>
              <div class="unsaved-banner-actions">
                ${firstIssue && firstIssue.tab !== this._activeTab
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${localizeTerm(this, "merchelloSettings_viewIssueButton", "Go to Issue")}
                        @click=${() => this._navigateToIssueTab(firstIssue.tab)}>
                        ${localizeTerm(this, "merchelloSettings_viewIssueButton", "Go to Issue")}
                      </uui-button>
                    `
                  : nothing}
                ${canWriteSettings
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${discardLabel}
                        ?disabled=${this._isSaving}
                        @click=${() => void this._handleDiscardChanges()}>
                        ${discardLabel}
                      </uui-button>
                      <uui-button
                        look="primary"
                        color="positive"
                        compact
                        label=${saveChangesLabel}
                        .state=${this._isSaving ? "waiting" : undefined}
                        ?disabled=${!canSaveNow}
                        @click=${() => void this._handleSave()}>
                        ${saveChangesLabel}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </div>
          `
        : nothing}

      <div class="tab-content">
        ${this._renderCurrentTab()}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .tab-content {
      display: grid;
      gap: var(--uui-size-space-4);
      padding-bottom: var(--uui-size-space-4);
      min-width: 0;
    }

    .tab-content > umb-property-dataset {
      display: grid;
      gap: var(--uui-size-space-4);
    }

    .instant-save-section-note {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .instant-save-section-note uui-icon {
      flex-shrink: 0;
      color: var(--uui-color-interactive);
    }

    .search-moved-banner {
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-4);
    }

    .search-moved-copy {
      flex: 1;
      min-width: 220px;
    }

    .editor-with-link {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      align-items: flex-start;
    }

    .inline-nav-link {
      color: var(--uui-color-interactive);
      font-size: var(--uui-type-small-size);
      font-weight: 600;
      text-decoration: underline;
    }

    .tax-pricing-callout {
      margin-block: var(--uui-size-space-3);
    }

    .dependent-group {
      transition: opacity 140ms ease;
    }

    .dependent-group--disabled {
      opacity: 0.55;
    }

    .dependent-box-stack {
      display: grid;
      gap: var(--uui-size-space-4);
    }

    .social-link-item {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .retry-actions {
      display: flex;
      justify-content: flex-end;
      gap: var(--uui-size-space-3);
    }

    .returns-resolution-toggles {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-4);
      align-items: center;
    }

    .color-picker-field {
      width: 100%;
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      min-height: 2.5rem;
    }

    .color-picker-field uui-color-picker {
      --uui-color-picker-width: 280px;
      width: 280px;
      max-width: 100%;
      flex: 0 0 auto;
    }

    .color-hex-value {
      font-family: var(--uui-font-monospace, monospace);
      font-size: var(--uui-type-small-size);
      padding: 2px 8px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text);
    }

    .color-hex-empty {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .store-mode-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-2);
    }

    .error-box {
      border: 1px solid var(--uui-color-danger-standalone);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      min-height: 2rem;
    }

    .store-context-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-inline-start: 4px solid var(--uui-color-interactive, #3544b1);
      color: var(--uui-color-text);
    }

    .store-context-left {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      min-width: 0;
    }

    .store-context-icon {
      width: 34px;
      height: 34px;
      border-radius: 6px;
      flex-shrink: 0;
      display: flex;
      align-items: center;
      justify-content: center;
      background: color-mix(in srgb, var(--uui-color-interactive, #3544b1) 10%, transparent);
      color: var(--uui-color-interactive, #3544b1);
    }

    .store-context-copy {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .store-context-kicker {
      font-size: 0.72rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.05em;
      color: var(--uui-color-text-alt);
    }

    .store-context-title {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      font-size: 0.95rem;
    }

    .store-key-chip {
      font-size: 0.78rem;
      padding: 1px 6px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
    }

    .store-context-actions {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .inline-store-select {
      min-width: 210px;
    }

    .all-stores-intro {
      margin: 0 0 var(--uui-size-space-4);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    .store-picker-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(290px, 1fr));
      gap: var(--uui-size-space-3);
    }

    .store-picker-card {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .store-picker-meta {
      display: flex;
      flex-direction: column;
      gap: 4px;
      min-width: 0;
    }

    .store-picker-title {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .store-picker-sub {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: 6px;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .developer-scope-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    .developer-scope-callout uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--uui-color-interactive, #3544b1);
    }

    .developer-scope-callout strong {
      display: block;
      margin-bottom: 2px;
    }

    .developer-scope-callout p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .checkout-branding-split {
      display: grid;
      grid-template-columns: minmax(0, 1fr);
      gap: var(--uui-size-space-4);
      align-items: start;
    }

    @media (min-width: 1080px) {
      .checkout-branding-split {
        grid-template-columns: minmax(0, 1.15fr) minmax(280px, 0.95fr);
      }

      .checkout-preview-column {
        position: sticky;
        top: var(--uui-size-space-4);
        container-type: inline-size;
      }
    }

    .checkout-branding-column,
    .checkout-preview-column {
      min-width: 0;
    }

    .checkout-theme-preview {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow: hidden;
      width: 100%;
    }

    .checkout-preview-header {
      position: relative;
      overflow: hidden;
      display: flex;
      align-items: center;
      min-height: 58px;
      padding: 14px 20px;
    }

    .checkout-preview-header-bg {
      position: absolute;
      inset: 0;
      width: 100%;
      height: 100%;
      object-fit: cover;
      opacity: 0.35;
      pointer-events: none;
    }

    .checkout-preview-brand-wrap {
      position: relative;
      z-index: 1;
      display: flex;
      align-items: center;
    }

    .checkout-preview-logo {
      display: block;
      width: auto;
      height: auto;
      max-height: 48px;
      object-fit: contain;
    }

    .checkout-preview-brand {
      font-size: 1.05rem;
      font-weight: 700;
    }

    .checkout-preview-grid {
      display: grid;
      grid-template-columns: 1.4fr 1fr;
      gap: 16px;
      padding: 18px 20px;
    }

    @container (max-width: 420px) {
      .checkout-preview-grid {
        grid-template-columns: 1fr;
      }
    }

    @media (max-width: 640px) {
      .checkout-preview-grid {
        grid-template-columns: 1fr;
      }
    }

    .checkout-preview-main {
      display: flex;
      flex-direction: column;
      gap: 10px;
    }

    .checkout-preview-heading {
      margin: 0;
      font-size: 0.95rem;
      font-weight: 600;
    }

    .checkout-preview-input {
      padding: 8px 10px;
      border: 1px solid;
      border-radius: 4px;
      font-size: 0.82rem;
      opacity: 0.85;
    }

    .checkout-preview-error {
      font-size: 0.78rem;
      font-weight: 500;
    }

    .checkout-preview-terms {
      display: flex;
      align-items: center;
      gap: 8px;
      font-size: 0.78rem;
    }

    .checkout-preview-checkbox {
      width: 14px;
      height: 14px;
      border: 2px solid;
      border-radius: 3px;
      flex-shrink: 0;
    }

    .checkout-preview-actions {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: 10px 14px;
      margin-top: 4px;
    }

    .checkout-preview-cta {
      display: inline-block;
      padding: 8px 18px;
      border-radius: 4px;
      color: #ffffff;
      font-size: 0.82rem;
      font-weight: 600;
      white-space: nowrap;
    }

    .checkout-preview-link {
      font-size: 0.82rem;
      font-weight: 600;
      text-decoration: underline;
      white-space: nowrap;
    }

    .checkout-preview-summary {
      padding: 14px;
      border: 1px solid;
      border-radius: 6px;
      display: flex;
      flex-direction: column;
      gap: 8px;
      font-size: 0.82rem;
      align-self: start;
    }

    .checkout-preview-summary-line {
      display: flex;
      justify-content: space-between;
      gap: 8px;
    }

    .checkout-preview-summary-total {
      padding-top: 8px;
      border-top: 1px solid currentColor;
      font-weight: 700;
    }

    .unsaved-banner {
      position: sticky;
      top: 0;
      z-index: 20;
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      padding: var(--uui-size-space-2) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border-emphasis);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      box-shadow: var(--uui-shadow-depth-2, 0 2px 6px rgba(0, 0, 0, 0.08));
      color: var(--uui-color-text);
      font-size: var(--uui-type-small-size);
    }

    .unsaved-banner--error {
      border-inline-start-color: var(--uui-color-danger-standalone);
    }

    .unsaved-banner-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex: 1;
      min-width: 200px;
    }

    .unsaved-banner--error .unsaved-banner-message uui-icon {
      color: var(--uui-color-danger-standalone);
    }

    .unsaved-banner-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .store-mode-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .store-mode-info {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      flex: 1;
      min-width: 240px;
    }

    .store-mode-title {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .store-mode-description {
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    umb-property-layout uui-select {
      width: 100%;
    }

    .locked-field-value {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      min-height: var(--uui-size-11, 33px);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      font-size: var(--uui-type-default-size);
      box-sizing: border-box;
    }

    .locked-field-value uui-icon {
      color: var(--uui-color-text-alt);
      flex-shrink: 0;
    }

    .locked-field-value uui-tag {
      margin-inline-start: auto;
    }

    .box-hint {
      margin-bottom: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .box-hint a {
      color: var(--uui-color-interactive);
      font-weight: 600;
    }

    .double-optin-notice {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      border: 1px solid var(--uui-color-border);
      margin-top: var(--uui-size-space-2);
    }

    .double-optin-notice-line {
      margin: 0;
    }

    .double-optin-warning {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
    }

    .double-optin-warning uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
      margin-top: 2px;
    }

    .smtp-status-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .smtp-status-message {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .email-theme-preview {
      padding: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      max-width: 520px;
    }

    .preview-header {
      padding: 16px;
      color: #ffffff;
      font-size: 1.125rem;
      font-weight: 700;
      text-align: center;
      border-radius: 4px 4px 0 0;
    }

    .preview-header-logo-wrap {
      display: flex;
      justify-content: center;
      align-items: center;
    }

    .preview-header-logo {
      display: block;
      width: auto;
      height: auto;
      max-height: 60px;
      object-fit: contain;
    }

    .field-error {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    .preview-body {
      padding: 20px;
      font-size: 0.875rem;
      line-height: 1.5;
    }

    .preview-button {
      display: inline-block;
      padding: 8px 18px;
      border-radius: 4px;
      color: #ffffff;
      font-weight: 600;
      font-size: 0.875rem;
    }

    .preview-footer {
      padding: 12px 16px;
      text-align: center;
      font-size: 0.75rem;
    }

    .preview-footer-copy {
      margin-top: 6px;
      white-space: pre-wrap;
    }

    .preview-social-links {
      display: flex;
      justify-content: center;
      flex-wrap: wrap;
      gap: 10px;
      margin-top: 8px;
      font-weight: 600;
    }

    .social-links-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .social-link-row {
      display: grid;
      grid-template-columns: 140px 1fr 1.6fr auto;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    @media (max-width: 767px) {
      .social-link-row {
        grid-template-columns: 1fr;
      }
    }

    .vat-preview-box {
      margin-top: var(--uui-size-space-4);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .vat-preview-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
    }

    .vat-preview-inputs {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
    }

    .vat-preview-inputs label {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: var(--uui-type-small-size);
    }

    .vat-preview-inputs uui-input {
      width: 90px;
    }

    .vat-preview-results {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-4);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .checkout-preview-policy-link {
      text-decoration: underline;
      font-weight: 500;
    }
  `;
}

export default MerchelloStoreConfigurationTabsElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-store-configuration-tabs": MerchelloStoreConfigurationTabsElement;
  }
}
