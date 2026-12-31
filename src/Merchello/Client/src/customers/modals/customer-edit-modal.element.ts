import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { CustomerAddressDto } from "@customers/types/customer.types.js";
import { MarketingOptInLevel } from "@customers/types/customer.types.js";
import {
  formatMarketingConsentSource,
  getMarketingStatusMeta,
  isPendingMarketingConfirmation,
} from "@customers/utils/marketing-consent.utils.js";
import { getCustomerDeleteWarnings, showCustomerDeleteWarnings } from "@customers/utils/customer-delete.utils.js";
import type { ConfiguredLanguageDto } from "@localization/types/localization.types.js";
import type { CountryInfo, SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import type { SelectOption } from "@shared/types/index.js";
import type { SubscriptionListItemDto } from "@subscriptions/types/subscription.types.js";
import { normalizeSubscriptionStatus } from "@subscriptions/types/subscription.types.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import type { CustomerEditModalData, CustomerEditModalValue } from "@customers/modals/customer-edit-modal.token.js";
import { MERCHELLO_CUSTOMER_DSAR_MODAL } from "@customers/modals/customer-dsar-modal.token.js";
import { MERCHELLO_CUSTOMER_ERASE_MODAL } from "@customers/modals/customer-erase-modal.token.js";
import { MERCHELLO_CUSTOMER_MERGE_MODAL } from "@customers/modals/customer-merge-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import { getCurrencyCode } from "@api/store-settings.js";
import { formatCalendarDay, formatDateTime, getCurrencyStep } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";
import "@umbraco-cms/backoffice/member";
import "@shared/components/tag-input.element.js";
import "@shared/components/actions-dropdown.element.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

const CUSTOMER_EDIT_FORM_ID = "MerchelloCustomerEditForm";

const POSTAL_CODE_OPTIONAL_COUNTRIES = new Set([
  "AE", "AG", "AO", "AW", "BF", "BI", "BJ", "BO", "BQ", "BS", "BW", "BZ",
  "CD", "CF", "CG", "CI", "CM", "CW", "DJ", "DM", "ER", "FJ", "GA", "GD",
  "GH", "GM", "GQ", "GY", "HK", "IE", "JM", "KI", "KM", "KN", "KP", "KW",
  "LC", "LY", "ML", "MO", "MR", "MS", "MU", "MW", "NR", "NU", "PA", "QA",
  "RW", "SB", "SC", "SL", "SO", "SR", "ST", "SX", "SY", "TD", "TG", "TK",
  "TL", "TO", "TT", "TV", "UG", "VU", "YE", "ZW",
]);

interface CustomerAddressFormState {
  label: string;
  addressType: number;
  isDefault: boolean;
  name: string;
  company: string;
  addressOne: string;
  addressTwo: string;
  townCity: string;
  countyState: string;
  regionCode: string;
  postalCode: string;
  country: string;
  countryCode: string;
  phone: string;
}

function createEmptyCustomerAddressForm(defaultName = "", defaultPhone = ""): CustomerAddressFormState {
  return {
    label: "",
    addressType: 3,
    isDefault: false,
    name: defaultName,
    company: "",
    addressOne: "",
    addressTwo: "",
    townCity: "",
    countyState: "",
    regionCode: "",
    postalCode: "",
    country: "",
    countryCode: "",
    phone: defaultPhone,
  };
}

@customElement("merchello-customer-edit-modal")
export class MerchelloCustomerEditModalElement extends UmbModalBaseElement<
  CustomerEditModalData,
  CustomerEditModalValue
> {
  @state() private _email = "";
  @state() private _firstName = "";
  @state() private _lastName = "";
  @state() private _phone = "";
  @state() private _notes = "";
  @state() private _taxExempt = false;
  @state() private _taxExemptionNumber = "";
  @state() private _originalTaxExemptionNumber = "";
  @state() private _preferredCulture = "";
  @state() private _originalPreferredCulture = "";
  @state() private _configuredLanguages: ConfiguredLanguageDto[] = [];
  @state() private _addresses: CustomerAddressDto[] = [];
  @state() private _isLoadingAddresses = false;
  @state() private _addressesLoadError: string | null = null;
  @state() private _addressActionError: string | null = null;
  @state() private _showAddressForm = false;
  @state() private _editingAddressId: string | null = null;
  @state() private _addressForm: CustomerAddressFormState = createEmptyCustomerAddressForm();
  @state() private _addressFormError: string | null = null;
  @state() private _isSavingAddress = false;
  @state() private _busyAddressId: string | null = null;
  @state() private _countries: CountryInfo[] = [];
  @state() private _addressRegions: SubdivisionInfo[] = [];
  @state() private _subscriptions: SubscriptionListItemDto[] = [];
  @state() private _isLoadingSubscriptions = false;
  @state() private _memberKey = "";
  @state() private _originalMemberKey = "";
  @state() private _tags: string[] = [];
  @state() private _allTags: string[] = [];
  @state() private _isFlagged = false;
  @state() private _acceptsMarketing = false;
  @state() private _originalAcceptsMarketing = false;
  @state() private _marketingOptInLevel: MarketingOptInLevel | number | string | undefined = undefined;
  @state() private _marketingConsentSource: string | null = null;
  @state() private _acceptsMarketingUpdatedAtUtc: string | null = null;
  @state() private _isResendingConfirmation = false;
  @state() private _isCancellingPendingMarketing = false;
  @state() private _hasAccountTerms = false;
  @state() private _paymentTermsDays = "";
  @state() private _originalPaymentTermsDays = "";
  @state() private _creditLimit = "";
  @state() private _originalCreditLimit = "";
  @state() private _isSaving = false;
  @state() private _isDeleting = false;
  @state() private _errors: Record<string, string> = {};
  @state() private _canWriteCustomers = false;
  @state() private _canExportCustomers = false;
  @state() private _canEraseCustomers = false;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #unsubscribePermissions?: () => void;
  #addressRegionsRequestId = 0;
  #missingChoices = new MerchelloMissingChoicesController(this);
  #missingAddressChoices = new MerchelloMissingChoicesController(this);
  #addressesLoadRequestId = 0;
  #initialAddressFormSnapshot = "";
  #regionsCache = new Map<string, SubdivisionInfo[]>();

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  private get _isEditMode(): boolean {
    return Boolean(this.data?.customer?.id);
  }

  private get _isAnonymized(): boolean {
    return Boolean(this.data?.customer?.isAnonymized);
  }

  private get _isReadOnly(): boolean {
    return this._isAnonymized || !this._canWriteCustomers;
  }

  private _syncPermissions(): void {
    this._canWriteCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersWrite);
    this._canExportCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersExport);
    this._canEraseCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersErase);
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._syncPermissions();
    this.#unsubscribePermissions = subscribePermissions(() => {
      this._syncPermissions();
    });
    void getCurrentUserPermissions().then(() => {
      if (this.#isConnected) {
        this._syncPermissions();
      }
    });

    if (this.data?.customer) {
      this._email = this.data.customer.email ?? "";
      this._firstName = this.data.customer.firstName ?? "";
      this._lastName = this.data.customer.lastName ?? "";
      this._phone = this.data.customer.phone ?? "";
      this._notes = this.data.customer.notes ?? "";
      this._taxExempt = this.data.customer.taxExempt ?? false;
      this._taxExemptionNumber = this.data.customer.taxExemptionNumber ?? "";
      this._originalTaxExemptionNumber = this._taxExemptionNumber;
      this._preferredCulture = this.data.customer.preferredCulture ?? "";
      this._originalPreferredCulture = this._preferredCulture;
      this._memberKey = this.data.customer.memberKey ?? "";
      this._originalMemberKey = this.data.customer.memberKey ?? "";
      this._tags = this.data.customer.tags ?? [];
      this._isFlagged = this.data.customer.isFlagged ?? false;
      this._acceptsMarketing = this.data.customer.acceptsMarketing ?? false;
      this._originalAcceptsMarketing = this._acceptsMarketing;
      this._marketingOptInLevel = this.data.customer.marketingOptInLevel;
      this._marketingConsentSource = this.data.customer.marketingConsentSource ?? null;
      this._acceptsMarketingUpdatedAtUtc = this.data.customer.acceptsMarketingUpdatedAtUtc ?? null;
      this._hasAccountTerms = this.data.customer.hasAccountTerms ?? false;
      this._paymentTermsDays = this.data.customer.paymentTermsDays?.toString() ?? "";
      this._originalPaymentTermsDays = this._paymentTermsDays;
      this._creditLimit = this.data.customer.creditLimit?.toString() ?? "";
      this._originalCreditLimit = this._creditLimit;
    }

    this._loadAllTags();
    this._loadConfiguredLanguages();
    if (this._isEditMode) {
      this._loadAddresses();
      this._loadSubscriptions();
    }
  }

  protected override firstUpdated(): void {
    requestAnimationFrame(() => {
      if (!this._isReadOnly) {
        const emailInput = this.renderRoot.querySelector<HTMLElement>("#customer-email");
        emailInput?.focus();
      }
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#unsubscribePermissions?.();
    this.#unsubscribePermissions = undefined;
  }

  private async _loadAllTags(): Promise<void> {
    const { data, error } = await MerchelloApi.getAllCustomerTags();
    if (!this.#isConnected) return;
    this.#missingChoices.report("tags", error, () => this._loadAllTags());
    this._allTags = data ?? [];
  }

  private async _loadConfiguredLanguages(): Promise<void> {
    if (typeof MerchelloApi.getConfiguredLanguages !== "function") return;
    const { data, error } = await MerchelloApi.getConfiguredLanguages();
    if (!this.#isConnected) return;
    this.#missingChoices.report("languages", error, () => this._loadConfiguredLanguages());
    if (!data) return;
    this._configuredLanguages = data.languages ?? [];
  }

  private async _ensureCountriesLoaded(): Promise<void> {
    if (this._countries.length > 0 || typeof MerchelloApi.getLocalityCountries !== "function") return;
    const { data, error } = await MerchelloApi.getLocalityCountries();
    if (!this.#isConnected) return;
    this.#missingAddressChoices.report("countries", error, () => this._ensureCountriesLoaded());
    if (!data) return;
    this._countries = data;
  }

  private async _loadAddressRegions(countryCode: string): Promise<void> {
    const code = countryCode.trim().toUpperCase();
    const requestId = ++this.#addressRegionsRequestId;
    if (!code || typeof MerchelloApi.getLocalityRegions !== "function") {
      this._addressRegions = [];
      return;
    }

    const cached = this.#regionsCache.get(code);
    if (cached) {
      this._addressRegions = cached;
      return;
    }

    const { data, error } = await MerchelloApi.getLocalityRegions(code);
    if (!this.#isConnected || requestId !== this.#addressRegionsRequestId) return;
    this.#missingAddressChoices.report("regions", error, () => this._loadAddressRegions(code));
    const regions = data ?? [];
    if (data) this.#regionsCache.set(code, data);
    this._addressRegions = regions;
  }

  private _serializeAddressForm(form: CustomerAddressFormState): string {
    return JSON.stringify(form);
  }

  private _hasUnsavedAddressEdits(): boolean {
    return (
      this._showAddressForm &&
      this._serializeAddressForm(this._addressForm) !== this.#initialAddressFormSnapshot
    );
  }

  private _isPostalCodeOptional(countryCode: string): boolean {
    const normalized = countryCode.trim().toUpperCase();
    return Boolean(normalized) && POSTAL_CODE_OPTIONAL_COUNTRIES.has(normalized);
  }

  private _openAddAddressForm(): void {
    if (this._showAddressForm) return;
    const defaultName = [this._firstName, this._lastName].filter(Boolean).join(" ").trim();
    const initialForm = createEmptyCustomerAddressForm(defaultName, this._phone);
    this._editingAddressId = null;
    this._addressForm = initialForm;
    this.#initialAddressFormSnapshot = this._serializeAddressForm(initialForm);
    this._addressFormError = null;
    this._addressActionError = null;
    this.#addressRegionsRequestId++;
    this._addressRegions = [];
    this._showAddressForm = true;
    void this._ensureCountriesLoaded();
  }

  private _openEditAddressForm(addr: CustomerAddressDto): void {
    const initialForm: CustomerAddressFormState = {
      label: addr.label ?? "",
      addressType: addr.addressType ?? 3,
      isDefault: Boolean(addr.isDefault),
      name: addr.name ?? "",
      company: addr.company ?? "",
      addressOne: addr.addressOne ?? "",
      addressTwo: addr.addressTwo ?? "",
      townCity: addr.townCity ?? "",
      countyState: addr.countyState ?? "",
      regionCode: addr.regionCode ?? "",
      postalCode: addr.postalCode ?? "",
      country: addr.country ?? "",
      countryCode: addr.countryCode ?? "",
      phone: addr.phone ?? "",
    };
    this._editingAddressId = addr.id;
    this._addressForm = initialForm;
    this.#initialAddressFormSnapshot = this._serializeAddressForm(initialForm);
    this._addressFormError = null;
    this._addressActionError = null;
    this.#addressRegionsRequestId++;
    this._addressRegions = [];
    this._showAddressForm = true;
    void this._ensureCountriesLoaded();
    if (addr.countryCode) {
      void this._loadAddressRegions(addr.countryCode);
    }
  }

  private _closeAddressForm(): void {
    this._showAddressForm = false;
    this._editingAddressId = null;
    this._addressFormError = null;
    this.#initialAddressFormSnapshot = "";
  }

  private _handleAddressEditorKeydown(e: KeyboardEvent): void {
    if (e.key !== "Enter") return;
    const target = e.target as HTMLElement | null;
    const tag = target?.tagName?.toUpperCase() ?? "";
    if (tag === "UUI-BUTTON" || tag === "BUTTON" || tag === "TEXTAREA" || tag === "UUI-TEXTAREA") {
      return;
    }
    e.preventDefault();
    e.stopPropagation();
    void this._handleSaveAddress();
  }

  private _updateAddressForm(patch: Partial<CustomerAddressFormState>): void {
    this._addressForm = { ...this._addressForm, ...patch };
    if (this._addressFormError) {
      this._addressFormError = null;
    }
  }

  private _handleAddressCountryChange(countryCode: string): void {
    const normalized = countryCode.trim().toUpperCase();
    const match = this._countries.find((c) => c.code.toUpperCase() === normalized);
    this._updateAddressForm({
      countryCode: normalized,
      country: match?.name ?? normalized,
      regionCode: "",
      countyState: "",
    });
    void this._loadAddressRegions(normalized);
  }

  private _handleAddressRegionChange(regionCode: string): void {
    const match = this._addressRegions.find((r) => r.regionCode === regionCode);
    this._updateAddressForm({
      regionCode,
      countyState: match?.name ?? regionCode,
    });
  }

  private async _handleSaveAddress(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || this._isReadOnly || this._isSavingAddress) return;

    const form = this._addressForm;
    const countryCode = form.countryCode.trim().toUpperCase();
    const postalOptional = this._isPostalCodeOptional(countryCode);
    if (
      !form.name.trim() ||
      !form.addressOne.trim() ||
      !form.townCity.trim() ||
      !countryCode ||
      (!postalOptional && !form.postalCode.trim())
    ) {
      this._addressFormError = postalOptional
        ? localizeTerm(
            this,
            "merchelloCustomers_addressRequiredFieldsNoPostalError",
            "Name, street address, town/city, and country are required.",
          )
        : localizeTerm(
            this,
            "merchelloCustomers_addressRequiredFieldsError",
            "Name, street address, town/city, postcode, and country are required.",
          );
      return;
    }

    const matchedCountry = this._countries.find((c) => c.code.toUpperCase() === countryCode)?.name;
    const isEditing = Boolean(this._editingAddressId);
    const payload = isEditing
      ? {
          // Send empty string "" on update so cleared optional fields and cleared regions persist cleanly
          label: form.label.trim(),
          addressType: form.addressType,
          isDefault: form.isDefault,
          name: form.name.trim(),
          company: form.company.trim(),
          addressOne: form.addressOne.trim(),
          addressTwo: form.addressTwo.trim(),
          townCity: form.townCity.trim(),
          countyState: form.countyState.trim(),
          regionCode: form.regionCode.trim().toUpperCase(),
          postalCode: form.postalCode.trim(),
          country: form.country.trim() || matchedCountry || countryCode,
          countryCode,
          phone: form.phone.trim(),
        }
      : {
          label: form.label.trim() || null,
          addressType: form.addressType,
          isDefault: form.isDefault,
          name: form.name.trim(),
          company: form.company.trim() || null,
          addressOne: form.addressOne.trim(),
          addressTwo: form.addressTwo.trim() || null,
          townCity: form.townCity.trim(),
          countyState: form.countyState.trim() || null,
          regionCode: form.regionCode.trim().toUpperCase() || null,
          postalCode: form.postalCode.trim(),
          country: form.country.trim() || matchedCountry || countryCode,
          countryCode,
          phone: form.phone.trim() || null,
        };

    this._isSavingAddress = true;
    this._addressFormError = null;
    this._addressActionError = null;
    try {
      const { error } = this._editingAddressId
        ? await MerchelloApi.updateCustomerAddress(customerId, this._editingAddressId, payload)
        : await MerchelloApi.createCustomerAddress(customerId, payload);
      if (!this.#isConnected) return;
      if (error) {
        this._addressFormError = error.message;
        return;
      }
      this._closeAddressForm();
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_addressSavedHeadline", "Address saved"),
          message: isEditing
            ? localizeTerm(this, "merchelloCustomers_addressUpdatedMessage", "Saved address updated.")
            : localizeTerm(this, "merchelloCustomers_addressAddedMessage", "Saved address added."),
        },
      });
      await this._loadAddresses();
    } finally {
      if (this.#isConnected) {
        this._isSavingAddress = false;
      }
    }
  }

  private async _handleSetDefaultAddress(addr: CustomerAddressDto): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || this._isReadOnly || this._busyAddressId) return;

    this._busyAddressId = addr.id;
    this._addressActionError = null;
    try {
      const { error } = await MerchelloApi.updateCustomerAddress(customerId, addr.id, {
        addressType: addr.addressType,
        isDefault: true,
      });
      if (!this.#isConnected) return;
      if (error) {
        this._addressActionError = error.message;
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_addressSavedHeadline", "Address saved"),
          message: localizeTerm(this, "merchelloCustomers_addressDefaultUpdatedMessage", "Default address updated."),
        },
      });
      await this._loadAddresses();
    } finally {
      if (this.#isConnected) {
        this._busyAddressId = null;
      }
    }
  }

  private async _handleDeleteAddress(addr: CustomerAddressDto): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || this._isReadOnly || this._busyAddressId) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_deleteAddressHeadline", "Delete address"),
          content: localizeTerm(
            this,
            "merchelloCustomers_deleteAddressConfirmMessage",
            "Delete %0%? This saved address will be permanently removed.",
            addr.label || addr.addressOne || this._getAddressTypeLabel(addr.addressTypeLabel, addr.addressType),
          ),
          confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
          color: "danger",
        },
      });

      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    if (!this.#isConnected) return;
    this._busyAddressId = addr.id;
    this._addressActionError = null;
    try {
      const { error } = await MerchelloApi.deleteCustomerAddress(customerId, addr.id);
      if (!this.#isConnected) return;
      if (error) {
        this._addressActionError = error.message;
        return;
      }
      if (this._editingAddressId === addr.id) {
        this._closeAddressForm();
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_addressDeletedHeadline", "Address deleted"),
          message: localizeTerm(this, "merchelloCustomers_addressDeletedMessage", "Saved address removed."),
        },
      });
      await this._loadAddresses();
    } finally {
      if (this.#isConnected) {
        this._busyAddressId = null;
      }
    }
  }

  private async _loadAddresses(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId) return;
    const requestId = ++this.#addressesLoadRequestId;
    this._isLoadingAddresses = true;
    this._addressesLoadError = null;
    const { data, error } = await MerchelloApi.getCustomerAddresses(customerId);
    if (!this.#isConnected || requestId !== this.#addressesLoadRequestId) return;
    this._isLoadingAddresses = false;
    if (error) {
      this._addressesLoadError =
        error.message ||
        localizeTerm(this, "merchelloCustomers_failedToLoadAddresses", "Failed to load saved addresses.");
      return;
    }
    this._addresses = data ?? [];
  }

  private async _loadSubscriptions(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId) return;
    this._isLoadingSubscriptions = true;
    const { data } = await MerchelloApi.getSubscriptions({ customerId, page: 1, pageSize: 20 });
    if (!this.#isConnected) return;
    this._subscriptions = data?.items ?? [];
    this._isLoadingSubscriptions = false;
  }

  private _validateEmail(email: string): boolean {
    if (!email.trim()) return false;
    const emailRegex = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
    return emailRegex.test(email);
  }

  private _clearFieldError(field: string): void {
    if (!this._errors[field]) return;
    const { [field]: _fieldError, ...rest } = this._errors;
    this._errors = rest;
  }

  private _validateBusinessRules(): boolean {
    const errors: Record<string, string> = {};

    if (!this._validateEmail(this._email)) {
      errors.email = localizeTerm(this, "merchelloCustomers_validEmailRequired", "Enter a valid email address.");
    }

    if (this._hasAccountTerms && this._paymentTermsDays) {
      const terms = Number(this._paymentTermsDays);
      const isWholeNumber = /^\d+$/.test(this._paymentTermsDays);
      if (!isWholeNumber || !Number.isFinite(terms) || terms < 1 || terms > 365) {
        errors.paymentTermsDays = localizeTerm(
          this,
          "merchelloCustomers_paymentTermsValidation",
          "Payment terms must be a whole number from 1 to 365.",
        );
      }
    }

    if (this._hasAccountTerms && this._creditLimit) {
      const limit = Number(this._creditLimit);
      if (!Number.isFinite(limit) || limit < 0) {
        errors.creditLimit = localizeTerm(
          this,
          "merchelloCustomers_creditLimitValidation",
          "Credit limit must be zero or greater.",
        );
      }
    }

    this._errors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _confirmDiscardUnsavedAddressIfOpen(): Promise<boolean> {
    if (!this._hasUnsavedAddressEdits()) return true;

    if (!this.#modalManager) {
      this._addressFormError = localizeTerm(
        this,
        "merchelloCustomers_unsavedAddressConfirmMessage",
        "You have unsaved edits in the inline address form. Discard them and continue?",
      );
      this.renderRoot.querySelector(".address-editor")?.scrollIntoView({ behavior: "smooth", block: "center" });
      return false;
    }

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_unsavedAddressConfirmHeadline", "Unsaved address changes"),
        content: localizeTerm(
          this,
          "merchelloCustomers_unsavedAddressConfirmMessage",
          "You have unsaved edits in the inline address form. Discard them and continue?",
        ),
        confirmLabel: localizeTerm(this, "merchelloCustomers_unsavedAddressDiscardContinue", "Discard address & continue"),
        color: "warning",
      },
    });

    try {
      await confirmModal.onSubmit();
      return true;
    } catch {
      this.renderRoot.querySelector(".address-editor")?.scrollIntoView({ behavior: "smooth", block: "center" });
      return false;
    }
  }

  private async _handleSave(): Promise<void> {
    if (this._isReadOnly) return;
    if (!(await this._confirmDiscardUnsavedAddressIfOpen())) return;
    if (!this._validateBusinessRules()) return;

    this._isSaving = true;

    const customerId = this.data?.customer?.id;
    if (!customerId) {
      const paymentTermsDays = this._hasAccountTerms && this._paymentTermsDays
        ? Number.parseInt(this._paymentTermsDays, 10)
        : null;
      const creditLimit = this._hasAccountTerms && this._creditLimit
        ? Number.parseFloat(this._creditLimit)
        : null;
      const taxExemptionNumber = this._taxExempt && this._taxExemptionNumber.trim()
        ? this._taxExemptionNumber.trim()
        : null;

      const { data, error } = await MerchelloApi.createCustomer({
        email: this._email.trim(),
        firstName: this._firstName.trim() || null,
        lastName: this._lastName.trim() || null,
        phone: this._phone.trim() || null,
        notes: this._notes.trim() || null,
        taxExempt: this._taxExempt,
        taxExemptionNumber,
        preferredCulture: this._preferredCulture.trim() || null,
        memberKey: this._memberKey || null,
        tags: this._tags,
        isFlagged: this._isFlagged,
        acceptsMarketing: this._acceptsMarketing,
        hasAccountTerms: this._hasAccountTerms,
        paymentTermsDays,
        creditLimit,
      });

      this._isSaving = false;

      if (error) {
        this._errors = { general: error.message };
        return;
      }

      this.value = { customer: data, isCreated: true };
      this.modalContext?.submit();
      return;
    }

    const memberKeyChanged = this._memberKey !== this._originalMemberKey;
    const clearMemberKey = memberKeyChanged && !this._memberKey;

    const paymentTermsChanged = this._paymentTermsDays !== this._originalPaymentTermsDays;
    const clearPaymentTermsDays = (paymentTermsChanged && !this._paymentTermsDays) || !this._hasAccountTerms;
    const paymentTermsDays = this._hasAccountTerms && paymentTermsChanged && this._paymentTermsDays
      ? Number.parseInt(this._paymentTermsDays, 10)
      : undefined;

    const creditLimitChanged = this._creditLimit !== this._originalCreditLimit;
    const clearCreditLimit = (creditLimitChanged && !this._creditLimit) || !this._hasAccountTerms;
    const creditLimit = this._hasAccountTerms && creditLimitChanged && this._creditLimit
      ? Number.parseFloat(this._creditLimit)
      : undefined;

    const trimmedTaxExemptionNumber = this._taxExemptionNumber.trim();
    const taxExemptionNumberChanged = trimmedTaxExemptionNumber !== this._originalTaxExemptionNumber.trim();
    const clearTaxExemptionNumber = (taxExemptionNumberChanged && !trimmedTaxExemptionNumber) || !this._taxExempt;
    const taxExemptionNumber = this._taxExempt && taxExemptionNumberChanged && trimmedTaxExemptionNumber
      ? trimmedTaxExemptionNumber
      : undefined;

    const trimmedPreferredCulture = this._preferredCulture.trim();
    const preferredCultureChanged = trimmedPreferredCulture !== this._originalPreferredCulture.trim();
    const clearPreferredCulture = preferredCultureChanged && !trimmedPreferredCulture;
    const preferredCulture = preferredCultureChanged && trimmedPreferredCulture
      ? trimmedPreferredCulture
      : undefined;

    const acceptsMarketingChanged = this._acceptsMarketing !== this._originalAcceptsMarketing;
    const { data, error } = await MerchelloApi.updateCustomer(customerId, {
      email: this._email.trim(),
      firstName: this._firstName.trim() || null,
      lastName: this._lastName.trim() || null,
      phone: this._phone.trim() || null,
      notes: this._notes.trim() || null,
      taxExempt: this._taxExempt,
      taxExemptionNumber,
      clearTaxExemptionNumber,
      preferredCulture,
      clearPreferredCulture,
      memberKey: memberKeyChanged && this._memberKey ? this._memberKey : undefined,
      clearMemberKey,
      tags: this._tags,
      isFlagged: this._isFlagged,
      ...(acceptsMarketingChanged ? { acceptsMarketing: this._acceptsMarketing } : {}),
      hasAccountTerms: this._hasAccountTerms,
      paymentTermsDays,
      clearPaymentTermsDays,
      creditLimit,
      clearCreditLimit,
    });

    this._isSaving = false;

    if (error) {
      this._errors = { general: error.message };
      return;
    }

    this.value = { customer: data, isUpdated: true };
    this.modalContext?.submit();
  }

  private async _openDsarModal(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_DSAR_MODAL, {
      data: { customer },
    });
    await modal.onSubmit().catch(() => undefined);
  }

  private async _openMergeModal(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_MERGE_MODAL, {
      data: { sourceCustomer: customer },
    });
    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isMerged) {
      this.value = { customer: result.result?.targetCustomer, isMerged: true };
      this.modalContext?.submit();
    }
  }

  private async _openEraseModal(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_ERASE_MODAL, {
      data: { customer },
    });
    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isErased) {
      this.value = { isErased: true };
      this.modalContext?.submit();
    }
  }

  private async _handleDeleteCustomer(): Promise<void> {
    const customer = this.data?.customer;
    if (!customer || !this.#modalManager || this._isDeleting) return;

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer"),
        content: localizeTerm(
          this,
          "merchelloCustomers_deleteCustomerConfirmMessage",
          "Permanently delete %0%? This revokes any saved payment methods and removes the customer record. Customers with orders or financial history cannot be hard-deleted and must use GDPR Anonymisation instead.",
          customer.email,
        ),
        confirmLabel: localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer"),
        color: "danger",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }

    if (!this.#isConnected) return;
    this._isDeleting = true;
    const { data, error } = await MerchelloApi.deleteCustomer(customer.id);
    if (!this.#isConnected) return;

    if (error) {
      this._isDeleting = false;
      this._errors = { general: error.message };
      return;
    }

    const warnings = getCustomerDeleteWarnings(data);
    if (warnings.length > 0) {
      await showCustomerDeleteWarnings(this, this.#modalManager, warnings);
      if (!this.#isConnected) return;
    }

    this._isDeleting = false;

    this.value = { isDeleted: true };
    this.modalContext?.submit();
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();

    const form = e.currentTarget as HTMLFormElement;
    if (!form.checkValidity()) {
      form.reportValidity();
      return;
    }

    await this._handleSave();
  }

  private async _handleCancel(): Promise<void> {
    if (!(await this._confirmDiscardUnsavedAddressIfOpen())) return;
    this.modalContext?.reject();
  }

  private _handleMemberChange(e: Event): void {
    const target = e.target as HTMLElement & { value?: string };
    this._memberKey = target.value ?? "";
  }

  private _getAddressTypeLabel(addressTypeLabel: string | null | undefined, addressType?: number): string {
    const normalized = (addressTypeLabel ?? "").trim().toLowerCase();
    if (normalized === "billing" || (!normalized && addressType === 1)) {
      return localizeTerm(this, "merchelloCustomers_addressTypeBilling", "Billing");
    }
    if (normalized === "shipping" || (!normalized && addressType === 2)) {
      return localizeTerm(this, "merchelloCustomers_addressTypeShipping", "Shipping");
    }
    if (normalized === "both" || (!normalized && addressType === 3)) {
      return localizeTerm(this, "merchelloCustomers_addressTypeBoth", "Billing & shipping");
    }
    return addressTypeLabel || localizeTerm(this, "merchelloCommon_address", "Address");
  }

  private async _handleResendMarketingConfirmation(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || this._isResendingConfirmation || this._isReadOnly) return;

    this._isResendingConfirmation = true;
    this._errors = {};

    const { data, error } = await MerchelloApi.resendMarketingConfirmation(customerId);
    if (!this.#isConnected) return;
    this._isResendingConfirmation = false;

    if (error) {
      this._errors = {
        general:
          error.message ||
          localizeTerm(
            this,
            "merchelloCustomers_marketingConfirmationResendFailed",
            "Failed to resend marketing confirmation email.",
          ),
      };
      return;
    }

    if (data) {
      this._acceptsMarketing = data.acceptsMarketing ?? false;
      this._originalAcceptsMarketing = this._acceptsMarketing;
      this._marketingOptInLevel = data.marketingOptInLevel;
      this._marketingConsentSource = data.marketingConsentSource ?? null;
      this._acceptsMarketingUpdatedAtUtc = data.acceptsMarketingUpdatedAtUtc ?? null;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloCustomers_marketingConfirmationResentHeadline",
          "Confirmation email sent",
        ),
        message: localizeTerm(
          this,
          "merchelloCustomers_marketingConfirmationResentMessage",
          "A new marketing confirmation email has been sent to %0%. Any previous confirmation links are now superseded.",
          data?.email ?? this._email,
        ),
      },
    });
  }

  private async _handleCancelPendingMarketing(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || this._isCancellingPendingMarketing || this._isReadOnly) return;

    this._isCancellingPendingMarketing = true;
    this._errors = {};

    const { data, error } = await MerchelloApi.updateCustomer(customerId, {
      acceptsMarketing: false,
      cancelPendingMarketingConfirmation: true,
    });
    if (!this.#isConnected) return;
    this._isCancellingPendingMarketing = false;

    if (error) {
      this._errors = { general: error.message };
      return;
    }

    if (data) {
      this._acceptsMarketing = data.acceptsMarketing ?? false;
      this._originalAcceptsMarketing = this._acceptsMarketing;
      this._marketingOptInLevel = data.marketingOptInLevel;
      this._marketingConsentSource = data.marketingConsentSource ?? null;
      this._acceptsMarketingUpdatedAtUtc = data.acceptsMarketingUpdatedAtUtc ?? null;
    }
  }

  private _renderMarketingAuditMetadata(): unknown {
    if (!this.data?.customer) return nothing;

    const level = this._marketingOptInLevel;
    const sourceLabel = formatMarketingConsentSource(this, this._marketingConsentSource);
    const updatedAt = this._acceptsMarketingUpdatedAtUtc
      ? formatDateTime(this._acceptsMarketingUpdatedAtUtc)
      : null;

    const hasLevel =
      level !== undefined &&
      level !== null &&
      level !== MarketingOptInLevel.Unknown &&
      level !== "Unknown" &&
      level !== 0;

    if (!hasLevel && !sourceLabel && !updatedAt) {
      return nothing;
    }

    const parts: string[] = [];
    if (hasLevel) {
      const statusMeta = getMarketingStatusMeta(this, {
        acceptsMarketing: this._acceptsMarketing,
        marketingOptInLevel: level,
      });
      parts.push(statusMeta.label);
    }
    if (sourceLabel) {
      parts.push(`${localizeTerm(this, "merchelloCustomers_marketingConsentSource", "Source")}: ${sourceLabel}`);
    }
    if (updatedAt) {
      parts.push(`${localizeTerm(this, "merchelloCustomers_marketingConsentUpdated", "Updated")}: ${updatedAt}`);
    }

    return html`<div class="marketing-audit-meta">${parts.join(" · ")}</div>`;
  }

  private _getPreferredCultureOptions(): SelectOption[] {
    const selected = this._preferredCulture.trim();
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_preferredCultureStoreDefault", "Store default"),
        value: "",
        selected: !selected,
      },
      ...this._configuredLanguages.map((lang) => ({
        name: `${lang.cultureName} (${lang.isoCode})`,
        value: lang.isoCode,
        selected: lang.isoCode.toLowerCase() === selected.toLowerCase(),
      })),
    ];

    if (
      selected &&
      !this._configuredLanguages.some((l) => l.isoCode.toLowerCase() === selected.toLowerCase())
    ) {
      options.push({ name: selected, value: selected, selected: true });
    }

    return options;
  }

  private _getAddressTypeOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloCustomers_addressTypeBilling", "Billing"),
        value: "1",
        selected: this._addressForm.addressType === 1,
      },
      {
        name: localizeTerm(this, "merchelloCustomers_addressTypeShipping", "Shipping"),
        value: "2",
        selected: this._addressForm.addressType === 2,
      },
      {
        name: localizeTerm(this, "merchelloCustomers_addressTypeBoth", "Billing & shipping"),
        value: "3",
        selected: this._addressForm.addressType === 3,
      },
    ];
  }

  private _getAddressCountryOptions(): SelectOption[] {
    const selected = this._addressForm.countryCode.trim().toUpperCase();
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_selectCountry", "Select country"),
        value: "",
        selected: !selected,
      },
      ...this._countries.map((c) => ({
        name: `${c.name} (${c.code})`,
        value: c.code,
        selected: c.code.toUpperCase() === selected,
      })),
    ];

    if (selected && !this._countries.some((c) => c.code.toUpperCase() === selected)) {
      options.push({ name: selected, value: selected, selected: true });
    }

    return options;
  }

  private _getAddressRegionOptions(): SelectOption[] {
    const selected = this._addressForm.regionCode.trim().toUpperCase();
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_selectRegion", "Select county / state"),
        value: "",
        selected: !selected,
      },
      ...this._addressRegions.map((r) => ({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode.toUpperCase() === selected,
      })),
    ];

    if (selected && !this._addressRegions.some((r) => r.regionCode.toUpperCase() === selected)) {
      options.push({ name: selected, value: selected, selected: true });
    }

    return options;
  }

  private _renderAddressEditor(): unknown {
    const form = this._addressForm;
    const isEditing = Boolean(this._editingAddressId);
    const postalOptional = this._isPostalCodeOptional(form.countryCode);

    return html`
      <div class="address-editor" @keydown=${this._handleAddressEditorKeydown}>
        <div class="address-editor-header">
          <strong>
            ${isEditing
              ? localizeTerm(this, "merchelloCustomers_editAddress", "Edit address")
              : localizeTerm(this, "merchelloCustomers_addAddress", "Add address")}
          </strong>
        </div>

        ${this._addressFormError
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._addressFormError}</span>
              </div>
            `
          : nothing}

        <div class="address-form-grid">
          <div class="address-field">
            <uui-label for="addr-label">${localizeTerm(this, "merchelloCustomers_addressLabel", "Label")}</uui-label>
            <uui-input
              id="addr-label"
              maxlength="100"
              label=${localizeTerm(this, "merchelloCustomers_addressLabel", "Label")}
              placeholder=${localizeTerm(this, "merchelloCustomers_addressLabelPlaceholder", "e.g., Home, Head Office")}
              .value=${form.label}
              @input=${(e: Event) => this._updateAddressForm({ label: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-type">${localizeTerm(this, "merchelloCustomers_addressType", "Address type")}</uui-label>
            <uui-select
              id="addr-type"
              label=${localizeTerm(this, "merchelloCustomers_addressType", "Address type")}
              .options=${this._getAddressTypeOptions()}
              @change=${(e: Event) =>
                this._updateAddressForm({ addressType: Number((e.target as HTMLSelectElement).value) || 3 })}
            ></uui-select>
          </div>
          <div class="address-field">
            <uui-label for="addr-name" required>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-label>
            <uui-input
              id="addr-name"
              maxlength="200"
              label=${localizeTerm(this, "merchelloCommon_name", "Name")}
              .value=${form.name}
              @input=${(e: Event) => this._updateAddressForm({ name: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-company">${localizeTerm(this, "merchelloCustomers_company", "Company")}</uui-label>
            <uui-input
              id="addr-company"
              maxlength="200"
              label=${localizeTerm(this, "merchelloCustomers_company", "Company")}
              .value=${form.company}
              @input=${(e: Event) => this._updateAddressForm({ company: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-line1" required>${localizeTerm(this, "merchelloCustomers_addressLine1", "Address line 1")}</uui-label>
            <uui-input
              id="addr-line1"
              maxlength="500"
              label=${localizeTerm(this, "merchelloCustomers_addressLine1", "Address line 1")}
              .value=${form.addressOne}
              @input=${(e: Event) => this._updateAddressForm({ addressOne: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-line2">${localizeTerm(this, "merchelloCustomers_addressLine2", "Address line 2")}</uui-label>
            <uui-input
              id="addr-line2"
              maxlength="500"
              label=${localizeTerm(this, "merchelloCustomers_addressLine2", "Address line 2")}
              .value=${form.addressTwo}
              @input=${(e: Event) => this._updateAddressForm({ addressTwo: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-city" required>${localizeTerm(this, "merchelloCommon_city", "Town / City")}</uui-label>
            <uui-input
              id="addr-city"
              maxlength="200"
              label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}
              .value=${form.townCity}
              @input=${(e: Event) => this._updateAddressForm({ townCity: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-country" required>${localizeTerm(this, "merchelloCommon_country", "Country")}</uui-label>
            ${this._countries.length > 0
              ? html`
                  <uui-select
                    id="addr-country"
                    label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                    .options=${this._getAddressCountryOptions()}
                    @change=${(e: Event) =>
                      this._handleAddressCountryChange((e.target as HTMLSelectElement).value)}
                  ></uui-select>
                `
              : html`
                  <uui-input
                    id="addr-country"
                    maxlength="10"
                    label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                    placeholder="GB"
                    .value=${form.countryCode}
                    @input=${(e: Event) =>
                      this._handleAddressCountryChange((e.target as HTMLInputElement).value)}
                  ></uui-input>
                `}
          </div>
          <div class="address-field">
            <uui-label for="addr-region">${localizeTerm(this, "merchelloCommon_region", "County / State")}</uui-label>
            ${this._addressRegions.length > 0
              ? html`
                  <uui-select
                    id="addr-region"
                    label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                    .options=${this._getAddressRegionOptions()}
                    @change=${(e: Event) =>
                      this._handleAddressRegionChange((e.target as HTMLSelectElement).value)}
                  ></uui-select>
                `
              : html`
                  <uui-input
                    id="addr-region"
                    maxlength="200"
                    label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                    .value=${form.countyState}
                    @input=${(e: Event) =>
                      this._updateAddressForm({ countyState: (e.target as HTMLInputElement).value, regionCode: "" })}
                  ></uui-input>
                `}
          </div>
          <div class="address-field">
            <uui-label for="addr-postal" ?required=${!postalOptional}>
              ${localizeTerm(this, "merchelloCustomers_postalCode", "Postcode / ZIP code")}
            </uui-label>
            <uui-input
              id="addr-postal"
              maxlength="20"
              label=${localizeTerm(this, "merchelloCustomers_postalCode", "Postcode / ZIP code")}
              .value=${form.postalCode}
              @input=${(e: Event) => this._updateAddressForm({ postalCode: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
          <div class="address-field">
            <uui-label for="addr-phone">${localizeTerm(this, "merchelloCommon_phone", "Phone")}</uui-label>
            <uui-input
              id="addr-phone"
              type="tel"
              maxlength="50"
              label=${localizeTerm(this, "merchelloCommon_phone", "Phone")}
              .value=${form.phone}
              @input=${(e: Event) => this._updateAddressForm({ phone: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </div>
        </div>

        <div class="address-editor-footer">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloCustomers_setAsDefaultAddress", "Set as default address")}
            .checked=${form.isDefault}
            @change=${(e: Event) => this._updateAddressForm({ isDefault: (e.target as HTMLInputElement).checked })}
          ></uui-checkbox>
          <div class="address-editor-actions">
            <uui-button
              type="button"
              look="secondary"
              label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
              ?disabled=${this._isSavingAddress}
              @click=${this._closeAddressForm}
            >
              ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            </uui-button>
            <uui-button
              type="button"
              look="primary"
              color="positive"
              label=${localizeTerm(this, "merchelloCustomers_saveAddress", "Save address")}
              ?disabled=${this._isSavingAddress}
              @click=${() => void this._handleSaveAddress()}
            >
              ${this._isSavingAddress
                ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                : localizeTerm(this, "merchelloCustomers_saveAddress", "Save address")}
            </uui-button>
          </div>
        </div>
      </div>
    `;
  }

  private _renderDescription(field: string, fallbackText: string): unknown {
    if (this._errors[field]) {
      return html`<span class="field-error" role="alert">${this._errors[field]}</span>`;
    }

    return html`<span class="hint">${fallbackText}</span>`;
  }

  override render() {
    const customer = this.data?.customer;
    const isEdit = this._isEditMode;
    const isReadOnly = this._isReadOnly;
    const hasPrivacyActions =
      isEdit &&
      !this._isAnonymized &&
      (this._canExportCustomers || this._canWriteCustomers || this._canEraseCustomers);

    return html`
      <umb-body-layout>
        <div id="header" slot="header">
          <h3>
            ${isEdit
              ? isReadOnly
                ? localizeTerm(this, "merchelloCustomers_customerDetails", "Customer details")
                : localizeTerm(this, "merchelloCustomers_editCustomer", "Edit customer")
              : localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
          </h3>
          ${isEdit
            ? html`
                <merchello-actions-dropdown
                  category="customer"
                  .customerId=${customer?.id}
                ></merchello-actions-dropdown>
              `
            : nothing}
        </div>
        <div id="main">
          ${this._isAnonymized
            ? html`
                <div class="anonymized-banner" role="status">
                  <uui-icon name="icon-lock"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloCustomers_anonymisedReadOnlyTitle", "Customer PII anonymised (read-only)")}</strong>
                    <div>
                      ${customer?.dateAnonymizedUtc
                        ? localizeTerm(
                            this,
                            "merchelloCustomers_anonymisedReadOnlyWithDate",
                            "This customer was anonymised on %0%. Profile edits, merges, and further erasure are permanently disabled.",
                            formatDateTime(customer.dateAnonymizedUtc),
                          )
                        : localizeTerm(
                            this,
                            "merchelloCustomers_anonymisedReadOnlyWithoutDate",
                            "This customer was anonymised. Profile edits, merges, and further erasure are permanently disabled.",
                          )}
                    </div>
                  </div>
                </div>
              `
            : nothing}

          ${this._errors.general
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.general}</span>
                </div>
              `
            : nothing}
          ${this.#missingChoices.render()}

          <uui-form>
            <form id=${CUSTOMER_EDIT_FORM_ID} @submit=${this._handleSubmit}>
              <uui-box headline=${localizeTerm(this, "merchelloCustomers_customerDetails", "Customer details")}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-email" required>${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-label>
                  <uui-input
                    id="customer-email"
                    name="customer-email"
                    type="email"
                    maxlength="254"
                    required
                    ?readonly=${isReadOnly}
                    .value=${this._email}
                    @input=${(e: Event) => {
                      this._email = (e.target as HTMLInputElement).value;
                      this._clearFieldError("email");
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_emailPlaceholder", "customer@example.com")}
                    label=${localizeTerm(this, "merchelloCustomers_emailAddress", "Email address")}>
                  </uui-input>
                  <div slot="description">
                    ${this._renderDescription(
                      "email",
                      localizeTerm(
                        this,
                        "merchelloCustomers_emailDescription",
                        "Primary contact and identity for this customer record.",
                      ),
                    )}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-firstName">${localizeTerm(this, "merchelloCustomers_firstName", "First name")}</uui-label>
                  <uui-input
                    id="customer-firstName"
                    name="customer-firstName"
                    maxlength="200"
                    ?readonly=${isReadOnly}
                    .value=${this._firstName}
                    @input=${(e: Event) => {
                      this._firstName = (e.target as HTMLInputElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_firstNamePlaceholder", "Jane")}
                    label=${localizeTerm(this, "merchelloCustomers_firstName", "First name")}>
                  </uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-lastName">${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}</uui-label>
                  <uui-input
                    id="customer-lastName"
                    name="customer-lastName"
                    maxlength="200"
                    ?readonly=${isReadOnly}
                    .value=${this._lastName}
                    @input=${(e: Event) => {
                      this._lastName = (e.target as HTMLInputElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_lastNamePlaceholder", "Smith")}
                    label=${localizeTerm(this, "merchelloCustomers_lastName", "Last name")}>
                  </uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-phone">${localizeTerm(this, "merchelloCommon_phone", "Phone")}</uui-label>
                  <uui-input
                    id="customer-phone"
                    name="customer-phone"
                    type="tel"
                    maxlength="50"
                    ?readonly=${isReadOnly}
                    .value=${this._phone}
                    @input=${(e: Event) => {
                      this._phone = (e.target as HTMLInputElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_phonePlaceholder", "+44 7700 900123")}
                    label=${localizeTerm(this, "merchelloCustomers_phoneNumber", "Phone number")}>
                  </uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-preferred-culture">
                    ${localizeTerm(this, "merchelloCustomers_preferredCulture", "Preferred language / culture")}
                  </uui-label>
                  ${this._configuredLanguages.length > 0
                    ? html`
                        <uui-select
                          id="customer-preferred-culture"
                          name="customer-preferred-culture"
                          ?disabled=${isReadOnly}
                          .options=${this._getPreferredCultureOptions()}
                          @change=${(e: Event) => {
                            this._preferredCulture = (e.target as HTMLSelectElement).value;
                          }}
                          label=${localizeTerm(this, "merchelloCustomers_preferredCulture", "Preferred language / culture")}>
                        </uui-select>
                      `
                    : html`
                        <uui-input
                          id="customer-preferred-culture"
                          name="customer-preferred-culture"
                          maxlength="20"
                          ?readonly=${isReadOnly}
                          .value=${this._preferredCulture}
                          @input=${(e: Event) => {
                            this._preferredCulture = (e.target as HTMLInputElement).value;
                          }}
                          placeholder="en-GB"
                          label=${localizeTerm(this, "merchelloCustomers_preferredCulture", "Preferred language / culture")}>
                        </uui-input>
                      `}
                  <div slot="description" class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloCustomers_preferredCultureDescription",
                      "Used for customer emails and storefront defaults when multi-language is configured.",
                    )}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-notes">${localizeTerm(this, "merchelloCommon_notes", "Notes")}</uui-label>
                  <uui-textarea
                    id="customer-notes"
                    name="customer-notes"
                    rows="3"
                    ?readonly=${isReadOnly}
                    .value=${this._notes}
                    @input=${(e: Event) => {
                      this._notes = (e.target as HTMLTextAreaElement).value;
                    }}
                    placeholder=${localizeTerm(this, "merchelloCustomers_notesPlaceholder", "Internal merchant notes about this customer")}
                    label=${localizeTerm(this, "merchelloCustomers_customerNotes", "Customer notes")}>
                  </uui-textarea>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-tax-exempt">${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</uui-label>
                  <uui-toggle
                    id="customer-tax-exempt"
                    label=${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}
                    ?disabled=${isReadOnly}
                    .checked=${this._taxExempt}
                    @change=${(e: Event) => {
                      this._taxExempt = (e.target as HTMLInputElement).checked;
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloCustomers_taxExemptDescription",
                      "Exempt this customer from tax calculation where supported.",
                    )}
                  </div>
                </uui-form-layout-item>

                ${this._taxExempt
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="customer-tax-exemption-number">
                          ${localizeTerm(this, "merchelloCustomers_taxExemptionNumber", "Tax exemption certificate / ID")}
                        </uui-label>
                        <uui-input
                          id="customer-tax-exemption-number"
                          name="customer-tax-exemption-number"
                          maxlength="100"
                          ?readonly=${isReadOnly}
                          .value=${this._taxExemptionNumber}
                          @input=${(e: Event) => {
                            this._taxExemptionNumber = (e.target as HTMLInputElement).value;
                          }}
                          placeholder=${localizeTerm(
                            this,
                            "merchelloCustomers_taxExemptionNumberPlaceholder",
                            "e.g., VAT-123456 or EXEMPT-2026",
                          )}
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_taxExemptionNumberLabel",
                            "Tax exemption certificate or ID",
                          )}>
                        </uui-input>
                        <div slot="description" class="hint">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_taxExemptionNumberDescription",
                            "Optional exemption certificate or resale ID passed to external tax providers and recorded on orders.",
                          )}
                        </div>
                      </uui-form-layout-item>
                    `
                  : nothing}

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloCustomers_linkedMember", "Linked member")}</uui-label>
                  <umb-input-member
                    max="1"
                    ?readonly=${isReadOnly}
                    .value=${this._memberKey}
                    @change=${this._handleMemberChange}>
                  </umb-input-member>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_linkedMemberDescription", "Link this customer to an Umbraco member account.")}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloCommon_tags", "Tags")}</uui-label>
                  <merchello-tag-input
                    ?disabled=${isReadOnly}
                    .tags=${this._tags}
                    .suggestions=${this._allTags}
                    placeholder=${localizeTerm(this, "merchelloCustomers_addTagPlaceholder", "Add tag")}
                    @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                      if (!isReadOnly) {
                        this._tags = e.detail.tags;
                      }
                    }}>
                  </merchello-tag-input>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_tagsDescription", "Used for segmentation and filtering.")}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-flagged">${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}</uui-label>
                  <uui-toggle
                    id="customer-flagged"
                    label=${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}
                    ?disabled=${isReadOnly}
                    .checked=${this._isFlagged}
                    @change=${(e: Event) => {
                      this._isFlagged = (e.target as HTMLInputElement).checked;
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_flaggedCustomer", "Flagged customer")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_flaggedCustomerDescription", "Use for customers that need manual review.")}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-marketing">${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}</uui-label>
                  <div class="marketing-control-row">
                    <uui-toggle
                      id="customer-marketing"
                      label=${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}
                      ?disabled=${isReadOnly}
                      .checked=${this._acceptsMarketing}
                      @change=${(e: Event) => {
                        this._acceptsMarketing = (e.target as HTMLInputElement).checked;
                      }}>
                      <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_acceptsMarketing", "Accepts marketing")}</uui-visually-hidden>
                    </uui-toggle>
                    ${this._isEditMode
                      ? (() => {
                          const statusMeta = getMarketingStatusMeta(this, {
                            acceptsMarketing: this._acceptsMarketing,
                            marketingOptInLevel: this._marketingOptInLevel,
                          });
                          return html`<span class="marketing-status-badge marketing-status-badge--${statusMeta.variant}">${statusMeta.label}</span>`;
                        })()
                      : nothing}
                  </div>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_acceptsMarketingDescription", "Customer opted in to marketing messages.")}
                    ${this._renderMarketingAuditMetadata()}
                    ${this._isEditMode &&
                    !isReadOnly &&
                    !this._acceptsMarketing &&
                    isPendingMarketingConfirmation(this._marketingOptInLevel)
                      ? html`
                          <div class="marketing-pending-actions">
                            <uui-button
                              type="button"
                              look="secondary"
                              compact
                              ?disabled=${this._isResendingConfirmation || this._isCancellingPendingMarketing}
                              label=${localizeTerm(this, "merchelloCustomers_resendMarketingConfirmation", "Resend confirmation email")}
                              @click=${() => void this._handleResendMarketingConfirmation()}>
                              ${this._isResendingConfirmation
                                ? localizeTerm(this, "merchelloCustomers_resendingMarketingConfirmation", "Sending...")
                                : localizeTerm(this, "merchelloCustomers_resendMarketingConfirmation", "Resend confirmation email")}
                            </uui-button>
                            <uui-button
                              type="button"
                              look="secondary"
                              compact
                              ?disabled=${this._isResendingConfirmation || this._isCancellingPendingMarketing}
                              label=${localizeTerm(this, "merchelloCustomers_cancelPendingMarketing", "Cancel pending opt-in")}
                              @click=${() => void this._handleCancelPendingMarketing()}>
                              ${localizeTerm(this, "merchelloCustomers_cancelPendingMarketing", "Cancel pending opt-in")}
                            </uui-button>
                          </div>
                        `
                      : nothing}
                  </div>
                </uui-form-layout-item>
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloCustomers_accountTerms", "Account terms")}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="customer-account-terms">${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}</uui-label>
                  <uui-toggle
                    id="customer-account-terms"
                    label=${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}
                    ?disabled=${isReadOnly}
                    .checked=${this._hasAccountTerms}
                    @change=${(e: Event) => {
                      this._hasAccountTerms = (e.target as HTMLInputElement).checked;
                      this._clearFieldError("paymentTermsDays");
                      this._clearFieldError("creditLimit");
                    }}>
                    <uui-visually-hidden>${localizeTerm(this, "merchelloCustomers_allowAccountTerms", "Allow account terms")}</uui-visually-hidden>
                  </uui-toggle>
                  <div slot="description" class="hint">
                    ${localizeTerm(this, "merchelloCustomers_allowAccountTermsDescription", "Allow this customer to order with payment terms.")}
                  </div>
                </uui-form-layout-item>

                ${this._hasAccountTerms
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="payment-terms">${localizeTerm(this, "merchelloCustomers_paymentTermsDays", "Payment terms (days)")}</uui-label>
                        <uui-input
                          id="payment-terms"
                          name="payment-terms"
                          type="number"
                          min="1"
                          max="365"
                          ?readonly=${isReadOnly}
                          .value=${this._paymentTermsDays}
                          @input=${(e: Event) => {
                            this._paymentTermsDays = (e.target as HTMLInputElement).value;
                            this._clearFieldError("paymentTermsDays");
                          }}
                          placeholder="30"
                          label=${localizeTerm(this, "merchelloCustomers_paymentTermsDaysLabel", "Payment terms in days")}>
                        </uui-input>
                        <div slot="description">
                          ${this._renderDescription(
                            "paymentTermsDays",
                            localizeTerm(
                              this,
                              "merchelloCustomers_paymentTermsDaysDescription",
                              "Example: 30 for net 30 or 60 for net 60.",
                            ),
                          )}
                        </div>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="credit-limit">
                          ${localizeTerm(this, "merchelloCustomers_creditLimitWithCurrency", "Credit limit (%0%)", getCurrencyCode())}
                        </uui-label>
                        <uui-input
                          id="credit-limit"
                          name="credit-limit"
                          type="number"
                          min="0"
                          step=${getCurrencyStep()}
                          ?readonly=${isReadOnly}
                          .value=${this._creditLimit}
                          @input=${(e: Event) => {
                            this._creditLimit = (e.target as HTMLInputElement).value;
                            this._clearFieldError("creditLimit");
                          }}
                          placeholder="5000.00"
                          label=${localizeTerm(this, "merchelloCustomers_creditLimit", "Credit limit")}>
                        </uui-input>
                        <div slot="description">
                          ${this._renderDescription(
                            "creditLimit",
                            localizeTerm(this, "merchelloCustomers_creditLimitDescription", "Optional. Leave blank for no limit."),
                          )}
                        </div>
                      </uui-form-layout-item>
                    `
                  : nothing}
              </uui-box>
            </form>
          </uui-form>

          ${isEdit
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloCustomers_savedAddresses", "Saved addresses")}>
                  ${!isReadOnly
                    ? html`
                        <div class="address-box-toolbar">
                          <uui-button
                            type="button"
                            look="secondary"
                            compact
                            ?disabled=${this._showAddressForm || this._isSavingAddress}
                            label=${localizeTerm(this, "merchelloCustomers_addAddress", "Add address")}
                            @click=${this._openAddAddressForm}>
                            <uui-icon name="icon-add"></uui-icon>
                            ${localizeTerm(this, "merchelloCustomers_addAddress", "Add address")}
                          </uui-button>
                        </div>
                      `
                    : nothing}
                  ${this._addressActionError
                    ? html`
                        <div class="error-banner address-box-error" role="alert">
                          <uui-icon name="icon-alert"></uui-icon>
                          <span>${this._addressActionError}</span>
                        </div>
                      `
                    : nothing}
                  ${this._showAddressForm && !isReadOnly
                    ? html`${this.#missingAddressChoices.render()}${this._renderAddressEditor()}`
                    : nothing}
                  ${this._isLoadingAddresses
                    ? html`<uui-loader></uui-loader>`
                    : this._addressesLoadError
                      ? html`
                          <div class="error-banner address-box-error" role="alert">
                            <uui-icon name="icon-alert"></uui-icon>
                            <span>${this._addressesLoadError}</span>
                            <uui-button
                              type="button"
                              compact
                              look="secondary"
                              label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                              @click=${() => void this._loadAddresses()}>
                              ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                            </uui-button>
                          </div>
                        `
                      : this._addresses.length === 0
                        ? html`<p class="hint">${localizeTerm(this, "merchelloCustomers_noSavedAddresses", "No saved addresses recorded for this customer.")}</p>`
                        : html`
                            <div class="address-list">
                              ${this._addresses.map(
                                (addr) => {
                                  const typeLabel = this._getAddressTypeLabel(addr.addressTypeLabel, addr.addressType);
                                  const hasCustomLabel = Boolean(addr.label?.trim());
                                  return html`
                                    <div class="address-card">
                                      <div class="address-card-header">
                                        <div class="address-card-title">
                                          <strong>${hasCustomLabel ? addr.label : typeLabel}</strong>
                                          ${hasCustomLabel
                                            ? html`<uui-tag look="secondary">${typeLabel}</uui-tag>`
                                            : nothing}
                                        </div>
                                        ${addr.isDefault
                                          ? html`<uui-tag color="positive" look="primary">${localizeTerm(this, "merchelloCommon_default", "Default")}</uui-tag>`
                                          : nothing}
                                      </div>
                                      <div class="address-lines">
                                        ${addr.name ? html`<div>${addr.name}</div>` : nothing}
                                        ${addr.company ? html`<div>${addr.company}</div>` : nothing}
                                        ${addr.addressOne ? html`<div>${addr.addressOne}</div>` : nothing}
                                        ${addr.addressTwo ? html`<div>${addr.addressTwo}</div>` : nothing}
                                        <div>
                                          ${[addr.townCity, addr.regionCode || addr.countyState, addr.postalCode]
                                            .filter(Boolean)
                                            .join(", ")}
                                        </div>
                                        ${addr.country || addr.countryCode ? html`<div>${addr.country || addr.countryCode}</div>` : nothing}
                                        ${addr.phone ? html`<div class="hint">${addr.phone}</div>` : nothing}
                                      </div>
                                      ${!isReadOnly
                                        ? html`
                                            <div class="address-card-actions">
                                              ${!addr.isDefault
                                                ? html`
                                                    <uui-button
                                                      type="button"
                                                      compact
                                                      look="outline"
                                                      label=${localizeTerm(this, "merchelloCustomers_setDefault", "Set default")}
                                                      ?disabled=${this._busyAddressId === addr.id}
                                                      @click=${() => void this._handleSetDefaultAddress(addr)}>
                                                      ${localizeTerm(this, "merchelloCustomers_setDefault", "Set default")}
                                                    </uui-button>
                                                  `
                                                : nothing}
                                              <uui-button
                                                type="button"
                                                compact
                                                look="secondary"
                                                label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                                ?disabled=${this._busyAddressId === addr.id}
                                                @click=${() => this._openEditAddressForm(addr)}>
                                                ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                              </uui-button>
                                              <uui-button
                                                type="button"
                                                compact
                                                look="secondary"
                                                color="danger"
                                                label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                                ?disabled=${this._busyAddressId === addr.id}
                                                @click=${() => void this._handleDeleteAddress(addr)}>
                                                ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                              </uui-button>
                                            </div>
                                          `
                                        : nothing}
                                    </div>
                                  `;
                                },
                              )}
                            </div>
                          `}
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchello_subscriptions", "Subscriptions")}>
                  ${this._isLoadingSubscriptions
                    ? html`<uui-loader></uui-loader>`
                    : this._subscriptions.length === 0
                      ? html`<p class="hint">${localizeTerm(this, "merchelloCustomers_noSubscriptions", "No subscriptions found for this customer.")}</p>`
                      : html`
                          <div class="address-list">
                            ${this._subscriptions.map((sub) => {
                              const statusName = normalizeSubscriptionStatus(sub.status);
                              return html`
                                <div class="address-card">
                                  <div class="address-card-header">
                                    <strong>${sub.planName}</strong>
                                    <uui-tag
                                      color=${statusName === "Active" || statusName === "Trialing"
                                        ? "positive"
                                        : statusName === "Paused" || statusName === "PastDue"
                                          ? "warning"
                                          : "default"}
                                      look="secondary">
                                      ${localizeStatusLabel(this, sub.statusLabel || statusName)}
                                    </uui-tag>
                                  </div>
                                  <div class="address-lines">
                                    <div>${formatCurrency(sub.amount, sub.currencyCode)} × ${sub.quantity} (${sub.paymentProviderAlias})</div>
                                    ${sub.nextBillingDate
                                      ? html`
                                          <div class="hint">
                                            ${localizeTerm(
                                              this,
                                              "merchelloCustomers_nextBilling",
                                              "Next billing: %0%",
                                              formatCalendarDay(sub.nextBillingDate),
                                            )}
                                          </div>
                                        `
                                      : nothing}
                                  </div>
                                </div>
                              `;
                            })}
                          </div>
                        `}
                </uui-box>
              `
            : nothing}

          ${hasPrivacyActions
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloCustomers_privacyAndLifecycle", "Privacy & lifecycle")}>
                  <p class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloCustomers_privacyAndLifecycleDescription",
                      "Manage GDPR data subject requests, deduplicate duplicate customer records, or erase personal data while keeping statutory financial totals intact.",
                    )}
                  </p>
                  <div class="lifecycle-actions">
                    ${this._canExportCustomers
                      ? html`
                          <uui-button
                            type="button"
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCustomers_exportCustomerDataDsar", "Export customer data (DSAR)")}
                            @click=${this._openDsarModal}>
                            ${localizeTerm(this, "merchelloCustomers_exportDataDsar", "Export data (DSAR)")}
                          </uui-button>
                        `
                      : nothing}
                    ${this._canWriteCustomers
                      ? html`
                          <uui-button
                            type="button"
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCustomers_mergeIntoAnotherCustomer", "Merge into another customer")}
                            @click=${this._openMergeModal}>
                            ${localizeTerm(this, "merchelloCustomers_mergeIntoAnotherCustomer", "Merge into another customer")}
                          </uui-button>
                        `
                      : nothing}
                    ${this._canEraseCustomers
                      ? html`
                          <uui-button
                            type="button"
                            look="secondary"
                            color="danger"
                            label=${localizeTerm(
                              this,
                              "merchelloCustomers_anonymiseOrEraseLabel",
                              "Anonymise or erase customer PII (GDPR)",
                            )}
                            @click=${this._openEraseModal}>
                            ${localizeTerm(this, "merchelloCustomers_anonymiseErasePii", "Anonymise / Erase PII (GDPR)")}
                          </uui-button>
                        `
                      : nothing}
                    ${this._canEraseCustomers && (customer?.orderCount ?? 0) === 0
                      ? html`
                          <uui-button
                            type="button"
                            look="outline"
                            color="danger"
                            label=${localizeTerm(this, "merchelloCustomers_permanentlyDeleteCustomer", "Permanently delete customer")}
                            ?disabled=${this._isDeleting}
                            @click=${this._handleDeleteCustomer}>
                            ${this._isDeleting
                              ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                              : localizeTerm(this, "merchelloCustomers_deleteCustomer", "Delete customer")}
                          </uui-button>
                        `
                      : nothing}
                  </div>
                </uui-box>
              `
            : nothing}
        </div>

        <uui-button
          slot="actions"
          label=${isReadOnly
            ? localizeTerm(this, "merchelloCommon_close", "Close")
            : localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          look="secondary"
          ?disabled=${this._isSaving || this._isDeleting}
          @click=${this._handleCancel}>
          ${isReadOnly
            ? localizeTerm(this, "merchelloCommon_close", "Close")
            : localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        ${!isReadOnly
          ? html`
              <uui-button
                slot="actions"
                label=${isEdit
                  ? localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")
                  : localizeTerm(this, "merchelloCustomers_createCustomer", "Create customer")}
                look="primary"
                color="positive"
                form=${CUSTOMER_EDIT_FORM_ID}
                type="submit"
                ?disabled=${this._isSaving || this._isDeleting}>
                ${this._isSaving
                  ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                  : isEdit
                    ? localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")
                    : localizeTerm(this, "merchelloCustomers_createCustomer", "Create customer")}
              </uui-button>
            `
          : nothing}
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
      gap: var(--uui-size-space-4);
    }

    form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    uui-form-layout-item {
      margin-bottom: var(--uui-size-space-3);
    }

    uui-input,
    uui-select,
    uui-textarea,
    umb-input-member,
    merchello-tag-input {
      width: 100%;
    }

    .address-box-toolbar {
      display: flex;
      justify-content: flex-end;
      margin-bottom: var(--uui-size-space-3);
    }

    .address-box-error {
      margin-bottom: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .address-box-error span {
      flex: 1 1 auto;
    }

    .address-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .address-editor-header {
      font-size: var(--uui-type-default-size);
    }

    .address-form-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
      gap: var(--uui-size-space-3);
    }

    .address-field {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .address-card-title {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .address-editor-footer {
      display: flex;
      justify-content: space-between;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
    }

    .address-editor-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      margin-inline-start: auto;
    }

    .address-card-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .address-list {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(220px, 1fr));
      gap: var(--uui-size-space-3);
    }

    .address-card {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .address-card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .address-lines {
      font-size: var(--uui-type-small-size);
      line-height: 1.45;
    }

    .hint {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .marketing-control-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
    }

    .marketing-status-badge {
      display: inline-block;
      padding: 2px 8px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 600;
    }

    .marketing-status-badge--confirmed {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .marketing-status-badge--single {
      background: color-mix(in srgb, var(--uui-color-positive) 16%, var(--uui-color-surface));
      color: var(--uui-color-positive-emphasis, var(--uui-color-positive));
      border: 1px solid color-mix(in srgb, var(--uui-color-positive) 35%, transparent);
    }

    .marketing-status-badge--pending {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .marketing-status-badge--unsubscribed {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      border: 1px solid var(--uui-color-border);
    }

    .marketing-pending-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-2);
    }

    .marketing-audit-meta {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .field-error {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    #header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex: 1;
      padding: var(--uui-size-space-4) 0;
    }

    #header h3 {
      margin: 0;
      flex: 1;
      font-size: var(--uui-type-h5-size);
      font-weight: 700;
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-banner uui-icon {
      flex-shrink: 0;
    }

    .anonymized-banner {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
    }

    .anonymized-banner uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .lifecycle-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
    }
  `,
  ];
}

export default MerchelloCustomerEditModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-edit-modal": MerchelloCustomerEditModalElement;
  }
}

