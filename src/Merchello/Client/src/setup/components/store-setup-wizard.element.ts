import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import { applyStoreSettings, requestMerchelloTreeReload } from "@api/store-settings.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { getStoreSettingsMcpHref } from "@shared/utils/navigation.js";
import { getRegionalStorePreset } from "@setup/utils/regional-presets.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  CompleteStoreSetupDto,
  CompleteStoreSetupResultDto,
  CurrencyDto,
  SetupShippingOptionDto,
  ShippingRegionMode,
  StoreModeValue,
  StoreSetupStatusDto,
} from "@setup/types/setup.types.js";

type WizardStep = 1 | 2 | 3 | 4 | 5;

const WIZARD_STEPS: readonly WizardStep[] = [1, 2, 3, 4, 5];

const POPULAR_CURRENCY_CODES = ["GBP", "USD", "EUR", "CAD", "AUD", "NZD", "DKK", "SEK", "NOK", "CHF"];

@customElement("merchello-store-setup-wizard")
export class MerchelloStoreSetupWizardElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  setupStatus: StoreSetupStatusDto | null = null;

  @property({ type: Boolean })
  allowCancel = false;

  @state() private _step: WizardStep = 1;
  @state() private _isLoadingLookups = true;
  @state() private _isSubmitting = false;
  @state() private _isSkipping = false;
  @state() private _errorMessage: string | null = null;
  @state() private _countries: CountryDto[] = [];
  @state() private _currencies: CurrencyDto[] = [];
  @state() private _countrySearch = "";

  // Form state
  @state() private _storeMode: StoreModeValue = "simple";
  @state() private _storeName = "";
  @state() private _storeEmail = "";
  @state() private _storePhone = "";
  @state() private _storeAddress = "";
  @state() private _countryCode = "US";
  @state() private _currencyCode = "USD";
  @state() private _displayPricesIncTax = false;

  @state() private _configureTax = true;
  @state() private _taxGroupName = "Standard Sales Tax";
  @state() private _taxRate = 0;
  @state() private _isShippingTaxable = false;
  @state() private _taxHint = "";

  @state() private _warehouseName = "";
  @state() private _warehouseCode = "MAIN";
  @state() private _supplierName = "";
  @state() private _shipFromAddressOne = "";
  @state() private _shipFromTownCity = "";
  @state() private _shipFromRegionCode = "";
  @state() private _shipFromPostalCode = "";
  @state() private _shippingRegionMode: ShippingRegionMode = "domestic";
  @state() private _shippingCountryCodes: string[] = [];
  @state() private _shippingOptions: SetupShippingOptionDto[] = [
    { name: "Standard Shipping", cost: 4.99, daysFrom: 3, daysTo: 5, isNextDay: false },
  ];

  @state() private _installSampleData = false;
  @state() private _installStarterKit = false;
  @state() private _completedResult: CompleteStoreSetupResultDto | null = null;

  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #initializedFromStatus = false;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._hydrateFromStatus();
    void this._loadLookups();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("setupStatus") && this.setupStatus && !this.#initializedFromStatus) {
      this._hydrateFromStatus();
    }
  }

  private _inferCountryFromCurrency(currencyCode: string | null | undefined): string {
    switch ((currencyCode ?? "").trim().toUpperCase()) {
      case "GBP":
        return "GB";
      case "CAD":
        return "CA";
      case "AUD":
        return "AU";
      case "NZD":
        return "NZ";
      case "CHF":
        return "CH";
      case "JPY":
        return "JP";
      case "DKK":
        return "DK";
      case "SEK":
        return "SE";
      case "NOK":
        return "NO";
      default:
        return "US";
    }
  }

  private _hydrateFromStatus(): void {
    if (!this.setupStatus) return;
    this.#initializedFromStatus = true;

    const status = this.setupStatus;
    this._storeMode = status.warehouseCount > 1 ? "advanced" : (status.storeMode ?? "simple");
    this._storeName =
      status.storeName && status.storeName.trim().toLowerCase() !== "acme store"
        ? status.storeName
        : "";
    this._storeEmail = status.storeEmail ?? "";
    this._storePhone = status.storePhone ?? "";
    this._storeAddress =
      status.storeAddress && !status.storeAddress.includes("123 Commerce Street")
        ? status.storeAddress
        : "";

    const initialCountry = status.defaultShippingCountry
      ? status.defaultShippingCountry.trim().toUpperCase()
      : this._inferCountryFromCurrency(status.storeCurrencyCode);
    this._countryCode = initialCountry;

    const preset = getRegionalStorePreset(initialCountry);
    this._currencyCode = status.isCurrencyLocked || status.setupCompleted
      ? status.storeCurrencyCode || preset.currencyCode
      : status.defaultShippingCountry
        ? status.storeCurrencyCode || preset.currencyCode
        : preset.currencyCode;
    this._displayPricesIncTax = status.setupCompleted
      ? status.displayPricesIncTax
      : preset.displayPricesIncTax;
    this._taxGroupName = preset.taxGroupName;
    this._taxRate = preset.taxRate;
    this._isShippingTaxable = status.isShippingTaxable ?? preset.isShippingTaxable;
    this._taxHint = preset.taxHint;
    this._shippingCountryCodes = [initialCountry];
    this._shippingOptions = [
      {
        name: this._getDefaultStandardShippingName(),
        cost: preset.standardShippingCost,
        daysFrom: 3,
        daysTo: 5,
        isNextDay: false,
      },
    ];

    const starterKit = status.starterKit;
    if (
      !status.setupCompleted &&
      starterKit &&
      !starterKit.isInstalled &&
      starterKit.canInstallAutomatically
    ) {
      this._installStarterKit = true;
      if (starterKit.recommendsSampleData && status.seedDataEnabled && !status.seedDataInstalled) {
        this._installSampleData = true;
      }
    } else {
      this._installStarterKit = false;
    }
  }

  private _handleStarterKitToggle(checked: boolean): void {
    this._installStarterKit = checked;
    const starterKit = this.setupStatus?.starterKit;
    if (
      checked &&
      starterKit?.recommendsSampleData &&
      this.setupStatus?.seedDataEnabled === true &&
      this.setupStatus?.seedDataInstalled === false
    ) {
      this._installSampleData = true;
    }
  }

  private _finishCompletedWizard(): void {
    const result = this._completedResult;
    if (!result) return;
    this.dispatchEvent(
      new CustomEvent<CompleteStoreSetupResultDto>("setup-completed", {
        detail: result,
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _getDefaultStandardShippingName(): string {
    return localizeTerm(this, "merchelloSetup_standardShippingName", "Standard Shipping");
  }

  private _getStepTitle(step: WizardStep): string {
    switch (step) {
      case 1:
        return localizeTerm(this, "merchelloSetup_stepStoreMode", "Store Mode");
      case 2:
        return localizeTerm(this, "merchelloSetup_stepStoreRegion", "Store & Region");
      case 3:
        return localizeTerm(this, "merchelloCommon_tax", "Tax");
      case 4:
        return localizeTerm(this, "merchelloCommon_shipping", "Shipping");
      case 5:
        return localizeTerm(this, "merchelloSetup_stepReviewLaunch", "Review & Launch");
    }
  }

  private async _loadLookups(): Promise<void> {
    this._isLoadingLookups = true;

    const [countriesResult, currenciesResult] = await Promise.all([
      MerchelloApi.getCountries(),
      MerchelloApi.getCurrencies(),
    ]);

    if (!this.#isConnected) return;

    if (countriesResult.data) {
      this._countries = countriesResult.data;
    }

    if (currenciesResult.data) {
      this._currencies = currenciesResult.data;
    }

    this._isLoadingLookups = false;
  }

  private _getCurrencySymbol(): string {
    const matched = this._currencies.find(
      (c) => c.code.toUpperCase() === this._currencyCode.toUpperCase(),
    );
    return matched?.symbol ?? this.setupStatus?.currencySymbol ?? "$";
  }

  private _getCountryName(code: string): string {
    return this._countries.find((c) => c.code.toUpperCase() === code.toUpperCase())?.name ?? code;
  }

  private _handleCountryChange(countryCode: string): void {
    const normalized = countryCode.trim().toUpperCase();
    this._countryCode = normalized;

    const preset = getRegionalStorePreset(normalized);
    if (!this.setupStatus?.isCurrencyLocked) {
      this._currencyCode = preset.currencyCode;
    }

    this._displayPricesIncTax = preset.displayPricesIncTax;
    this._taxGroupName = preset.taxGroupName;
    this._taxRate = preset.taxRate;
    this._isShippingTaxable = preset.isShippingTaxable;
    this._taxHint = preset.taxHint;

    if (this._shippingCountryCodes.length <= 1) {
      this._shippingCountryCodes = [normalized];
    }

    const defaultStandardName = this._getDefaultStandardShippingName();
    if (
      this._shippingOptions.length === 1 &&
      (this._shippingOptions[0].name === "Standard Shipping" ||
        this._shippingOptions[0].name === defaultStandardName)
    ) {
      this._shippingOptions = [
        {
          ...this._shippingOptions[0],
          cost: preset.standardShippingCost,
        },
      ];
    }
  }

  private _getSortedCurrencies(): CurrencyDto[] {
    const popularSet = new Set(POPULAR_CURRENCY_CODES);
    const popular = POPULAR_CURRENCY_CODES
      .map((code) => this._currencies.find((c) => c.code === code))
      .filter((c): c is CurrencyDto => Boolean(c));
    const rest = this._currencies.filter((c) => !popularSet.has(c.code));
    return [...popular, ...rest];
  }

  private _validateCurrentStep(): boolean {
    this._errorMessage = null;

    if (this._step === 1) {
      if (this._storeMode === "simple" && (this.setupStatus?.warehouseCount ?? 0) > 1) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorMultipleWarehouses",
          "This store already has %0% warehouses configured. Choose Multi-Warehouse / Enterprise mode or consolidate warehouses first.",
          this.setupStatus?.warehouseCount ?? 0,
        );
        return false;
      }
      return true;
    }

    if (this._step === 2) {
      if (!this._storeName.trim()) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorStoreNameRequired",
          "Please enter a store name to continue.",
        );
        return false;
      }
      if (!this._countryCode || this._countryCode.length !== 2) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorCountryRequired",
          "Please select your store country.",
        );
        return false;
      }
      if (!this._currencyCode || this._currencyCode.length !== 3) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorCurrencyRequired",
          "Please select your store currency.",
        );
        return false;
      }
      return true;
    }

    if (this._step === 3 && this._configureTax) {
      if (!this._taxGroupName.trim()) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorTaxGroupNameRequired",
          "Please enter a name for your default tax group.",
        );
        return false;
      }
      if (!Number.isFinite(this._taxRate) || this._taxRate < 0 || this._taxRate > 100) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorTaxRateRange",
          "Tax rate must be between 0 and 100%.",
        );
        return false;
      }
      return true;
    }

    if (this._step === 4) {
      if (this._shippingRegionMode === "custom" && this._shippingCountryCodes.length === 0) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSetup_errorShippingCountryRequired",
          "Select at least one country or choose Domestic / Worldwide shipping.",
        );
        return false;
      }
      if ((this.setupStatus?.warehouseCount ?? 0) === 0 && this._shippingOptions.length > 0) {
        const invalid = this._shippingOptions.find(
          (opt) => !opt.name.trim() || !Number.isFinite(opt.cost) || opt.cost < 0,
        );
        if (invalid) {
          this._errorMessage = localizeTerm(
            this,
            "merchelloSetup_errorShippingRateInvalid",
            "Each shipping rate needs a name and a non-negative cost.",
          );
          return false;
        }
      }
      return true;
    }

    return true;
  }

  private _scrollStepToTop(): void {
    void this.updateComplete.then(() => {
      const bodyLayout = this.shadowRoot?.querySelector("umb-body-layout");
      const scrollContainer = bodyLayout?.shadowRoot?.querySelector("#main") as HTMLElement | null | undefined;
      if (scrollContainer && typeof scrollContainer.scrollTo === "function") {
        scrollContainer.scrollTo({ top: 0, behavior: "auto" });
        return;
      }
      const header = this.shadowRoot?.querySelector(".wizard-header");
      if (header && typeof header.scrollIntoView === "function") {
        header.scrollIntoView({ block: "start", behavior: "auto" });
      }
    });
  }

  private _goNext(): void {
    if (!this._validateCurrentStep()) return;
    if (this._step < 5) {
      this._step = (this._step + 1) as WizardStep;
      this._scrollStepToTop();
    }
  }

  private _goBack(): void {
    this._errorMessage = null;
    if (this._step > 1) {
      this._step = (this._step - 1) as WizardStep;
      this._scrollStepToTop();
    }
  }

  private _goToStep(target: WizardStep): void {
    if (target === this._step || this._isSubmitting) return;
    if (target < this._step) {
      this._errorMessage = null;
      this._step = target;
      this._scrollStepToTop();
      return;
    }
    if (this._validateCurrentStep()) {
      this._step = target;
      this._scrollStepToTop();
    }
  }

  private _addShippingOption(preset?: Partial<SetupShippingOptionDto>): void {
    this._shippingOptions = [
      ...this._shippingOptions,
      {
        name:
          preset?.name ??
          localizeTerm(this, "merchelloSetup_expressShippingName", "Express Shipping"),
        cost: preset?.cost ?? getRegionalStorePreset(this._countryCode).expressShippingCost,
        daysFrom: preset?.daysFrom ?? 1,
        daysTo: preset?.daysTo ?? 2,
        isNextDay: preset?.isNextDay ?? false,
      },
    ];
  }

  private _updateShippingOption(index: number, patch: Partial<SetupShippingOptionDto>): void {
    this._shippingOptions = this._shippingOptions.map((opt, i) =>
      i === index ? { ...opt, ...patch } : opt,
    );
  }

  private _removeShippingOption(index: number): void {
    this._shippingOptions = this._shippingOptions.filter((_, i) => i !== index);
  }

  private _toggleCustomCountry(code: string, checked: boolean): void {
    const normalized = code.toUpperCase();
    if (checked) {
      if (!this._shippingCountryCodes.includes(normalized)) {
        this._shippingCountryCodes = [...this._shippingCountryCodes, normalized];
      }
    } else {
      this._shippingCountryCodes = this._shippingCountryCodes.filter((c) => c !== normalized);
    }
  }

  private async _handleSkip(): Promise<void> {
    if (this._isSkipping || this._isSubmitting) return;

    if (this.allowCancel) {
      this.dispatchEvent(new CustomEvent("setup-cancelled", { bubbles: true, composed: true }));
      return;
    }

    this._isSkipping = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.skipSetup();
    if (!this.#isConnected) return;
    this._isSkipping = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(this, "merchelloSetup_errorSkipFailed", "Could not skip setup right now.");
      return;
    }

    applyStoreSettings(data);
    requestMerchelloTreeReload(this);
    this.dispatchEvent(new CustomEvent("setup-skipped", { bubbles: true, composed: true }));
  }

  private async _handleComplete(): Promise<void> {
    if (this._isSubmitting || !this._validateCurrentStep()) return;

    this._isSubmitting = true;
    this._errorMessage = null;

    const payload: CompleteStoreSetupDto = {
      storeMode: this._storeMode,
      storeName: this._storeName.trim(),
      storeEmail: this._storeEmail.trim() || null,
      storePhone: this._storePhone.trim() || null,
      storeWebsiteUrl: null,
      storeAddress: this._storeAddress.trim() || null,
      storeCurrencyCode: this._currencyCode,
      defaultShippingCountry: this._countryCode,
      displayPricesIncTax: this._displayPricesIncTax,
      configureTax: this._configureTax,
      taxGroupName:
        this._taxGroupName.trim() ||
        localizeTerm(this, "merchelloSetup_standardTaxName", "Standard Tax"),
      taxRate: this._taxRate,
      isShippingTaxable: this._isShippingTaxable,
      warehouseName: this._warehouseName.trim() || null,
      warehouseCode: this._warehouseCode.trim() || null,
      supplierName: this._storeMode === "advanced" ? this._supplierName.trim() || null : null,
      shipFromAddressOne: this._shipFromAddressOne.trim() || null,
      shipFromTownCity: this._shipFromTownCity.trim() || null,
      shipFromRegionCode: this._shipFromRegionCode.trim() || null,
      shipFromPostalCode: this._shipFromPostalCode.trim() || null,
      shipFromCountryCode: this._countryCode,
      shippingRegionMode: this._shippingRegionMode,
      shippingCountryCodes: this._shippingCountryCodes,
      shippingOptions: this._shippingOptions,
      installSampleData: this._installSampleData,
      installStarterKit: this._installStarterKit,
    };

    const { data, error } = await MerchelloApi.completeSetup(payload);
    if (!this.#isConnected) return;
    this._isSubmitting = false;

    if (error || !data || !data.success) {
      this._errorMessage =
        error?.message ??
        data?.message ??
        localizeTerm(
          this,
          "merchelloSetup_errorSetupFailed",
          "Store setup failed. Please check your details and try again.",
        );
      return;
    }

    applyStoreSettings(data.settings);
    requestMerchelloTreeReload(this);

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSetup_readyHeadline", "Merchello is ready"),
        message: data.message,
      },
    });

    if (data.sampleDataWarning) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSetup_sampleDataNoteHeadline", "Sample data note"),
          message: data.sampleDataWarning,
        },
      });
    }

    if (data.starterKitWarning) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSetup_starterKitNoteHeadline", "Starter storefront note"),
          message: data.starterKitWarning,
        },
      });
    }

    if (data.starterKitInstalled && data.storefrontUrl) {
      this._completedResult = data;
      return;
    }

    this.dispatchEvent(
      new CustomEvent<CompleteStoreSetupResultDto>("setup-completed", {
        detail: data,
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _renderStepper() {
    return html`
      <nav
        class="stepper"
        aria-label=${localizeTerm(this, "merchelloSetup_setupStepsAria", "Setup steps")}
      >
        ${WIZARD_STEPS.map((step) => {
          const isCurrent = this._step === step;
          const isDone = this._step > step;
          return html`
            <button
              type="button"
              class="step-item ${isCurrent ? "current" : ""} ${isDone ? "done" : ""}"
              ?disabled=${this._isSubmitting || step > this._step + 1}
              aria-current=${isCurrent ? "step" : "false"}
              @click=${() => this._goToStep(step)}>
              <span class="step-badge">
                ${isDone ? html`<uui-icon name="icon-check"></uui-icon>` : step}
              </span>
              <span class="step-title">${this._getStepTitle(step)}</span>
            </button>
          `;
        })}
      </nav>
    `;
  }

  private _getPhonePlaceholder(): string {
    switch (this._countryCode.toUpperCase()) {
      case "GB":
        return "+44 20 7946 0958";
      case "US":
      case "CA":
        return "+1 (555) 014-8920";
      case "AU":
        return "+61 2 9000 0123";
      default:
        return "+1 555 010 1234";
    }
  }

  private _getAddressPlaceholder(): string {
    switch (this._countryCode.toUpperCase()) {
      case "GB":
        return "12 High Street\nLondon, SW1A 1AA\nUnited Kingdom";
      case "US":
        return "100 Main Street\nAustin, TX 78701\nUnited States";
      case "CA":
        return "100 King Street West\nToronto, ON M5X 1A9\nCanada";
      case "AU":
        return "100 George Street\nSydney, NSW 2000\nAustralia";
      default:
        return localizeTerm(
          this,
          "merchelloSetup_addressPlaceholderDefault",
          "Street address\nTown / City, Postcode\nCountry",
        );
    }
  }

  private _renderStep1StoreMode() {
    const multiWarehouseLocked = (this.setupStatus?.warehouseCount ?? 0) > 1;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSetup_step1Headline", "Choose How Your Store Operates")}>
        <p class="step-intro">
          ${localizeTerm(
            this,
            "merchelloSetup_step1Intro",
            "Start simple and focus on selling. You can switch to Multi-Warehouse / Enterprise mode at any time without migrating data.",
          )}
        </p>

        <div
          class="mode-grid"
          role="radiogroup"
          aria-label=${localizeTerm(this, "merchelloSetup_storeModeAria", "Store mode")}
        >
          <div
            class="mode-card ${this._storeMode === "simple" ? "selected" : ""} ${multiWarehouseLocked ? "disabled" : ""}"
            role="radio"
            aria-checked=${this._storeMode === "simple" ? "true" : "false"}
            aria-disabled=${multiWarehouseLocked ? "true" : "false"}
            tabindex=${multiWarehouseLocked ? -1 : 0}
            @click=${() => {
              if (!multiWarehouseLocked) this._storeMode = "simple";
            }}
            @keydown=${(e: KeyboardEvent) => {
              if (!multiWarehouseLocked && (e.key === "Enter" || e.key === " ")) {
                e.preventDefault();
                this._storeMode = "simple";
              }
            }}>
            <div class="mode-card-header">
              <div class="mode-title-row">
                <umb-icon name="icon-store"></umb-icon>
                <strong>${localizeTerm(this, "merchelloSetup_simpleStoreTitle", "Simple Store")}</strong>
                <uui-tag color="positive" look="primary">${localizeTerm(this, "merchelloSetup_recommended", "Recommended")}</uui-tag>
              </div>
              <span class="radio-indicator ${this._storeMode === "simple" ? "checked" : ""}"></span>
            </div>
            <p class="mode-description">
              ${localizeTerm(
                this,
                "merchelloSetup_simpleStoreDescription",
                "Ideal for most Umbraco stores. Ship everything from a single location with a clean, Shopify-like backoffice experience.",
              )}
            </p>
            <ul class="mode-features">
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_simpleFeature1", "One managed shipping location behind the scenes")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_simpleFeature2", "Simple product & variant stock tracking")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_simpleFeature3", "Clean Shipping section for destinations & rates")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_simpleFeature4", "Full split-shipment support (send multiple parcels per order)")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_simpleFeature5", "Upgrade to Multi-Warehouse anytime in Settings")}</span></li>
            </ul>
            ${multiWarehouseLocked
              ? html`<p class="mode-lock-note">${localizeTerm(this, "merchelloSetup_simpleModeLockedNote", "Unavailable while multiple warehouses exist.")}</p>`
              : nothing}
          </div>

          <div
            class="mode-card ${this._storeMode === "advanced" ? "selected" : ""}"
            role="radio"
            aria-checked=${this._storeMode === "advanced" ? "true" : "false"}
            tabindex="0"
            @click=${() => (this._storeMode = "advanced")}
            @keydown=${(e: KeyboardEvent) => {
              if (e.key === "Enter" || e.key === " ") {
                e.preventDefault();
                this._storeMode = "advanced";
              }
            }}>
            <div class="mode-card-header">
              <div class="mode-title-row">
                <umb-icon name="icon-truck"></umb-icon>
                <strong>${localizeTerm(this, "merchelloSetup_enterpriseStoreTitle", "Multi-Warehouse / Enterprise")}</strong>
              </div>
              <span class="radio-indicator ${this._storeMode === "advanced" ? "checked" : ""}"></span>
            </div>
            <p class="mode-description">
              ${localizeTerm(
                this,
                "merchelloSetup_enterpriseStoreDescription",
                "Built for multi-region distribution, drop-shipping suppliers, and third-party fulfilment (3PL) integrations.",
              )}
            </p>
            <ul class="mode-features">
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_enterpriseFeature1", "Multiple warehouses with priority & regional routing")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_enterpriseFeature2", "Per-warehouse inventory allocation & stock splitting")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_enterpriseFeature3", "Suppliers & Supplier Direct release workflows")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_enterpriseFeature4", "3PL Fulfilment Providers (ShipBob, custom 3PLs)")}</span></li>
              <li><uui-icon name="icon-check"></uui-icon><span>${localizeTerm(this, "merchelloSetup_enterpriseFeature5", "All Merchello enterprise capabilities enabled")}</span></li>
            </ul>
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderStep2StoreBasics() {
    const isCurrencyLocked = this.setupStatus?.isCurrencyLocked === true;
    const countryOptions = [
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code.toUpperCase() === this._countryCode.toUpperCase(),
      })),
    ];

    const currencyOptions = this._getSortedCurrencies().map((c) => ({
      name: `${c.code} (${c.symbol}) — ${c.name}`,
      value: c.code,
      selected: c.code.toUpperCase() === this._currencyCode.toUpperCase(),
    }));

    const storeNameLabel = localizeTerm(this, "merchelloSetup_storeNameLabel", "Store Name");
    const storeCountryLabel = localizeTerm(this, "merchelloSetup_storeCountryLabel", "Store Country");
    const baseCurrencyLabel = localizeTerm(this, "merchelloSetup_baseCurrencyLabel", "Base Currency");
    const storeEmailLabel = localizeTerm(this, "merchelloSetup_storeEmailLabel", "Store Email");
    const phoneLabel = localizeTerm(this, "merchelloCommon_phone", "Phone");
    const storeAddressLabel = localizeTerm(this, "merchelloSetup_storeAddressLabel", "Store Address");

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSetup_step2Headline", "Store Identity & Region")}>
        <p class="step-intro">
          ${localizeTerm(
            this,
            "merchelloSetup_step2Intro",
            "Tell us about your store. Selecting your country automatically pre-fills sensible currency, tax, and shipping defaults.",
          )}
        </p>

        <umb-property-layout
          label=${storeNameLabel}
          description=${localizeTerm(
            this,
            "merchelloSetup_storeNameDescription",
            "Shown in checkout, emails, and customer statements.",
          )}
          mandatory>
          <div slot="editor">
            <uui-input
              label=${storeNameLabel}
              placeholder=${localizeTerm(this, "merchelloSetup_storeNamePlaceholder", "e.g., Northwind Goods")}
              .value=${this._storeName}
              @input=${(e: Event) => (this._storeName = (e.target as HTMLInputElement).value)}
              required>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${storeCountryLabel}
          description=${localizeTerm(
            this,
            "merchelloSetup_storeCountryDescription",
            "Your primary store country and default shipping region.",
          )}
          mandatory>
          <div slot="editor">
            <uui-select
              label=${storeCountryLabel}
              .options=${countryOptions}
              @change=${(e: Event) => this._handleCountryChange((e.target as HTMLSelectElement).value)}>
            </uui-select>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${baseCurrencyLabel}
          description=${isCurrencyLocked
            ? localizeTerm(
                this,
                "merchelloSetup_baseCurrencyLockedDescription",
                "Currency is locked because orders already exist in this store.",
              )
            : localizeTerm(
                this,
                "merchelloSetup_baseCurrencyDescription",
                "All product prices and reporting are stored in this currency. Customers can still browse in display currencies if exchange rates are enabled.",
              )}
          mandatory>
          <div slot="editor">
            <uui-select
              label=${baseCurrencyLabel}
              ?disabled=${isCurrencyLocked}
              .options=${currencyOptions}
              @change=${(e: Event) => (this._currencyCode = (e.target as HTMLSelectElement).value)}>
            </uui-select>
            ${isCurrencyLocked
              ? html`<p class="field-hint"><uui-icon name="icon-lock"></uui-icon> ${localizeTerm(this, "merchelloSetup_currencyLockHint", "Locked after first order to preserve accounting integrity.")}</p>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${storeEmailLabel}
          description=${localizeTerm(
            this,
            "merchelloSetup_storeEmailDescription",
            "Used for customer support links and email defaults.",
          )}>
          <div slot="editor">
            <uui-input
              label=${storeEmailLabel}
              type="email"
              placeholder="orders@example.com"
              .value=${this._storeEmail}
              @input=${(e: Event) => (this._storeEmail = (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${phoneLabel}
          description=${localizeTerm(
            this,
            "merchelloSetup_storePhoneDescription",
            "Optional contact number displayed in checkout and email footers.",
          )}>
          <div slot="editor">
            <uui-input
              label=${phoneLabel}
              placeholder=${this._getPhonePlaceholder()}
              .value=${this._storePhone}
              @input=${(e: Event) => (this._storePhone = (e.target as HTMLInputElement).value)}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${storeAddressLabel}
          description=${localizeTerm(
            this,
            "merchelloSetup_storeAddressDescription",
            "Shown on invoices and customer emails.",
          )}>
          <div slot="editor">
            <uui-textarea
              label=${storeAddressLabel}
              rows="3"
              placeholder=${this._getAddressPlaceholder()}
              .value=${this._storeAddress}
              @input=${(e: Event) => (this._storeAddress = (e.target as HTMLTextAreaElement).value)}>
            </uui-textarea>
          </div>
        </umb-property-layout>
      </uui-box>
    `;
  }

  private _renderStep3Tax() {
    const existingTaxGroups = this.setupStatus?.taxGroupCount ?? 0;
    const createStarterLabel = localizeTerm(
      this,
      "merchelloSetup_createStarterTaxGroupLabel",
      "Create Starter Tax Group",
    );
    const taxGroupNameLabel = localizeTerm(this, "merchelloSetup_taxGroupNameLabel", "Tax Group Name");
    const defaultTaxRateLabel = localizeTerm(
      this,
      "merchelloSetup_defaultTaxRateLabel",
      "Default Tax Rate (%)",
    );
    const displayIncTaxLabel = localizeTerm(
      this,
      "merchelloSetup_displayPricesIncTaxLabel",
      "Display Prices Including Tax",
    );
    const taxShippingLabel = localizeTerm(
      this,
      "merchelloSetup_taxShippingCostsLabel",
      "Tax Shipping Costs",
    );

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSetup_step3Headline", "Tax Configuration")}>
        <div class="info-callout">
          <uui-icon name="icon-info"></uui-icon>
          <div>
            <strong>${localizeTerm(this, "merchelloSetup_countryDefaultsApplied", "%0% defaults applied", this._getCountryName(this._countryCode))}</strong>
            <p>${this._taxHint}</p>
          </div>
        </div>

        ${existingTaxGroups > 0
          ? html`
              <p class="field-hint">
                ${existingTaxGroups === 1
                  ? localizeTerm(
                      this,
                      "merchelloSetup_existingTaxGroupsSingular",
                      "%0% tax group already exists. Existing groups will be kept untouched and only tax display preferences below will be updated.",
                      existingTaxGroups,
                    )
                  : localizeTerm(
                      this,
                      "merchelloSetup_existingTaxGroupsPlural",
                      "%0% tax groups already exist. Existing groups will be kept untouched and only tax display preferences below will be updated.",
                      existingTaxGroups,
                    )}
              </p>
            `
          : html`
              <umb-property-layout
                label=${createStarterLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSetup_createStarterTaxGroupDescription",
                  "Activates built-in Manual Tax Rates and creates a default tax group so you can add products immediately.",
                )}>
                <div slot="editor">
                  <uui-toggle
                    label=${createStarterLabel}
                    .checked=${this._configureTax}
                    @change=${(e: Event) => (this._configureTax = (e.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>${createStarterLabel}</uui-visually-hidden>
                  </uui-toggle>
                </div>
              </umb-property-layout>

              ${this._configureTax
                ? html`
                    <umb-property-layout
                      label=${taxGroupNameLabel}
                      description=${localizeTerm(
                        this,
                        "merchelloSetup_taxGroupNameDescription",
                        "e.g., UK VAT, GST, Standard Sales Tax, or Tax Exempt.",
                      )}
                      mandatory>
                      <div slot="editor">
                        <uui-input
                          label=${taxGroupNameLabel}
                          .value=${this._taxGroupName}
                          @input=${(e: Event) => (this._taxGroupName = (e.target as HTMLInputElement).value)}>
                        </uui-input>
                      </div>
                    </umb-property-layout>

                    <umb-property-layout
                      label=${defaultTaxRateLabel}
                      description=${localizeTerm(
                        this,
                        "merchelloSetup_defaultTaxRateDescription",
                        "Set 0% if tax varies by state/region or your store is not tax-registered.",
                      )}>
                      <div slot="editor">
                        <uui-input
                          label=${defaultTaxRateLabel}
                          type="number"
                          min="0"
                          max="100"
                          step="0.0001"
                          .value=${String(this._taxRate)}
                          @input=${(e: Event) => {
                            const val = parseFloat((e.target as HTMLInputElement).value);
                            this._taxRate = Number.isFinite(val) ? val : 0;
                          }}>
                        </uui-input>
                      </div>
                    </umb-property-layout>
                  `
                : nothing}
            `}

        <umb-property-layout
          label=${displayIncTaxLabel}
          description=${localizeTerm(
            this,
            "merchelloSetup_displayPricesIncTaxDescription",
            "Show storefront prices inclusive of tax (common for UK/EU VAT and AU/NZ GST). Product prices remain stored net in the database.",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${displayIncTaxLabel}
              .checked=${this._displayPricesIncTax}
              @change=${(e: Event) => (this._displayPricesIncTax = (e.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>${displayIncTaxLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        ${existingTaxGroups > 0 || this._configureTax
          ? html`
              <umb-property-layout
                label=${taxShippingLabel}
                description=${localizeTerm(
                  this,
                  "merchelloSetup_taxShippingCostsDescription",
                  "Apply proportional tax to shipping charges when using Manual Tax Rates.",
                )}>
                <div slot="editor">
                  <uui-toggle
                    label=${taxShippingLabel}
                    .checked=${this._isShippingTaxable}
                    @change=${(e: Event) => (this._isShippingTaxable = (e.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>${taxShippingLabel}</uui-visually-hidden>
                  </uui-toggle>
                </div>
              </umb-property-layout>
            `
          : nothing}
      </uui-box>
    `;
  }

  private _renderStep4Shipping() {
    const hasExistingWarehouses = (this.setupStatus?.warehouseCount ?? 0) > 0;
    const isSimple = this._storeMode === "simple";
    const countryName = this._getCountryName(this._countryCode);
    const currencySymbol = this._getCurrencySymbol();

    if (hasExistingWarehouses) {
      return html`
        <uui-box
          headline=${isSimple
            ? localizeTerm(this, "merchelloSetup_shippingAndDeliveryHeadline", "Shipping & Delivery")
            : localizeTerm(this, "merchelloSetup_warehouseAndShippingHeadline", "Warehouse & Shipping")}
        >
          <div class="info-callout">
            <uui-icon name="icon-check"></uui-icon>
            <div>
              <strong>
                ${isSimple
                  ? localizeTerm(this, "merchelloSetup_existingLocationDetected", "Existing shipping location detected")
                  : localizeTerm(this, "merchelloSetup_existingWarehouseDetected", "Existing warehouse detected")}
              </strong>
              <p>
                ${isSimple
                  ? localizeTerm(
                      this,
                      "merchelloSetup_existingLocationPreserved",
                      "Your existing shipping location and %0% shipping option(s) will be preserved. You can adjust destinations and rates anytime after setup.",
                      this.setupStatus?.shippingOptionCount ?? 0,
                    )
                  : localizeTerm(
                      this,
                      "merchelloSetup_existingWarehousesPreserved",
                      "Your existing %0% warehouse(s) and %1% shipping option(s) will be preserved. You can adjust destinations and rates anytime after setup.",
                      this.setupStatus?.warehouseCount ?? 0,
                      this.setupStatus?.shippingOptionCount ?? 0,
                    )}
              </p>
            </div>
          </div>
        </uui-box>
      `;
    }

    const filteredCountries = this._countrySearch.trim()
      ? this._countries.filter(
          (c) =>
            c.name.toLowerCase().includes(this._countrySearch.trim().toLowerCase()) ||
            c.code.toLowerCase().includes(this._countrySearch.trim().toLowerCase()),
        )
      : this._countries;

    const warehouseNameLabel = localizeTerm(this, "merchelloSetup_warehouseNameLabel", "Warehouse Name");
    const warehouseCodeLabel = localizeTerm(this, "merchelloSetup_warehouseCodeLabel", "Warehouse Code");
    const streetAddressLabel = localizeTerm(this, "merchelloSetup_streetAddress", "Street Address");
    const cityLabel = localizeTerm(this, "merchelloCommon_city", "Town / City");
    const regionLabel = localizeTerm(this, "merchelloCommon_region", "County / State");
    const postcodeLabel = localizeTerm(this, "merchelloCommon_postcode", "Postcode");

    return html`
      <div class="step-stack">
        ${!isSimple
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloSetup_firstWarehouseHeadline", "First Warehouse")}>
                <umb-property-layout
                  label=${warehouseNameLabel}
                  description=${localizeTerm(
                    this,
                    "merchelloSetup_warehouseNameDescription",
                    "Name of your primary fulfilment warehouse.",
                  )}>
                  <div slot="editor">
                    <uui-input
                      label=${warehouseNameLabel}
                      placeholder=${localizeTerm(this, "merchelloSetup_warehouseNamePlaceholder", "e.g., Main Warehouse")}
                      .value=${this._warehouseName}
                      @input=${(e: Event) => (this._warehouseName = (e.target as HTMLInputElement).value)}>
                    </uui-input>
                  </div>
                </umb-property-layout>

                <umb-property-layout
                  label=${warehouseCodeLabel}
                  description=${localizeTerm(
                    this,
                    "merchelloSetup_warehouseCodeDescription",
                    "Short internal code used on orders and manifests.",
                  )}>
                  <div slot="editor">
                    <uui-input
                      label=${warehouseCodeLabel}
                      placeholder="MAIN"
                      .value=${this._warehouseCode}
                      @input=${(e: Event) => (this._warehouseCode = (e.target as HTMLInputElement).value)}>
                    </uui-input>
                  </div>
                </umb-property-layout>

                <umb-property-layout
                  label=${localizeTerm(this, "merchelloSetup_supplierNameOptionalLabel", "Supplier Name (Optional)")}
                  description=${localizeTerm(
                    this,
                    "merchelloSetup_supplierNameDescription",
                    "Optional supplier associated with this warehouse.",
                  )}>
                  <div slot="editor">
                    <uui-input
                      label=${localizeTerm(this, "merchelloSetup_supplierNameLabel", "Supplier Name")}
                      placeholder=${localizeTerm(this, "merchelloSetup_supplierNamePlaceholder", "Leave blank if self-fulfilled")}
                      .value=${this._supplierName}
                      @input=${(e: Event) => (this._supplierName = (e.target as HTMLInputElement).value)}>
                    </uui-input>
                  </div>
                </umb-property-layout>
              </uui-box>
            `
          : nothing}

        <uui-box headline=${localizeTerm(this, "merchelloSetup_whereDoYouShipHeadline", "Where Do You Ship?")}>
          <p class="step-intro">
            ${isSimple
              ? localizeTerm(
                  this,
                  "merchelloSetup_shippingDestinationsSimpleIntro",
                  "Choose which countries customers can ship to. You can fine-tune state exclusions, weight tiers, and postcode rules later under Shipping.",
                )
              : localizeTerm(
                  this,
                  "merchelloSetup_shippingDestinationsEnterpriseIntro",
                  "Choose the initial service regions for your first warehouse.",
                )}
          </p>

          <div
            class="region-modes"
            role="radiogroup"
            aria-label=${localizeTerm(this, "merchelloSetup_shippingScopeAria", "Shipping destination scope")}
          >
            <button
              type="button"
              role="radio"
              aria-checked=${this._shippingRegionMode === "domestic" ? "true" : "false"}
              class="region-pill ${this._shippingRegionMode === "domestic" ? "active" : ""}"
              @click=${() => (this._shippingRegionMode = "domestic")}>
              <uui-icon name="icon-home"></uui-icon>
              <span>${localizeTerm(this, "merchelloSetup_domesticOnly", "Domestic only (%0%)", countryName)}</span>
            </button>

            <button
              type="button"
              role="radio"
              aria-checked=${this._shippingRegionMode === "worldwide" ? "true" : "false"}
              class="region-pill ${this._shippingRegionMode === "worldwide" ? "active" : ""}"
              @click=${() => (this._shippingRegionMode = "worldwide")}>
              <uui-icon name="icon-globe"></uui-icon>
              <span>${localizeTerm(this, "merchelloSetup_worldwide", "Worldwide")}</span>
            </button>

            <button
              type="button"
              role="radio"
              aria-checked=${this._shippingRegionMode === "custom" ? "true" : "false"}
              class="region-pill ${this._shippingRegionMode === "custom" ? "active" : ""}"
              @click=${() => (this._shippingRegionMode = "custom")}>
              <uui-icon name="icon-map-location"></uui-icon>
              <span>${localizeTerm(this, "merchelloSetup_selectedCountriesCount", "Selected countries (%0%)", this._shippingCountryCodes.length)}</span>
            </button>
          </div>

          ${this._shippingRegionMode === "custom"
            ? html`
                <div class="country-picker">
                  <uui-input
                    label=${localizeTerm(this, "merchelloSetup_filterCountriesLabel", "Filter countries")}
                    placeholder=${localizeTerm(this, "merchelloSetup_searchCountriesPlaceholder", "Search countries...")}
                    .value=${this._countrySearch}
                    @input=${(e: Event) => (this._countrySearch = (e.target as HTMLInputElement).value)}>
                  </uui-input>
                  <div class="country-grid">
                    ${filteredCountries.map((country) => {
                      const checked = this._shippingCountryCodes.includes(country.code.toUpperCase());
                      return html`
                        <div class="country-option">
                          <uui-checkbox
                            label=${country.name}
                            .checked=${checked}
                            @change=${(e: Event) =>
                              this._toggleCustomCountry(country.code, (e.target as HTMLInputElement).checked)}>
                          </uui-checkbox>
                        </div>
                      `;
                    })}
                  </div>
                </div>
              `
            : nothing}
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloSetup_starterShippingRatesHeadline", "Starter Shipping Rates")}>
          <p class="step-intro">
            ${localizeTerm(
              this,
              "merchelloSetup_starterShippingRatesIntro",
              "Add flat-rate shipping methods customers can choose at checkout. Live carrier rates (FedEx, UPS) can also be enabled under Providers > Shipping.",
            )}
          </p>

          <div class="rates-list">
            ${this._shippingOptions.map(
              (option, index) => html`
                <div class="rate-row">
                  <div class="rate-field rate-name">
                    <uui-label for="rate-name-${index}">${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-label>
                    <uui-input
                      id="rate-name-${index}"
                      label=${localizeTerm(this, "merchelloSetup_shippingRateNameLabel", "Shipping rate name")}
                      .value=${option.name}
                      @input=${(e: Event) =>
                        this._updateShippingOption(index, { name: (e.target as HTMLInputElement).value })}>
                    </uui-input>
                  </div>

                  <div class="rate-field rate-cost">
                    <uui-label for="rate-cost-${index}">${localizeTerm(this, "merchelloSetup_priceWithSymbol", "Price (%0%)", currencySymbol)}</uui-label>
                    <uui-input
                      id="rate-cost-${index}"
                      label=${localizeTerm(this, "merchelloSetup_shippingCostLabel", "Shipping cost")}
                      type="number"
                      min="0"
                      step="0.01"
                      .value=${String(option.cost)}
                      @input=${(e: Event) => {
                        const parsed = parseFloat((e.target as HTMLInputElement).value);
                        this._updateShippingOption(index, { cost: Number.isFinite(parsed) ? parsed : 0 });
                      }}>
                    </uui-input>
                  </div>

                  <div class="rate-field rate-days">
                    <uui-label for="rate-days-from-${index}">${localizeTerm(this, "merchelloSetup_daysMinMax", "Days (min–max)")}</uui-label>
                    <div class="days-pair">
                      <uui-input
                        id="rate-days-from-${index}"
                        label=${localizeTerm(this, "merchelloSetup_minDeliveryDaysLabel", "Minimum delivery days")}
                        type="number"
                        min="0"
                        .value=${String(option.daysFrom)}
                        @input=${(e: Event) => {
                          const parsed = parseInt((e.target as HTMLInputElement).value, 10);
                          this._updateShippingOption(index, { daysFrom: Number.isFinite(parsed) ? parsed : 0 });
                        }}>
                      </uui-input>
                      <span>–</span>
                      <uui-input
                        label=${localizeTerm(this, "merchelloSetup_maxDeliveryDaysLabel", "Maximum delivery days")}
                        type="number"
                        min="0"
                        .value=${String(option.daysTo)}
                        @input=${(e: Event) => {
                          const parsed = parseInt((e.target as HTMLInputElement).value, 10);
                          this._updateShippingOption(index, { daysTo: Number.isFinite(parsed) ? parsed : 0 });
                        }}>
                      </uui-input>
                    </div>
                  </div>

                  <div class="rate-remove">
                    <uui-button
                      look="secondary"
                      color="danger"
                      compact
                      label=${localizeTerm(this, "merchelloSetup_removeShippingRateLabel", "Remove shipping rate")}
                      ?disabled=${this._shippingOptions.length <= 1}
                      @click=${() => this._removeShippingOption(index)}>
                      <uui-icon name="icon-trash"></uui-icon>
                    </uui-button>
                  </div>
                </div>
              `,
            )}
          </div>

          <div class="rate-quick-actions">
            <uui-button
              look="outline"
              label=${localizeTerm(this, "merchelloSetup_addShippingRateLabel", "Add shipping rate")}
              @click=${() =>
                this._addShippingOption({
                  name: localizeTerm(this, "merchelloSetup_expressShippingName", "Express Shipping"),
                  daysFrom: 1,
                  daysTo: 2,
                  isNextDay: true,
                })}>
              <uui-icon name="icon-add"></uui-icon>
              ${localizeTerm(this, "merchelloSetup_addRate", "Add Rate")}
            </uui-button>
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloSetup_addFreeShippingLabel", "Add free shipping")}
              @click=${() =>
                this._addShippingOption({
                  name: localizeTerm(this, "merchelloSetup_freeShippingName", "Free Shipping"),
                  cost: 0,
                  daysFrom: 5,
                  daysTo: 7,
                  isNextDay: false,
                })}>
              <uui-icon name="icon-add"></uui-icon>
              ${localizeTerm(this, "merchelloSetup_freeShipping", "Free Shipping")}
            </uui-button>
          </div>
        </uui-box>

        <uui-box
          headline=${isSimple
            ? localizeTerm(this, "merchelloSetup_dispatchAddressHeadline", "Dispatch Address (Optional)")
            : localizeTerm(this, "merchelloSetup_warehouseOriginAddressHeadline", "Warehouse Origin Address (Optional)")}
        >
          <p class="step-intro">
            ${localizeTerm(
              this,
              "merchelloSetup_originAddressIntro",
              "Used for shipping labels and carrier rate calculations. Can be completed later.",
            )}
          </p>
          <div class="address-grid">
            <div class="address-field">
              <uui-label for="ship-from-address">${streetAddressLabel}</uui-label>
              <uui-input
                id="ship-from-address"
                label=${streetAddressLabel}
                placeholder=${streetAddressLabel}
                .value=${this._shipFromAddressOne}
                @input=${(e: Event) => (this._shipFromAddressOne = (e.target as HTMLInputElement).value)}>
              </uui-input>
            </div>
            <div class="address-field">
              <uui-label for="ship-from-city">${cityLabel}</uui-label>
              <uui-input
                id="ship-from-city"
                label=${cityLabel}
                placeholder=${cityLabel}
                .value=${this._shipFromTownCity}
                @input=${(e: Event) => (this._shipFromTownCity = (e.target as HTMLInputElement).value)}>
              </uui-input>
            </div>
            <div class="address-field">
              <uui-label for="ship-from-region">${regionLabel}</uui-label>
              <uui-input
                id="ship-from-region"
                label=${regionLabel}
                placeholder=${localizeTerm(this, "merchelloCommon_optional", "Optional")}
                .value=${this._shipFromRegionCode}
                @input=${(e: Event) => (this._shipFromRegionCode = (e.target as HTMLInputElement).value)}>
              </uui-input>
            </div>
            <div class="address-field">
              <uui-label for="ship-from-postal">${postcodeLabel}</uui-label>
              <uui-input
                id="ship-from-postal"
                label=${postcodeLabel}
                placeholder=${postcodeLabel}
                .value=${this._shipFromPostalCode}
                @input=${(e: Event) => (this._shipFromPostalCode = (e.target as HTMLInputElement).value)}>
              </uui-input>
            </div>
          </div>
        </uui-box>
      </div>
    `;
  }

  private _renderStep5Review() {
    const isSimple = this._storeMode === "simple";
    const currencySymbol = this._getCurrencySymbol();
    const canInstallSeedData =
      this.setupStatus?.seedDataEnabled === true && this.setupStatus?.seedDataInstalled === false;
    const starterKit = this.setupStatus?.starterKit ?? null;
    const providers = this.setupStatus?.availablePaymentProviders ?? [];

    const regionSummary =
      this._shippingRegionMode === "worldwide"
        ? localizeTerm(this, "merchelloSetup_worldwide", "Worldwide")
        : this._shippingRegionMode === "custom"
          ? this._shippingCountryCodes.length === 1
            ? localizeTerm(
                this,
                "merchelloSetup_selectedCountriesSummarySingular",
                "%0% selected country",
                this._shippingCountryCodes.length,
              )
            : localizeTerm(
                this,
                "merchelloSetup_selectedCountriesSummaryPlural",
                "%0% selected countries",
                this._shippingCountryCodes.length,
              )
          : localizeTerm(
              this,
              "merchelloSetup_domesticSummary",
              "Domestic (%0%)",
              this._getCountryName(this._countryCode),
            );

    const taxSummary = this._configureTax
      ? this._displayPricesIncTax
        ? localizeTerm(
            this,
            "merchelloSetup_taxSummaryIncTax",
            "%0% (%1%%) · Inc. tax display",
            this._taxGroupName,
            this._taxRate,
          )
        : localizeTerm(
            this,
            "merchelloSetup_taxSummaryExclTax",
            "%0% (%1%%) · Excl. tax display",
            this._taxGroupName,
            this._taxRate,
          )
      : this._displayPricesIncTax
        ? localizeTerm(this, "merchelloSetup_pricesShownIncTax", "Prices shown inc. tax")
        : localizeTerm(this, "merchelloSetup_pricesShownExclTax", "Prices shown excl. tax");

    const freeLabel = localizeTerm(this, "merchelloSetup_free", "Free");
    const installSampleLabel = localizeTerm(
      this,
      "merchelloSetup_installSampleDataLabel",
      "Install Sample Data",
    );

    return html`
      <div class="step-stack">
        <uui-box headline=${localizeTerm(this, "merchelloSetup_step5Headline", "Review Your Setup")}>
          <div class="summary-grid">
            <div class="summary-item">
              <span class="summary-label">${localizeTerm(this, "merchelloSetup_stepStoreMode", "Store Mode")}</span>
              <span class="summary-value">
                ${isSimple
                  ? localizeTerm(
                      this,
                      "merchelloSetup_simpleStoreSummary",
                      "Simple Store (Single Location + Split Shipments)",
                    )
                  : localizeTerm(this, "merchelloSetup_enterpriseStoreTitle", "Multi-Warehouse / Enterprise")}
              </span>
            </div>
            <div class="summary-item">
              <span class="summary-label">${localizeTerm(this, "merchelloSetup_storeNameLabel", "Store Name")}</span>
              <span class="summary-value">${this._storeName || "—"}</span>
            </div>
            <div class="summary-item">
              <span class="summary-label">${localizeTerm(this, "merchelloSetup_countryAndCurrency", "Country & Currency")}</span>
              <span class="summary-value">${this._getCountryName(this._countryCode)} · ${this._currencyCode} (${currencySymbol})</span>
            </div>
            <div class="summary-item">
              <span class="summary-label">${localizeTerm(this, "merchelloCommon_tax", "Tax")}</span>
              <span class="summary-value">${taxSummary}</span>
            </div>
            ${(this.setupStatus?.warehouseCount ?? 0) > 0
              ? html`
                  <div class="summary-item">
                    <span class="summary-label">${localizeTerm(this, "merchelloSetup_shippingConfigurationLabel", "Shipping Configuration")}</span>
                    <span class="summary-value">
                      ${localizeTerm(
                        this,
                        "merchelloSetup_preservingExistingShipping",
                        "Preserving existing %0% location(s) & %1% shipping option(s)",
                        this.setupStatus!.warehouseCount,
                        this.setupStatus!.shippingOptionCount,
                      )}
                    </span>
                  </div>
                `
              : html`
                  <div class="summary-item">
                    <span class="summary-label">${localizeTerm(this, "merchelloSetup_shippingDestinationsLabel", "Shipping Destinations")}</span>
                    <span class="summary-value">${regionSummary}</span>
                  </div>
                  <div class="summary-item">
                    <span class="summary-label">${localizeTerm(this, "merchelloSetup_shippingRatesLabel", "Shipping Rates")}</span>
                    <span class="summary-value">
                      ${this._shippingOptions
                        .map(
                          (o) =>
                            `${o.name} (${o.cost === 0 ? freeLabel : formatCurrency(o.cost, this._currencyCode, currencySymbol)})`,
                        )
                        .join(", ")}
                    </span>
                  </div>
                `}
          </div>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchello_payments", "Payments")}>
          <div class="info-callout">
            <uui-icon name="icon-credit-card"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloSetup_manualPaymentsReady", "Manual Payments ready out of the box")}</strong>
              <p>
                ${providers.length > 0
                  ? localizeTerm(
                      this,
                      "merchelloSetup_manualPaymentsWithGateways",
                      "You can record manual orders and payments immediately. Discovered gateways ready to configure after launch: %0%.",
                      providers.join(", "),
                    )
                  : localizeTerm(
                      this,
                      "merchelloSetup_manualPaymentsDefault",
                      "You can record manual orders and payments immediately. Connect online gateways anytime under Providers > Payments.",
                    )}
              </p>
            </div>
          </div>
        </uui-box>

        ${starterKit
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloSetup_starterKitHeadline", "Starter Storefront")}>
                ${starterKit.isInstalled
                  ? html`
                      <div class="info-callout">
                        <uui-icon name="icon-check"></uui-icon>
                        <div>
                          <strong>
                            ${localizeTerm(
                              this,
                              "merchelloSetup_starterKitAlreadyInstalled",
                              "%0% is already installed and published.",
                              starterKit.displayName,
                            )}
                          </strong>
                          ${starterKit.storefrontUrl
                            ? html`
                                <p>
                                  <uui-button
                                    look="secondary"
                                    compact
                                    label=${localizeTerm(this, "merchelloSetup_viewLiveStorefront", "View Live Storefront")}
                                    href=${starterKit.storefrontUrl}
                                    target="_blank"
                                    rel="noopener noreferrer">
                                    ${localizeTerm(this, "merchelloSetup_viewLiveStorefront", "View Live Storefront")}
                                  </uui-button>
                                </p>
                              `
                            : nothing}
                        </div>
                      </div>
                    `
                  : starterKit.canInstallAutomatically
                    ? html`
                        <umb-property-layout
                          label=${localizeTerm(
                            this,
                            "merchelloSetup_installStarterKitLabel",
                            "Install %0%",
                            starterKit.displayName,
                          )}
                          description=${starterKit.description}>
                          <div slot="editor">
                            <uui-toggle
                              label=${localizeTerm(
                                this,
                                "merchelloSetup_installStarterKitLabel",
                                "Install %0%",
                                starterKit.displayName,
                              )}
                              .checked=${this._installStarterKit}
                              @change=${(e: Event) =>
                                this._handleStarterKitToggle((e.target as HTMLInputElement).checked)}>
                              <uui-visually-hidden>
                                ${localizeTerm(
                                  this,
                                  "merchelloSetup_installStarterKitLabel",
                                  "Install %0%",
                                  starterKit.displayName,
                                )}
                              </uui-visually-hidden>
                            </uui-toggle>
                          </div>
                        </umb-property-layout>
                        ${this._installStarterKit && starterKit.recommendsSampleData && canInstallSeedData
                          ? html`
                              <div class="starter-kit-hint">
                                <uui-icon name="icon-info"></uui-icon>
                                <span>
                                  ${localizeTerm(
                                    this,
                                    "merchelloSetup_starterKitSampleDataHint",
                                    "Sample store data will be installed automatically so the starter category pages and product views are populated right away.",
                                  )}
                                </span>
                              </div>
                            `
                          : nothing}
                      `
                    : html`
                        <div class="info-callout">
                          <uui-icon name="icon-info"></uui-icon>
                          <div>
                            <strong>${localizeTerm(this, "merchelloSetup_starterKitManualHeadline", "Manual storefront import")}</strong>
                            <p>${starterKit.manualInstructions || starterKit.description}</p>
                          </div>
                        </div>
                      `}
              </uui-box>
            `
          : nothing}

        ${canInstallSeedData
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloSetup_sampleDataHeadline", "Sample Store Data (Optional)")}>
                <umb-property-layout
                  label=${installSampleLabel}
                  description=${isSimple
                    ? localizeTerm(
                        this,
                        "merchelloSetup_sampleDataSimpleDescription",
                        "Populates your store with sample products, variants, customers, a WELCOME10 discount, and sample orders including a split-shipment order, all using your single store location.",
                      )
                    : localizeTerm(
                        this,
                        "merchelloSetup_sampleDataEnterpriseDescription",
                        "Populates your store with multi-warehouse UK/EU/US sample data, suppliers, products, customers, discounts, and invoices.",
                      )}>
                  <div slot="editor">
                    <uui-toggle
                      label=${installSampleLabel}
                      .checked=${this._installSampleData}
                      @change=${(e: Event) => (this._installSampleData = (e.target as HTMLInputElement).checked)}>
                      <uui-visually-hidden>${installSampleLabel}</uui-visually-hidden>
                    </uui-toggle>
                  </div>
                </umb-property-layout>
              </uui-box>
            `
          : nothing}

        ${this._isSubmitting
          ? html`
              <uui-box>
                <div class="submitting-state">
                  <uui-loader-bar></uui-loader-bar>
                  <strong>
                    ${this._installSampleData && this._installStarterKit
                      ? localizeTerm(
                          this,
                          "merchelloSetup_configuringWithSampleDataAndStarterKit",
                          "Configuring your store, installing sample data, and importing the starter storefront...",
                        )
                      : this._installStarterKit
                        ? localizeTerm(
                            this,
                            "merchelloSetup_configuringWithStarterKit",
                            "Configuring your store and importing the starter storefront...",
                          )
                        : this._installSampleData
                          ? localizeTerm(
                              this,
                              "merchelloSetup_configuringWithSampleData",
                              "Configuring your store and installing sample data...",
                            )
                          : localizeTerm(this, "merchelloSetup_configuringStore", "Configuring your store...")}
                  </strong>
                  <p>${localizeTerm(this, "merchelloSetup_keepTabOpen", "Please keep this tab open until setup finishes.")}</p>
                </div>
              </uui-box>
            `
          : nothing}
      </div>
    `;
  }

  private _renderCurrentStep() {
    switch (this._step) {
      case 1:
        return this._renderStep1StoreMode();
      case 2:
        return this._renderStep2StoreBasics();
      case 3:
        return this._renderStep3Tax();
      case 4:
        return this._renderStep4Shipping();
      case 5:
        return this._renderStep5Review();
    }
  }

  private _renderCompletedLaunchView(result: CompleteStoreSetupResultDto) {
    const viewStorefrontLabel = localizeTerm(
      this,
      "merchelloSetup_viewLiveStorefront",
      "View Live Storefront",
    );
    const goToDashboardLabel = localizeTerm(this, "merchelloSetup_goToDashboard", "Go to Dashboard");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="wizard-shell">
          <uui-box>
            <div class="launch-ready-card">
              <div class="launch-ready-icon">
                <uui-icon name="icon-check"></uui-icon>
              </div>
              <h1>${localizeTerm(this, "merchelloSetup_launchSuccessHeadline", "Your storefront is live")}</h1>
              <p class="launch-ready-subtitle">
                ${localizeTerm(
                  this,
                  "merchelloSetup_launchSuccessSubtitle",
                  "Everything is configured and published. Open your storefront now or head into the Merchello dashboard.",
                )}
              </p>

              <ul class="launch-summary-list">
                <li>
                  <uui-icon name="icon-check"></uui-icon>
                  <span>${localizeTerm(this, "merchelloSetup_launchSummaryStoreReady", "Store settings, tax, and shipping configured")}</span>
                </li>
                ${result.sampleDataInstalled
                  ? html`
                      <li>
                        <uui-icon name="icon-check"></uui-icon>
                        <span>${localizeTerm(this, "merchelloSetup_launchSummarySampleDataReady", "Sample catalog, variants, and studio photography seeded")}</span>
                      </li>
                    `
                  : nothing}
                ${result.starterKitInstalled
                  ? html`
                      <li>
                        <uui-icon name="icon-check"></uui-icon>
                        <span>${localizeTerm(this, "merchelloSetup_launchSummaryStarterReady", "Starter homepage, basket, and category pages published")}</span>
                      </li>
                    `
                  : nothing}
              </ul>

              ${result.sampleDataWarning || result.starterKitWarning
                ? html`
                    <div class="launch-warnings">
                      ${result.sampleDataWarning ? html`<p>${result.sampleDataWarning}</p>` : nothing}
                      ${result.starterKitWarning ? html`<p>${result.starterKitWarning}</p>` : nothing}
                    </div>
                  `
                : nothing}

              <div class="launch-ready-actions">
                ${result.storefrontUrl
                  ? html`
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${viewStorefrontLabel}
                        href=${result.storefrontUrl}
                        target="_blank"
                        rel="noopener noreferrer">
                        ${viewStorefrontLabel}
                      </uui-button>
                    `
                  : nothing}
                <uui-button
                  look="secondary"
                  label=${goToDashboardLabel}
                  @click=${this._finishCompletedWizard}>
                  ${goToDashboardLabel}
                </uui-button>
              </div>
            </div>
          </uui-box>
        </div>
      </umb-body-layout>
    `;
  }

  override render() {
    if (this._completedResult) {
      return this._renderCompletedLaunchView(this._completedResult);
    }

    if (this._isLoadingLookups) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="wizard-shell">
            <div class="loading-center">
              <uui-loader></uui-loader>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const skipForNowLabel = localizeTerm(this, "merchelloSetup_skipForNow", "Skip for now");
    const skippingLabel = localizeTerm(this, "merchelloSetup_skipping", "Skipping...");
    const backLabel = localizeTerm(this, "merchelloCommon_back", "Back");
    const continueLabel = localizeTerm(this, "merchelloCommon_continue", "Continue");
    const completeSetupLabel = localizeTerm(this, "merchelloSetup_completeSetup", "Complete Setup");
    const settingUpLabel = localizeTerm(this, "merchelloSetup_settingUp", "Setting up...");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="wizard-shell">
          <div class="wizard-header">
            <div class="wizard-brand">
              <div class="brand-icon">
                <umb-icon name="icon-shopping-basket-alt-2"></umb-icon>
              </div>
              <div>
                <div class="wizard-title-row">
                  <h1>${localizeTerm(this, "merchelloSetup_welcomeHeadline", "Welcome to Merchello")}</h1>
                  ${this.setupStatus?.starterKit && !this.setupStatus.starterKit.isInstalled
                    ? html`
                        <uui-tag color="positive" look="secondary">
                          ${localizeTerm(
                            this,
                            "merchelloSetup_starterKitDetectedBadge",
                            "Starter Kit Detected",
                          )}
                        </uui-tag>
                      `
                    : nothing}
                </div>
                <p>${localizeTerm(this, "merchelloSetup_welcomeSubtitle", "Let's configure your store essentials so you're ready to add products and take orders.")}</p>
              </div>
            </div>
            <uui-button
              look="secondary"
              label=${this.allowCancel ? cancelLabel : skipForNowLabel}
              ?disabled=${this._isSubmitting || this._isSkipping}
              @click=${this._handleSkip}>
              ${this.allowCancel ? cancelLabel : this._isSkipping ? skippingLabel : skipForNowLabel}
            </uui-button>
          </div>

          <div class="ai-setup-banner">
            <div class="ai-setup-copy">
              <umb-icon name="icon-wand"></umb-icon>
              <span>
                <strong>${localizeTerm(this, "merchelloSetup_aiBannerTitle", "Prefer to set up with Claude or ChatGPT?")}</strong>
                ${" "}${localizeTerm(
                  this,
                  "merchelloSetup_aiBannerDescription",
                  "Connect Merchello's built-in MCP server to configure settings, import products, and stage providers with guided Backoffice approval.",
                )}
              </span>
            </div>
            <uui-button
              look="secondary"
              compact
              label=${localizeTerm(this, "merchelloSetup_aiBannerButtonAria", "Connect Claude or ChatGPT in AI and MCP settings")}
              href=${getStoreSettingsMcpHref()}>
              ${localizeTerm(this, "merchelloSetup_setupWithAi", "Set up with AI")}
            </uui-button>
          </div>

          ${this._renderStepper()}

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <div class="wizard-body">
            ${this._renderCurrentStep()}
          </div>

          <div class="wizard-footer">
            <div>
              ${this._step > 1
                ? html`
                    <uui-button
                      look="secondary"
                      label=${backLabel}
                      ?disabled=${this._isSubmitting}
                      @click=${this._goBack}>
                      ${backLabel}
                    </uui-button>
                  `
                : nothing}
            </div>
            <div class="footer-right">
              ${this._step < 5
                ? html`
                    <uui-button
                      look="primary"
                      label=${continueLabel}
                      ?disabled=${this._isSubmitting}
                      @click=${this._goNext}>
                      ${continueLabel}
                    </uui-button>
                  `
                : html`
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${completeSetupLabel}
                      .state=${this._isSubmitting ? "waiting" : undefined}
                      ?disabled=${this._isSubmitting}
                      @click=${this._handleComplete}>
                      ${this._isSubmitting ? settingUpLabel : completeSetupLabel}
                    </uui-button>
                  `}
            </div>
          </div>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }

    .wizard-shell {
      max-width: 960px;
      margin: 0 auto;
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      box-sizing: border-box;
    }

    .loading-center {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-3);
    }

    .wizard-header {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .wizard-brand {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-4);
    }

    .brand-icon {
      width: 48px;
      height: 48px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
      display: flex;
      align-items: center;
      justify-content: center;
      font-size: 1.5rem;
      flex-shrink: 0;
    }

    .wizard-brand h1 {
      margin: 0 0 var(--uui-size-space-1);
      font-size: var(--uui-type-h3-size);
      color: var(--uui-color-text);
    }

    .wizard-brand p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .ai-setup-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-interactive);
      background: color-mix(in srgb, var(--uui-color-interactive) 8%, transparent);
    }

    .ai-setup-copy {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex: 1;
      min-width: 240px;
      font-size: var(--uui-type-small-size);
    }

    .stepper {
      display: grid;
      grid-template-columns: repeat(5, 1fr);
      gap: var(--uui-size-space-2);
    }

    .step-item {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text-alt);
      cursor: pointer;
      font: inherit;
      font-size: var(--uui-type-small-size);
      text-align: start;
      transition: border-color 120ms ease, background 120ms ease;
    }

    .step-item:hover:not(:disabled) {
      border-color: var(--uui-color-interactive);
      color: var(--uui-color-text);
    }

    .step-item:focus-visible,
    .mode-card:focus-visible,
    .region-pill:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
    }

    .step-item:disabled {
      cursor: default;
      opacity: 0.6;
    }

    .step-item.current {
      border-color: var(--uui-color-selected);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font-weight: 600;
    }

    .step-item.done {
      border-color: var(--uui-color-positive);
      color: var(--uui-color-text);
    }

    .step-badge {
      width: 24px;
      height: 24px;
      border-radius: 50%;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      display: inline-flex;
      align-items: center;
      justify-content: center;
      font-size: 0.75rem;
      font-weight: 700;
      flex-shrink: 0;
    }

    .step-item.current .step-badge {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
    }

    .step-item.done .step-badge {
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast);
    }

    .step-intro {
      margin: 0 0 var(--uui-size-space-5);
      color: var(--uui-color-text-alt);
      line-height: 1.5;
    }

    .step-stack {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-layout-1);
    }

    .mode-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: var(--uui-size-space-4);
    }

    .mode-card {
      border: 2px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-5);
      background: var(--uui-color-surface);
      cursor: pointer;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      transition: border-color 120ms ease, box-shadow 120ms ease;
    }

    .mode-card:hover:not(.disabled) {
      border-color: var(--uui-color-interactive);
    }

    .mode-card.selected {
      border-color: var(--uui-color-selected);
      box-shadow: 0 0 0 1px var(--uui-color-selected);
      background: color-mix(in srgb, var(--uui-color-selected) 4%, var(--uui-color-surface));
    }

    .mode-card.disabled {
      opacity: 0.55;
      cursor: not-allowed;
    }

    .mode-card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
    }

    .mode-title-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      font-size: 1rem;
    }

    .radio-indicator {
      width: 18px;
      height: 18px;
      border-radius: 50%;
      border: 2px solid var(--uui-color-border-emphasis);
      flex-shrink: 0;
      box-sizing: border-box;
    }

    .radio-indicator.checked {
      border-color: var(--uui-color-selected);
      border-width: 6px;
    }

    .mode-description {
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    .mode-features {
      list-style: none;
      margin: 0;
      padding: 0;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      font-size: var(--uui-type-small-size);
    }

    .mode-features li {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
    }

    .mode-features uui-icon {
      color: var(--uui-color-positive);
      flex-shrink: 0;
      margin-top: 2px;
    }

    .mode-lock-note {
      margin: var(--uui-size-space-2) 0 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-danger);
    }

    umb-property-layout uui-input,
    umb-property-layout uui-select,
    umb-property-layout uui-textarea {
      width: 100%;
    }

    .field-hint {
      margin: var(--uui-size-space-2) 0 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .info-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border-inline-start: 3px solid var(--uui-color-interactive);
    }

    .info-callout uui-icon {
      color: var(--uui-color-interactive);
      font-size: 1.25rem;
      flex-shrink: 0;
      margin-top: 2px;
    }

    .info-callout p {
      margin: var(--uui-size-space-1) 0 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      line-height: 1.5;
    }

    .region-modes {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
    }

    .region-pill {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
      cursor: pointer;
    }

    .region-pill:hover {
      border-color: var(--uui-color-interactive);
    }

    .region-pill.active {
      border-color: var(--uui-color-selected);
      background: color-mix(in srgb, var(--uui-color-selected) 8%, var(--uui-color-surface));
      font-weight: 600;
    }

    .country-picker {
      margin-top: var(--uui-size-space-4);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .country-picker uui-input {
      width: 100%;
    }

    .country-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(200px, 1fr));
      gap: var(--uui-size-space-2);
      max-height: 220px;
      overflow-y: auto;
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .country-option {
      display: flex;
      align-items: center;
    }

    .rates-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .rate-row {
      display: grid;
      grid-template-columns: minmax(0, 2fr) minmax(110px, 1fr) auto auto;
      gap: var(--uui-size-space-3);
      align-items: end;
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .rate-field {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .rate-field uui-input {
      width: 100%;
    }

    .days-pair {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .days-pair uui-input {
      width: 72px;
    }

    .rate-quick-actions {
      display: flex;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .rate-quick-actions uui-icon {
      margin-inline-end: var(--uui-size-space-1);
    }

    .address-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: var(--uui-size-space-4);
    }

    .address-field {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .address-grid uui-input {
      width: 100%;
    }

    .summary-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: var(--uui-size-space-4);
    }

    .summary-item {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    .summary-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      font-weight: 600;
    }

    .summary-value {
      color: var(--uui-color-text);
    }

    .submitting-state {
      text-align: center;
      padding: var(--uui-size-space-5);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .submitting-state p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .starter-kit-hint {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .starter-kit-hint uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--uui-color-selected);
    }

    .launch-ready-card {
      display: flex;
      flex-direction: column;
      align-items: center;
      text-align: center;
      gap: var(--uui-size-space-4);
      padding: var(--uui-size-layout-2) var(--uui-size-layout-1);
    }

    .launch-ready-icon {
      width: 56px;
      height: 56px;
      border-radius: 50%;
      display: flex;
      align-items: center;
      justify-content: center;
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast);
      font-size: 1.5rem;
    }

    .launch-ready-card h1 {
      margin: 0;
      font-size: var(--uui-type-h3-size);
    }

    .launch-ready-subtitle {
      margin: 0;
      max-width: 560px;
      color: var(--uui-color-text-alt);
    }

    .launch-summary-list {
      list-style: none;
      margin: 0;
      padding: var(--uui-size-space-4);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      width: 100%;
      max-width: 520px;
      text-align: start;
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .launch-summary-list li {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      font-weight: 500;
    }

    .launch-summary-list uui-icon {
      color: var(--uui-color-positive);
      flex-shrink: 0;
    }

    .launch-warnings {
      width: 100%;
      max-width: 520px;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-warning-standalone);
      color: var(--uui-color-warning-contrast);
      text-align: start;
      font-size: var(--uui-type-small-size);
    }

    .launch-warnings p {
      margin: 0;
    }

    .launch-ready-actions {
      display: flex;
      flex-wrap: wrap;
      justify-content: center;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-2);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .wizard-title-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .wizard-footer {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-divider);
    }

    .footer-right {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    @media (max-width: 768px) {
      .stepper {
        grid-template-columns: 1fr;
      }

      .mode-grid,
      .address-grid,
      .summary-grid,
      .rate-row {
        grid-template-columns: 1fr;
      }
    }
  `;
}

export default MerchelloStoreSetupWizardElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-store-setup-wizard": MerchelloStoreSetupWizardElement;
  }
}
