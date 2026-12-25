import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import type { CountryDto } from "@api/merchello-api.js";
import type { SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import type {
  AddressLookupClientConfigDto,
  AddressLookupSuggestionDto,
} from "@address-lookup-providers/types/address-lookup-providers.types.js";
import type {
  AddressDto,
  CustomerLookupResultDto,
} from "@orders/types/order.types.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import type { CreateOrderModalData, CreateOrderModalValue } from "@orders/modals/create-order-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

function createEmptyAddress(): AddressDto {
  return {
    name: null,
    email: null,
    phone: null,
    company: null,
    addressOne: null,
    addressTwo: null,
    townCity: null,
    countyState: null,
    regionCode: null,
    postalCode: null,
    country: null,
    countryCode: null,
  };
}

@customElement("merchello-create-order-modal")
export class MerchelloCreateOrderModalElement extends UmbModalBaseElement<
  CreateOrderModalData,
  CreateOrderModalValue
> {
  @state() private _billingAddress: AddressDto = createEmptyAddress();
  @state() private _shippingAddress: AddressDto = createEmptyAddress();
  @state() private _useShippingAddress: boolean = false;

  // Customer search state
  @state() private _customerSearchResults: CustomerLookupResultDto[] = [];
  @state() private _selectedCustomer: CustomerLookupResultDto | null = null;
  @state() private _isSearchingCustomer: boolean = false;
  @state() private _showCustomerDropdown: boolean = false;

  // Credit warning state
  @state() private _creditWarning: {
    type: "warning" | "danger";
    message: string;
    outstanding: number;
    creditLimit: number;
    currencyCode: string;
  } | null = null;

  // Loading state
  @state() private _isSaving: boolean = false;
  @state() private _isLoading: boolean = true;
  @state() private _errorMessage: string | null = null;

  // Reference data
  @state() private _countries: CountryDto[] = [];

  // Region state (for dynamic state/province dropdown)
  @state() private _billingRegions: SubdivisionInfo[] = [];
  @state() private _shippingRegions: SubdivisionInfo[] = [];
  @state() private _isLoadingBillingRegions: boolean = false;
  @state() private _isLoadingShippingRegions: boolean = false;

  // Address lookup state
  @state() private _addressLookupConfig: AddressLookupClientConfigDto | null = null;
  @state() private _billingLookupQuery: string = "";
  @state() private _shippingLookupQuery: string = "";
  @state() private _billingAddressSuggestions: AddressLookupSuggestionDto[] = [];
  @state() private _shippingAddressSuggestions: AddressLookupSuggestionDto[] = [];
  @state() private _isSearchingBillingAddress: boolean = false;
  @state() private _isSearchingShippingAddress: boolean = false;
  @state() private _showBillingAddressDropdown: boolean = false;
  @state() private _showShippingAddressDropdown: boolean = false;
  @state() private _selectedPastShippingIndex: string = "";

  // Validation
  @state() private _validationErrors: Record<string, string> = {};

  #missingChoices = new MerchelloMissingChoicesController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #customerSearchDebounceTimer?: ReturnType<typeof setTimeout>;
  #billingAddressSearchDebounceTimer?: ReturnType<typeof setTimeout>;
  #shippingAddressSearchDebounceTimer?: ReturnType<typeof setTimeout>;
  #dropdownBlurTimer?: ReturnType<typeof setTimeout>;
  #customerSearchRequestId = 0;
  #customerCreditRequestId = 0;
  #billingRegionsRequestId = 0;
  #shippingRegionsRequestId = 0;
  #billingAddressSearchRequestId = 0;
  #shippingAddressSearchRequestId = 0;
  #billingLookupSessionId = this._createLookupSessionId();
  #shippingLookupSessionId = this._createLookupSessionId();

  private _createLookupSessionId(): string {
    if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
      return crypto.randomUUID();
    }
    return `addr-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
  }

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadReferenceData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this.#customerSearchDebounceTimer) {
      clearTimeout(this.#customerSearchDebounceTimer);
    }
    if (this.#billingAddressSearchDebounceTimer) {
      clearTimeout(this.#billingAddressSearchDebounceTimer);
    }
    if (this.#shippingAddressSearchDebounceTimer) {
      clearTimeout(this.#shippingAddressSearchDebounceTimer);
    }
    if (this.#dropdownBlurTimer) {
      clearTimeout(this.#dropdownBlurTimer);
    }
  }

  private async _loadReferenceData(): Promise<void> {
    this._isLoading = true;

    // Load countries and address lookup config in parallel
    const [countriesResult, lookupConfigResult] = await Promise.all([
      MerchelloApi.getCountries(),
      MerchelloApi.getOrderAddressLookupConfig(),
    ]);

    if (!this.isConnected) return;

    this._countries = countriesResult.data ?? [];
    this._addressLookupConfig = lookupConfigResult.data ?? null;
    this.#missingChoices.report("lists", countriesResult.error ?? lookupConfigResult.error, () =>
      this._loadReferenceData(),
    );

    this._isLoading = false;
  }

  private async _loadRegions(prefix: "billing" | "shipping", countryCode: string): Promise<void> {
    const requestId = prefix === "billing"
      ? ++this.#billingRegionsRequestId
      : ++this.#shippingRegionsRequestId;

    if (prefix === "billing") {
      this._isLoadingBillingRegions = true;
      this._billingRegions = [];
    } else {
      this._isLoadingShippingRegions = true;
      this._shippingRegions = [];
    }

    const { data, error } = await MerchelloApi.getLocalityRegions(countryCode);

    const latestRequestId = prefix === "billing"
      ? this.#billingRegionsRequestId
      : this.#shippingRegionsRequestId;
    if (!this.isConnected || requestId !== latestRequestId) return;
    this.#missingChoices.report(`${prefix} regions`, error, () => this._loadRegions(prefix, countryCode));

    if (prefix === "billing") {
      this._billingRegions = data ?? [];
      this._isLoadingBillingRegions = false;
    } else {
      this._shippingRegions = data ?? [];
      this._isLoadingShippingRegions = false;
    }
  }

  private _handleCustomerSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    const searchValue = input.value.trim();
    const requestId = ++this.#customerSearchRequestId;

    // Clear previous debounce timer
    if (this.#customerSearchDebounceTimer) {
      clearTimeout(this.#customerSearchDebounceTimer);
      this.#customerSearchDebounceTimer = undefined;
    }

    if (searchValue.length < 2) {
      this._isSearchingCustomer = false;
      this._customerSearchResults = [];
      this._showCustomerDropdown = false;
      return;
    }

    // Debounce the search (300ms)
    this.#customerSearchDebounceTimer = setTimeout(async () => {
      if (!this.isConnected || requestId !== this.#customerSearchRequestId) return;
      this._isSearchingCustomer = true;

      // Unified search across both email and full name
      const { data, error } = await MerchelloApi.searchCustomers(searchValue, searchValue);

      if (!this.isConnected || requestId !== this.#customerSearchRequestId) return;

      this._isSearchingCustomer = false;

      if (error) {
        return;
      }

      this._customerSearchResults = data ?? [];
      this._showCustomerDropdown = this._customerSearchResults.length > 0;
    }, 300);
  }

  private async _selectCustomer(customer: CustomerLookupResultDto): Promise<void> {
    const creditRequestId = ++this.#customerCreditRequestId;
    this._selectedCustomer = customer;
    this._showCustomerDropdown = false;
    this._creditWarning = null;
    this._selectedPastShippingIndex = "";

    // Populate billing address from customer (fallback to customer name/email when 0 prior orders)
    this._billingAddress = {
      ...createEmptyAddress(),
      ...customer.billingAddress,
      name: customer.billingAddress?.name || customer.name || null,
      email: customer.billingAddress?.email || customer.email || null,
    };

    // Clear stale billing validation errors for populated fields
    this._clearValidationErrorsForPrefix("billing");

    // Load regions if customer has a country code
    if (customer.billingAddress.countryCode) {
      void this._loadRegions("billing", customer.billingAddress.countryCode);
    }

    // Check credit status if customer has account terms
    if (customer.hasAccountTerms && customer.customerId && customer.creditLimit != null) {
      const { data, error } = await MerchelloApi.getCustomerOutstandingBalance(customer.customerId);

      if (!this.isConnected || creditRequestId !== this.#customerCreditRequestId) return;

      if (!error && data) {
        if (data.creditWarningLevel === "exceeded") {
          this._creditWarning = {
            type: "danger",
            message: localizeTerm(
              this,
              "merchelloOrders_creditLimitExceededMessage",
              "Credit limit exceeded: %0% outstanding exceeds %1% limit",
              formatCurrency(data.totalOutstanding, data.currencyCode),
              formatCurrency(customer.creditLimit, data.currencyCode),
            ),
            outstanding: data.totalOutstanding,
            creditLimit: customer.creditLimit,
            currencyCode: data.currencyCode,
          };
        } else if (data.creditWarningLevel === "warning") {
          this._creditWarning = {
            type: "warning",
            message: localizeTerm(
              this,
              "merchelloOrders_creditLimitWarningMessage",
              "Customer has %0% outstanding of %1% limit (%2%% utilised)",
              formatCurrency(data.totalOutstanding, data.currencyCode),
              formatCurrency(customer.creditLimit, data.currencyCode),
              Math.round(data.creditUtilizationPercent ?? 0),
            ),
            outstanding: data.totalOutstanding,
            creditLimit: customer.creditLimit,
            currencyCode: data.currencyCode,
          };
        }
      }
    }
  }

  private _clearSelectedCustomer(): void {
    this.#customerCreditRequestId++;
    this._selectedCustomer = null;
    this._customerSearchResults = [];
    this._creditWarning = null;
  }

  private _clearValidationErrorsForPrefix(prefix: "billing" | "shipping"): void {
    const nextErrors: Record<string, string> = {};
    for (const [key, value] of Object.entries(this._validationErrors)) {
      if (!key.startsWith(`${prefix}.`)) {
        nextErrors[key] = value;
      }
    }
    this._validationErrors = nextErrors;
  }

  private _selectPastShippingAddress(address: AddressDto, indexValue: string): void {
    this._selectedPastShippingIndex = indexValue;
    this._shippingAddress = { ...createEmptyAddress(), ...address };
    this._clearValidationErrorsForPrefix("shipping");

    // Load regions if address has a country code
    if (address.countryCode) {
      this._loadRegions("shipping", address.countryCode);
    }
  }

  private _updateBillingField(field: keyof AddressDto, value: string | null): void {
    this._billingAddress = { ...this._billingAddress, [field]: value };
    // Clear validation error for this field
    if (this._validationErrors[`billing.${field}`]) {
      const errors = { ...this._validationErrors };
      delete errors[`billing.${field}`];
      this._validationErrors = errors;
    }
    // Only clear selected customer if email identity changes; address/phone tweaks keep customer link & credit context
    if (this._selectedCustomer && field === "email" && (value ?? "").trim().toLowerCase() !== (this._selectedCustomer.email ?? "").trim().toLowerCase()) {
      this.#customerCreditRequestId++;
      this._selectedCustomer = null;
      this._creditWarning = null;
    }
  }

  private _updateShippingField(field: keyof AddressDto, value: string | null): void {
    this._shippingAddress = { ...this._shippingAddress, [field]: value };
    // Clear validation error for this field
    if (this._validationErrors[`shipping.${field}`]) {
      const errors = { ...this._validationErrors };
      delete errors[`shipping.${field}`];
      this._validationErrors = errors;
    }
  }

  private _toggleShippingAddress(): void {
    this._useShippingAddress = !this._useShippingAddress;
    if (this._useShippingAddress) {
      // Initialize shipping address
      this._shippingAddress = createEmptyAddress();
    }
  }

  private _validateForm(): boolean {
    const errors: Record<string, string> = {};

    const nameRequired = localizeTerm(this, "merchelloOrders_nameRequired", "Name is required");
    const addressRequired = localizeTerm(this, "merchelloOrders_addressRequired", "Address is required");
    const cityRequired = localizeTerm(this, "merchelloOrders_cityRequired", "Town / City is required");
    const postcodeRequired = localizeTerm(this, "merchelloOrders_postcodeRequired", "Postcode is required");
    const countryRequired = localizeTerm(this, "merchelloOrders_countryRequired", "Country is required");

    // Billing address validation
    if (!this._billingAddress.name?.trim()) {
      errors["billing.name"] = nameRequired;
    }
    if (!this._billingAddress.email?.trim()) {
      errors["billing.email"] = localizeTerm(this, "merchelloOrders_emailRequired", "Email is required");
    } else if (!this._isValidEmail(this._billingAddress.email)) {
      errors["billing.email"] = localizeTerm(
        this,
        "merchelloOrders_validEmailRequired",
        "Please enter a valid email address",
      );
    }
    if (!this._billingAddress.addressOne?.trim()) {
      errors["billing.addressOne"] = addressRequired;
    }
    if (!this._billingAddress.townCity?.trim()) {
      errors["billing.townCity"] = cityRequired;
    }
    if (!this._billingAddress.postalCode?.trim()) {
      errors["billing.postalCode"] = postcodeRequired;
    }
    if (!this._billingAddress.countryCode) {
      errors["billing.countryCode"] = countryRequired;
    }

    // Shipping address validation (only if using separate shipping)
    if (this._useShippingAddress) {
      if (!this._shippingAddress.name?.trim()) {
        errors["shipping.name"] = nameRequired;
      }
      if (!this._shippingAddress.addressOne?.trim()) {
        errors["shipping.addressOne"] = addressRequired;
      }
      if (!this._shippingAddress.townCity?.trim()) {
        errors["shipping.townCity"] = cityRequired;
      }
      if (!this._shippingAddress.postalCode?.trim()) {
        errors["shipping.postalCode"] = postcodeRequired;
      }
      if (!this._shippingAddress.countryCode) {
        errors["shipping.countryCode"] = countryRequired;
      }
    }

    this._validationErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private _isValidEmail(email: string): boolean {
    return /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email);
  }

  /** Options for country dropdown - uui-select requires .options property */
  private _getCountryOptions(prefix: "billing" | "shipping"): Array<{ name: string; value: string; selected?: boolean }> {
    const address = prefix === "billing" ? this._billingAddress : this._shippingAddress;
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloOrders_selectCountryPlaceholder", "Select country..."),
        value: "",
        selected: !address.countryCode,
      },
    ];

    this._countries.forEach(c => {
      options.push({
        name: c.name,
        value: c.code,
        selected: c.code === address.countryCode
      });
    });

    return options;
  }

  /** Options for past shipping address dropdown */
  private get _pastShippingAddressOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloOrders_selectAddressPlaceholder", "Select an address..."),
        value: "",
        selected: this._selectedPastShippingIndex === "",
      },
    ];

    if (this._selectedCustomer) {
      this._selectedCustomer.pastShippingAddresses.forEach((addr, i) => {
        const indexValue = i.toString();
        const label = [addr.addressOne, addr.townCity, addr.postalCode].filter(Boolean).join(", ");
        options.push({
          name: label || localizeTerm(this, "merchelloOrders_savedAddress", "Saved address"),
          value: indexValue,
          selected: this._selectedPastShippingIndex === indexValue
        });
      });
    }

    return options;
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;

    if (!this._validateForm()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_validationError", "Validation Error"),
          message: localizeTerm(this, "merchelloOrders_fillRequiredFieldsMessage", "Please fill in all required fields."),
        },
      });
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const request = {
      billingAddress: this._billingAddress,
      shippingAddress: this._useShippingAddress ? this._shippingAddress : null,
      customItems: [], // Items are added in the edit modal
    };

    const { data, error } = await MerchelloApi.createManualOrder(request);

    if (!this.isConnected) return;

    this._isSaving = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    if (data?.isSuccessful && data.invoiceId) {
      // Return shouldOpenEdit so the orders list opens the edit modal
      this.value = {
        isCreated: true,
        invoiceId: data.invoiceId,
        shouldOpenEdit: true,
      };
      this.modalContext?.submit();
    } else {
      this._errorMessage =
        data?.errorMessage ?? localizeTerm(this, "merchelloOrders_failedToCreateOrder", "Failed to create order");
    }
  }

  private _isFormDirty(): boolean {
    const hasAddressInput = (addr: AddressDto) =>
      Boolean(
        addr.name?.trim() ||
        addr.email?.trim() ||
        addr.phone?.trim() ||
        addr.company?.trim() ||
        addr.addressOne?.trim() ||
        addr.townCity?.trim() ||
        addr.postalCode?.trim()
      );
    return hasAddressInput(this._billingAddress) || (this._useShippingAddress && hasAddressInput(this._shippingAddress));
  }

  private async _handleCancel(): Promise<void> {
    if (this._isFormDirty() && this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloOrders_discardNewOrderHeadline", "Discard New Order"),
          content: localizeTerm(
            this,
            "merchelloOrders_discardNewOrderConfirm",
            "Discard the customer and address details you entered?",
          ),
          confirmLabel: localizeTerm(this, "merchelloOrders_discard", "Discard"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
      if (!this.isConnected) return;
    }
    this.modalContext?.reject();
  }

  private _renderLoading() {
    return html`
      <div class="loading">
        <uui-loader></uui-loader>
        <span>${localizeTerm(this, "merchelloCommon_loading", "Loading...")}</span>
      </div>
    `;
  }

  private _renderAddressField(
    prefix: "billing" | "shipping",
    field: keyof AddressDto,
    label: string,
    type: string = "text",
    required: boolean = false
  ) {
    const address = prefix === "billing" ? this._billingAddress : this._shippingAddress;
    const value = address[field] ?? "";
    const error = this._validationErrors[`${prefix}.${field}`];
    const updateFn = prefix === "billing" ? this._updateBillingField : this._updateShippingField;

    return html`
      <umb-property-layout
        label=${label}
        ?mandatory=${required}
        ?invalid=${!!error}>
        <div slot="editor" class="field-editor">
          <uui-input
            label=${label}
            type=${type}
            .value=${value}
            @input=${(e: Event) => updateFn.call(this, field, (e.target as HTMLInputElement).value || null)}>
          </uui-input>
          ${error ? html`<span class="field-error">${error}</span>` : nothing}
        </div>
      </umb-property-layout>
    `;
  }

  private _renderCountrySelect(prefix: "billing" | "shipping") {
    const error = this._validationErrors[`${prefix}.countryCode`];
    const updateFn = prefix === "billing" ? this._updateBillingField : this._updateShippingField;

    return html`
      <umb-property-layout
        label=${localizeTerm(this, "merchelloCommon_country", "Country")}
        ?mandatory=${true}
        ?invalid=${!!error}>
        <div slot="editor" class="field-editor">
          <uui-select
            label=${prefix === "billing"
              ? localizeTerm(this, "merchelloOrders_billingCountryLabel", "Billing country")
              : localizeTerm(this, "merchelloOrders_shippingCountryLabel", "Shipping country")}
            .options=${this._getCountryOptions(prefix)}
            @change=${(e: Event) => {
              const select = e.target as HTMLSelectElement;
              const country = this._countries.find((c) => c.code === select.value);
              updateFn.call(this, "countryCode", select.value || null);
              updateFn.call(this, "country", country?.name ?? null);
              // Clear region selection and load regions for new country
              updateFn.call(this, "countyState", null);
              updateFn.call(this, "regionCode", null);
              if (prefix === "billing") {
                this._billingRegions = [];
              } else {
                this._shippingRegions = [];
              }
              this.#missingChoices.clear(`${prefix} regions`);
              if (select.value) {
                this._loadRegions(prefix, select.value);
              }
            }}>
          </uui-select>
          ${error ? html`<span class="field-error">${error}</span>` : nothing}
        </div>
      </umb-property-layout>
    `;
  }

  private _renderRegionSelect(prefix: "billing" | "shipping") {
    const address = prefix === "billing" ? this._billingAddress : this._shippingAddress;
    const regions = prefix === "billing" ? this._billingRegions : this._shippingRegions;
    const isLoading = prefix === "billing" ? this._isLoadingBillingRegions : this._isLoadingShippingRegions;
    const updateFn = prefix === "billing" ? this._updateBillingField : this._updateShippingField;
    const hasCountry = !!address.countryCode;
    const regionLabel = localizeTerm(this, "merchelloCommon_region", "County / State");

    // Show loading state
    if (isLoading) {
      return html`
        <umb-property-layout label=${regionLabel}>
          <div slot="editor" class="region-loading">
            <uui-loader-circle></uui-loader-circle>
            <span>${localizeTerm(this, "merchelloOrders_loadingRegions", "Loading regions...")}</span>
          </div>
        </umb-property-layout>
      `;
    }

    // Show dropdown if regions exist for the country
    if (hasCountry && regions.length > 0) {
      const options: Array<{ name: string; value: string; selected?: boolean }> = [
        {
          name: localizeTerm(this, "merchelloOrders_selectRegionPlaceholder", "Select region..."),
          value: "",
          selected: !address.regionCode,
        },
      ];
      regions.forEach(r => {
        options.push({
          name: r.name,
          value: r.regionCode,
          selected: r.regionCode === address.regionCode
        });
      });

      return html`
        <umb-property-layout label=${regionLabel}>
          <uui-select
            slot="editor"
            label=${prefix === "billing"
              ? localizeTerm(this, "merchelloOrders_billingRegionLabel", "Billing county or state")
              : localizeTerm(this, "merchelloOrders_shippingRegionLabel", "Shipping county or state")}
            .options=${options}
            @change=${(e: Event) => {
              const select = e.target as HTMLSelectElement;
              const region = regions.find(r => r.regionCode === select.value);
              updateFn.call(this, "regionCode", select.value || null);
              updateFn.call(this, "countyState", (region?.name ?? select.value) || null);
            }}>
          </uui-select>
        </umb-property-layout>
      `;
    }

    // Fallback to text input when no regions or no country selected
    return this._renderAddressField(prefix, "countyState", regionLabel);
  }

  private _isAddressLookupAvailable(prefix: "billing" | "shipping"): boolean {
    if (!this._addressLookupConfig?.isEnabled) return false;

    const address = prefix === "billing" ? this._billingAddress : this._shippingAddress;
    const countryCode = address.countryCode;

    // If no country selected yet, don't show address lookup
    if (!countryCode) return false;

    // Check if country is in supported countries (if specified)
    const supportedCountries = this._addressLookupConfig.supportedCountries;
    if (supportedCountries && supportedCountries.length > 0) {
      return supportedCountries.some(
        (c) => c === "*" || c.toUpperCase() === countryCode.toUpperCase()
      );
    }

    // If no supported countries specified, assume all countries are supported
    return true;
  }

  private _handleAddressLookupInput(prefix: "billing" | "shipping", e: Event): void {
    const input = e.target as HTMLInputElement;
    if (prefix === "billing") {
      this._billingLookupQuery = input.value;
    } else {
      this._shippingLookupQuery = input.value;
    }
    const searchValue = input.value.trim();
    const requestId = prefix === "billing"
      ? ++this.#billingAddressSearchRequestId
      : ++this.#shippingAddressSearchRequestId;
    const debounceTimer = prefix === "billing"
      ? this.#billingAddressSearchDebounceTimer
      : this.#shippingAddressSearchDebounceTimer;

    // Clear previous debounce timer
    if (debounceTimer) {
      clearTimeout(debounceTimer);
    }

    const minQueryLength = this._addressLookupConfig?.minQueryLength ?? 3;
    if (searchValue.length < minQueryLength) {
      if (prefix === "billing") {
        this._isSearchingBillingAddress = false;
        this._billingAddressSuggestions = [];
        this._showBillingAddressDropdown = false;
      } else {
        this._isSearchingShippingAddress = false;
        this._shippingAddressSuggestions = [];
        this._showShippingAddressDropdown = false;
      }
      return;
    }

    const address = prefix === "billing" ? this._billingAddress : this._shippingAddress;

    // Debounce the search (300ms)
    const timer = setTimeout(async () => {
      const latestBefore = prefix === "billing"
        ? this.#billingAddressSearchRequestId
        : this.#shippingAddressSearchRequestId;
      if (!this.isConnected || requestId !== latestBefore) return;

      if (prefix === "billing") {
        this._isSearchingBillingAddress = true;
      } else {
        this._isSearchingShippingAddress = true;
      }

      const sessionId = prefix === "billing"
        ? this.#billingLookupSessionId
        : this.#shippingLookupSessionId;

      const { data, error } = await MerchelloApi.getOrderAddressLookupSuggestions({
        query: searchValue,
        countryCode: address.countryCode ?? undefined,
        limit: this._addressLookupConfig?.maxSuggestions ?? 10,
        sessionId,
      });

      const latestAfter = prefix === "billing"
        ? this.#billingAddressSearchRequestId
        : this.#shippingAddressSearchRequestId;
      if (!this.isConnected || requestId !== latestAfter) return;

      if (prefix === "billing") {
        this._isSearchingBillingAddress = false;
      } else {
        this._isSearchingShippingAddress = false;
      }

      if (error || !data?.success) {
        return;
      }

      if (prefix === "billing") {
        this._billingAddressSuggestions = data.suggestions ?? [];
        this._showBillingAddressDropdown = this._billingAddressSuggestions.length > 0;
      } else {
        this._shippingAddressSuggestions = data.suggestions ?? [];
        this._showShippingAddressDropdown = this._shippingAddressSuggestions.length > 0;
      }
    }, 300);

    if (prefix === "billing") {
      this.#billingAddressSearchDebounceTimer = timer;
    } else {
      this.#shippingAddressSearchDebounceTimer = timer;
    }
  }

  private async _selectAddressSuggestion(prefix: "billing" | "shipping", suggestion: AddressLookupSuggestionDto): Promise<void> {
    const address = prefix === "billing" ? this._billingAddress : this._shippingAddress;
    const updateFn = prefix === "billing" ? this._updateBillingField : this._updateShippingField;

    // Hide dropdown & clear query input
    if (prefix === "billing") {
      this._showBillingAddressDropdown = false;
      this._billingAddressSuggestions = [];
      this._billingLookupQuery = "";
    } else {
      this._showShippingAddressDropdown = false;
      this._shippingAddressSuggestions = [];
      this._shippingLookupQuery = "";
    }

    const sessionId = prefix === "billing"
      ? this.#billingLookupSessionId
      : this.#shippingLookupSessionId;

    // Resolve the full address
    const { data, error } = await MerchelloApi.resolveOrderAddressLookup({
      id: suggestion.id,
      countryCode: address.countryCode ?? undefined,
      sessionId,
    });

    // Rotate session token after resolution for Google Places session-based billing
    if (prefix === "billing") {
      this.#billingLookupSessionId = this._createLookupSessionId();
    } else {
      this.#shippingLookupSessionId = this._createLookupSessionId();
    }

    if (!this.isConnected) return;

    if (error || !data?.success || !data.address) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_addressLookupError", "Address Lookup Error"),
          message:
            data?.errorMessage ??
            localizeTerm(this, "merchelloOrders_failedToResolveAddress", "Failed to resolve address"),
        },
      });
      return;
    }

    // Populate address fields
    const resolved = data.address;
    if (resolved.company) updateFn.call(this, "company", resolved.company);
    if (resolved.addressOne) updateFn.call(this, "addressOne", resolved.addressOne);
    if (resolved.addressTwo) updateFn.call(this, "addressTwo", resolved.addressTwo);
    if (resolved.townCity) updateFn.call(this, "townCity", resolved.townCity);
    if (resolved.countyState) updateFn.call(this, "countyState", resolved.countyState);
    if (resolved.regionCode) updateFn.call(this, "regionCode", resolved.regionCode);
    if (resolved.postalCode) updateFn.call(this, "postalCode", resolved.postalCode);
    if (resolved.countryCode) {
      const matchedCountry = this._countries.find(
        (c) => c.code.toUpperCase() === resolved.countryCode!.toUpperCase()
      );
      updateFn.call(this, "countryCode", matchedCountry?.code ?? resolved.countryCode);
      updateFn.call(this, "country", matchedCountry?.name ?? resolved.country ?? null);
    }

    // Load regions for the country if we have a region code
    if (resolved.countryCode && resolved.regionCode) {
      await this._loadRegions(prefix, resolved.countryCode);
    }
  }

  private _handleDropdownBlur(target: "customer" | "billing" | "shipping"): void {
    if (this.#dropdownBlurTimer) {
      clearTimeout(this.#dropdownBlurTimer);
    }
    this.#dropdownBlurTimer = setTimeout(() => {
      if (target === "customer") {
        this._showCustomerDropdown = false;
      } else if (target === "billing") {
        this._showBillingAddressDropdown = false;
      } else {
        this._showShippingAddressDropdown = false;
      }
    }, 150);
  }

  private _handleDropdownKeydown(target: "customer" | "billing" | "shipping", e: KeyboardEvent): void {
    if (e.key === "Escape") {
      if (target === "customer") {
        this._showCustomerDropdown = false;
      } else if (target === "billing") {
        this._showBillingAddressDropdown = false;
      } else {
        this._showShippingAddressDropdown = false;
      }
    }
  }

  private _renderAddressLookup(prefix: "billing" | "shipping") {
    if (!this._isAddressLookupAvailable(prefix)) {
      return nothing;
    }

    const suggestions = prefix === "billing" ? this._billingAddressSuggestions : this._shippingAddressSuggestions;
    const isSearching = prefix === "billing" ? this._isSearchingBillingAddress : this._isSearchingShippingAddress;
    const showDropdown = prefix === "billing" ? this._showBillingAddressDropdown : this._showShippingAddressDropdown;
    const lookupQuery = prefix === "billing" ? this._billingLookupQuery : this._shippingLookupQuery;
    const findAddressLabel = localizeTerm(this, "merchelloOrders_findAddress", "Find address");

    return html`
      <div class="address-lookup-wrapper">
        <umb-property-layout
          label=${findAddressLabel}
          description=${localizeTerm(
            this,
            "merchelloOrders_findAddressDescription",
            "Start typing to search for an address",
          )}>
          <div slot="editor" class="search-input-wrapper">
            <uui-input
              type="text"
              label=${findAddressLabel}
              placeholder=${localizeTerm(this, "merchelloOrders_findAddressPlaceholder", "Start typing address...")}
              .value=${lookupQuery}
              @input=${(e: Event) => this._handleAddressLookupInput(prefix, e)}
              @blur=${() => this._handleDropdownBlur(prefix)}
              @keydown=${(e: KeyboardEvent) => this._handleDropdownKeydown(prefix, e)}
              @focus=${() => {
                if (suggestions.length > 0) {
                  if (prefix === "billing") {
                    this._showBillingAddressDropdown = true;
                  } else {
                    this._showShippingAddressDropdown = true;
                  }
                }
              }}>
              ${isSearching
                ? html`<uui-loader-circle slot="append"></uui-loader-circle>`
                : html`<uui-icon slot="prepend" name="icon-search"></uui-icon>`}
            </uui-input>
          </div>
        </umb-property-layout>

        ${showDropdown ? html`
          <div class="address-lookup-dropdown" role="listbox">
            ${suggestions.map((suggestion) => html`
              <button
                type="button"
                class="address-suggestion"
                @mousedown=${(e: MouseEvent) => {
                  e.preventDefault();
                  this._selectAddressSuggestion(prefix, suggestion);
                }}>
                <div class="suggestion-info">
                  <span class="suggestion-label">${suggestion.label}</span>
                  ${suggestion.description ? html`
                    <span class="suggestion-description">${suggestion.description}</span>
                  ` : nothing}
                </div>
              </button>
            `)}
          </div>
        ` : nothing}
      </div>
    `;
  }

  private _renderBillingAddressForm() {
    const searchCustomerLabel = localizeTerm(this, "merchelloOrders_searchExistingCustomer", "Search existing customer");
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloOrders_billingAddressHeadline", "Billing Address")}>
        <!-- Customer Search -->
        <div class="customer-search-wrapper">
          <umb-property-layout
            label=${searchCustomerLabel}
            description=${localizeTerm(
              this,
              "merchelloOrders_searchExistingCustomerDescription",
              "Search by email or name to auto-fill customer details",
            )}>
            <div slot="editor" class="search-input-wrapper">
              <uui-input
                ${umbFocus()}
                type="text"
                label=${searchCustomerLabel}
                placeholder=${localizeTerm(
                  this,
                  "merchelloOrders_searchExistingCustomerPlaceholder",
                  "Search by email or name...",
                )}
                @input=${this._handleCustomerSearchInput}
                @blur=${() => this._handleDropdownBlur("customer")}
                @keydown=${(e: KeyboardEvent) => this._handleDropdownKeydown("customer", e)}
                @focus=${() => {
                  if (this._customerSearchResults.length > 0) {
                    this._showCustomerDropdown = true;
                  }
                }}>
                ${this._isSearchingCustomer
                  ? html`<uui-loader-circle slot="append"></uui-loader-circle>`
                  : html`<uui-icon slot="prepend" name="icon-search"></uui-icon>`}
              </uui-input>
            </div>
          </umb-property-layout>

          ${this._showCustomerDropdown ? html`
            <div class="customer-dropdown" role="listbox">
              ${this._customerSearchResults.map((customer) => html`
                <button
                  type="button"
                  class="customer-option"
                  @mousedown=${(e: MouseEvent) => {
                    e.preventDefault();
                    this._selectCustomer(customer);
                  }}>
                  <div class="customer-info">
                    <span class="customer-name">${customer.name}</span>
                    <span class="customer-email">${customer.email}</span>
                  </div>
                </button>
              `)}
            </div>
          ` : nothing}

          ${this._selectedCustomer ? html`
            <div class="selected-customer">
              <span>
                ${localizeTerm(this, "merchelloOrders_selectedCustomerPrefix", "Selected:")}
                <strong>${this._selectedCustomer.name}</strong> (${this._selectedCustomer.email})
              </span>
              <uui-button
                compact
                look="secondary"
                label=${localizeTerm(this, "merchelloOrders_clearCustomerLabel", "Clear customer")}
                @click=${this._clearSelectedCustomer}
              >
                <uui-icon name="icon-delete"></uui-icon>
              </uui-button>
            </div>
          ` : nothing}

          ${this._creditWarning ? html`
            <div class="credit-warning credit-warning--${this._creditWarning.type}" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._creditWarning.message}</span>
            </div>
          ` : nothing}
        </div>

        <div class="address-fields">
          ${this._renderAddressField("billing", "name", localizeTerm(this, "merchelloCommon_name", "Name"), "text", true)}
          ${this._renderAddressField("billing", "email", localizeTerm(this, "merchelloCommon_email", "Email"), "email", true)}
          ${this._renderAddressField("billing", "phone", localizeTerm(this, "merchelloCommon_phone", "Phone"), "tel")}
          ${this._renderAddressField("billing", "company", localizeTerm(this, "merchelloOrders_company", "Company"))}
          ${this._renderCountrySelect("billing")}
          ${this._renderAddressLookup("billing")}
          ${this._renderAddressField("billing", "addressOne", localizeTerm(this, "merchelloOrders_addressLine1", "Address Line 1"), "text", true)}
          ${this._renderAddressField("billing", "addressTwo", localizeTerm(this, "merchelloOrders_addressLine2", "Address Line 2"))}
          ${this._renderAddressField("billing", "townCity", localizeTerm(this, "merchelloCommon_city", "Town / City"), "text", true)}
          ${this._renderRegionSelect("billing")}
          ${this._renderAddressField("billing", "postalCode", localizeTerm(this, "merchelloCommon_postcode", "Postcode"), "text", true)}
        </div>
      </uui-box>
    `;
  }

  private _renderShippingAddressForm() {
    const shipDifferentLabel = localizeTerm(this, "merchelloOrders_shipToDifferentAddress", "Ship to different address");
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloOrders_shippingAddressHeadline", "Shipping Address")}>
        <umb-property-layout
          label=${shipDifferentLabel}
          description=${localizeTerm(
            this,
            "merchelloOrders_shipToDifferentAddressDescription",
            "Enable to enter a separate shipping address",
          )}>
          <uui-toggle
            slot="editor"
            label=${shipDifferentLabel}
            .checked=${this._useShippingAddress}
            @change=${this._toggleShippingAddress}>
            <uui-visually-hidden>${shipDifferentLabel}</uui-visually-hidden>
          </uui-toggle>
        </umb-property-layout>

        ${this._useShippingAddress ? html`
          <!-- Past shipping addresses dropdown -->
          ${this._selectedCustomer && this._selectedCustomer.pastShippingAddresses.length > 0 ? html`
            <umb-property-layout
              label=${localizeTerm(this, "merchelloOrders_usePastShippingAddress", "Use a past shipping address")}
              description=${localizeTerm(
                this,
                "merchelloOrders_usePastShippingAddressDescription",
                "Select from customer's previous shipping addresses",
              )}>
              <uui-select
                slot="editor"
                label=${localizeTerm(this, "merchelloOrders_pastShippingAddressLabel", "Past shipping address")}
                .options=${this._pastShippingAddressOptions}
                @change=${(e: Event) => {
                  const raw = (e.target as HTMLSelectElement).value;
                  const index = parseInt(raw, 10);
                  if (!isNaN(index) && this._selectedCustomer) {
                    this._selectPastShippingAddress(this._selectedCustomer.pastShippingAddresses[index], raw);
                  } else {
                    this._selectedPastShippingIndex = "";
                  }
                }}>
              </uui-select>
            </umb-property-layout>
          ` : nothing}

          <div class="address-fields">
            ${this._renderAddressField("shipping", "name", localizeTerm(this, "merchelloCommon_name", "Name"), "text", true)}
            ${this._renderAddressField("shipping", "phone", localizeTerm(this, "merchelloCommon_phone", "Phone"), "tel")}
            ${this._renderAddressField("shipping", "company", localizeTerm(this, "merchelloOrders_company", "Company"))}
            ${this._renderCountrySelect("shipping")}
            ${this._renderAddressLookup("shipping")}
            ${this._renderAddressField("shipping", "addressOne", localizeTerm(this, "merchelloOrders_addressLine1", "Address Line 1"), "text", true)}
            ${this._renderAddressField("shipping", "addressTwo", localizeTerm(this, "merchelloOrders_addressLine2", "Address Line 2"))}
            ${this._renderAddressField("shipping", "townCity", localizeTerm(this, "merchelloCommon_city", "Town / City"), "text", true)}
            ${this._renderRegionSelect("shipping")}
            ${this._renderAddressField("shipping", "postalCode", localizeTerm(this, "merchelloCommon_postcode", "Postcode"), "text", true)}
          </div>
        ` : nothing}
      </uui-box>
    `;
  }

  override render() {
    const createOrderHeadline = localizeTerm(this, "merchelloOrders_createOrderHeadline", "Create Order");
    if (this._isLoading) {
      return html`<umb-body-layout headline=${createOrderHeadline}>${this._renderLoading()}</umb-body-layout>`;
    }

    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const createAndEditLabel = localizeTerm(this, "merchelloOrders_createAndEdit", "Create & Edit");

    return html`
      <umb-body-layout headline=${createOrderHeadline}>
        <div id="main">
          ${this.#missingChoices.render()}

          <!-- Info banner -->
          <div class="info-banner">
            <uui-icon name="icon-info"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloOrders_quickStart", "Quick start")}</strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloOrders_createOrderQuickStartDescription",
                  "Enter customer details and click Create & Edit. You'll then be able to add products, discounts, and configure shipping in the full order editor.",
                )}
              </p>
            </div>
          </div>

          ${this._renderBillingAddressForm()}
          ${this._renderShippingAddressForm()}

          ${this._errorMessage ? html`
            <div class="error-message">
              <uui-icon name="icon-alert"></uui-icon>
              ${this._errorMessage}
            </div>
          ` : nothing}
        </div>

        <div slot="actions">
          <uui-button
            label=${cancelLabel}
            look="secondary"
            @click=${this._handleCancel}
            ?disabled=${this._isSaving}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            label=${createAndEditLabel}
            look="primary"
            color="positive"
            @click=${this._handleSave}
            ?disabled=${this._isSaving}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : createAndEditLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .loading {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-2);
      gap: var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
    }

    h3 {
      margin: 0 0 var(--uui-size-space-4) 0;
      font-size: 1rem;
      font-weight: 600;
    }

    /* Box styling */
    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    /* Property layout adjustments for modal context */
    umb-property-layout {
      --umb-property-layout-label-width: 180px;
    }

    umb-property-layout:first-child {
      padding-top: 0;
    }

    umb-property-layout:last-child {
      padding-bottom: 0;
    }

    umb-property-layout uui-input,
    umb-property-layout uui-select {
      width: 100%;
    }

    /* Address Fields Container */
    .address-fields {
      display: flex;
      flex-direction: column;
    }

    /* Customer Search */
    .customer-search-wrapper {
      position: relative;
      margin-bottom: var(--uui-size-space-4);
    }

    .search-input-wrapper {
      position: relative;
    }

    .search-input-wrapper uui-icon[slot="prepend"] {
      margin-inline-start: 2px;
    }

    .customer-dropdown {
      position: absolute;
      top: 100%;
      left: 0;
      right: 0;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-3);
      z-index: 100;
      max-height: 200px;
      overflow-y: auto;
    }

    .customer-option {
      display: block;
      width: 100%;
      padding: var(--uui-size-space-3);
      background: none;
      border: none;
      border-bottom: 1px solid var(--uui-color-border);
      cursor: pointer;
      text-align: start;
    }

    .customer-option:last-child {
      border-bottom: none;
    }

    .customer-option:hover {
      background: var(--uui-color-surface-alt);
    }

    .customer-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .customer-name {
      font-weight: 500;
    }

    .customer-email {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .selected-customer {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      margin-top: var(--uui-size-space-2);
    }

    /* Address Lookup */
    .address-lookup-wrapper {
      position: relative;
    }

    .address-lookup-dropdown {
      position: absolute;
      top: 100%;
      left: 0;
      right: 0;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-3);
      z-index: 100;
      max-height: 250px;
      overflow-y: auto;
    }

    .address-suggestion {
      display: block;
      width: 100%;
      padding: var(--uui-size-space-3);
      background: none;
      border: none;
      border-bottom: 1px solid var(--uui-color-border);
      cursor: pointer;
      text-align: start;
    }

    .address-suggestion:last-child {
      border-bottom: none;
    }

    .address-suggestion:hover {
      background: var(--uui-color-surface-alt);
    }

    .suggestion-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .suggestion-label {
      font-weight: 500;
    }

    .suggestion-description {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    /* Region Loading */
    .region-loading {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    /* Info Banner */
    .info-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      border-inline-start: 3px solid var(--uui-color-interactive);
    }

    .info-banner uui-icon {
      color: var(--uui-color-interactive);
      flex-shrink: 0;
      font-size: 1.25rem;
    }

    .info-banner strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
    }

    .info-banner p {
      margin: 0;
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    /* Error Message */
    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    /* Credit Warning Banners */
    .credit-warning {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      margin-top: var(--uui-size-space-3);
      font-size: 0.875rem;
    }

    .credit-warning uui-icon {
      flex-shrink: 0;
    }

    .field-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      width: 100%;
    }

    .field-error {
      font-size: 0.75rem;
      color: var(--uui-color-danger);
    }

    .credit-warning--warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
      --uui-icon-color: #fff;
    }

    .credit-warning--danger {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      --uui-icon-color: var(--uui-color-danger-contrast);
    }
  `,
  ];
}

export default MerchelloCreateOrderModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-create-order-modal": MerchelloCreateOrderModalElement;
  }
}

