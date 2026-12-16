import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings } from "@api/store-settings.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import {
  getActiveBackofficeLocale,
  localizeStatusLabel,
  localizeTerm,
} from "@localization/utils/localize.js";
import type {
  CreateDraftOrderLineItemDto,
  DraftOrderDetailDto,
  DraftOrderListItemDto,
} from "@draft-orders/types/draft-order.types.js";
import type { AddressDto } from "@orders/types/order.types.js";
import type { CustomerAddressDto } from "@customers/types/customer.types.js";
import type { CountryInfo, SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import type { PageChangeEventDetail } from "@shared/types/pagination.types.js";
import type { SelectOption } from "@shared/types/index.js";
import "@shared/components/pagination.element.js";

interface DraftAddressFormState {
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

function createEmptyAddressForm(defaultCountryCode = ""): DraftAddressFormState {
  return {
    name: "",
    company: "",
    addressOne: "",
    addressTwo: "",
    townCity: "",
    countyState: "",
    regionCode: "",
    postalCode: "",
    country: "",
    countryCode: defaultCountryCode,
    phone: "",
  };
}

function mapAddressDtoToForm(address?: AddressDto | null, fallbackCountryCode = ""): DraftAddressFormState {
  if (!address) {
    return createEmptyAddressForm(fallbackCountryCode);
  }
  return {
    name: address.name ?? "",
    company: address.company ?? "",
    addressOne: address.addressOne ?? "",
    addressTwo: address.addressTwo ?? "",
    townCity: address.townCity ?? "",
    countyState: address.countyState ?? "",
    regionCode: address.regionCode ?? "",
    postalCode: address.postalCode ?? "",
    country: address.country ?? "",
    countryCode: address.countryCode ?? fallbackCountryCode,
    phone: address.phone ?? "",
  };
}

function mapCustomerAddressToForm(address: CustomerAddressDto): DraftAddressFormState {
  return {
    name: address.name ?? "",
    company: address.company ?? "",
    addressOne: address.addressOne ?? "",
    addressTwo: address.addressTwo ?? "",
    townCity: address.townCity ?? "",
    countyState: address.countyState ?? "",
    regionCode: address.regionCode ?? "",
    postalCode: address.postalCode ?? "",
    country: address.country ?? "",
    countryCode: address.countryCode ?? "",
    phone: address.phone ?? "",
  };
}

@customElement("merchello-draft-orders-list")
export class MerchelloDraftOrdersListElement extends UmbElementMixin(LitElement) {
  @state() private _items: DraftOrderListItemDto[] = [];
  @state() private _selected: DraftOrderDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _isBusy = false;
  @state() private _search = "";
  @state() private _statusFilter = "";
  @state() private _page = 1;
  @state() private _totalItems = 0;
  @state() private _totalPages = 1;
  private readonly _pageSize = 25;
  @state() private _showCreateForm = false;
  @state() private _editingDraftId: string | null = null;

  // Create / Edit Draft Order state
  @state() private _editingDraftSnapshot: DraftOrderDetailDto | null = null;
  @state() private _selectedCustomerId: string | null = null;
  @state() private _selectedCustomerLabel = "";
  @state() private _customerSavedAddresses: CustomerAddressDto[] = [];
  @state() private _customerEmail = "";
  @state() private _customerName = "";
  @state() private _billingAddress: DraftAddressFormState = createEmptyAddressForm();
  @state() private _shippingSameAsBilling = true;
  @state() private _shippingAddress: DraftAddressFormState = createEmptyAddressForm();
  @state() private _countries: CountryInfo[] = [];
  @state() private _billingRegions: SubdivisionInfo[] = [];
  @state() private _shippingRegions: SubdivisionInfo[] = [];
  @state() private _shippingAmount = "0";
  @state() private _discountAmount = "0";
  @state() private _purchaseOrder = "";
  @state() private _notes = "";
  @state() private _taxExempt = false;
  @state() private _reserveInventory = false;
  @state() private _reserveInventoryMinutes = "60";
  @state() private _lineItems: CreateDraftOrderLineItemDto[] = [
    { name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true },
  ];

  // Payment link expiry (hours)
  @state() private _linkExpiryHours = "168";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadRequestId = 0;
  #selectRequestId = 0;
  #billingRegionsRequestId = 0;
  #shippingRegionsRequestId = 0;
  #customerAddressesRequestId = 0;
  #regionsCache = new Map<string, SubdivisionInfo[]>();
  #searchTimer: number | null = null;

  private readonly _onStoreChanged = () => {
    this.#selectRequestId++;
    this._selected = null;
    this._items = [];
    this._page = 1;
    this._totalItems = 0;
    this._totalPages = 1;
    void this._loadDrafts();
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:store-changed", this._onStoreChanged);
    void this._loadDrafts();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this._onStoreChanged);
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
  }

  private get _canExport(): boolean {
    return (
      this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead) &&
      this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport)
    );
  }

  private _scheduleSearch(): void {
    this._page = 1;
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = window.setTimeout(() => {
      this.#searchTimer = null;
      void this._loadDrafts();
    }, 250);
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    if (e.detail.page === this._page) return;
    this._page = e.detail.page;
    void this._loadDrafts();
  }

  private async _loadDrafts(isPageStepBack = false): Promise<void> {
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    try {
      const { data, error } = await MerchelloApi.getDraftOrders({
        search: this._search.trim() || undefined,
        status: this._statusFilter || undefined,
        page: this._page,
        pageSize: this._pageSize,
      });
      if (!this.isConnected || requestId !== this.#loadRequestId) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
        });
        return;
      }
      this._items = data?.items ?? [];
      this._totalItems = data?.totalItems ?? this._items.length;
      this._totalPages = data?.totalPages ?? Math.max(1, Math.ceil(this._totalItems / this._pageSize));

      // The server does not clamp the page: when the current page was emptied (e.g. its last row was deleted)
      // but rows remain, step back once to the last page that still has rows instead of showing the empty state.
      if (!isPageStepBack && this._items.length === 0 && this._page > 1 && this._totalItems > 0) {
        this._page = Math.max(1, Math.min(this._totalPages, this._page - 1));
        await this._loadDrafts(true);
      }
    } finally {
      if (this.isConnected && requestId === this.#loadRequestId) {
        this._isLoading = false;
      }
    }
  }

  private async _selectDraft(id: string): Promise<void> {
    const requestId = ++this.#selectRequestId;
    this._isBusy = true;
    try {
      const { data, error } = await MerchelloApi.getDraftOrder(id);
      if (!this.isConnected || requestId !== this.#selectRequestId) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: error?.message ?? localizeTerm(this, "merchelloDraftOrders_unableToLoad", "Unable to load draft order."),
          },
        });
        return;
      }
      this._selected = data;
    } finally {
      if (this.isConnected && requestId === this.#selectRequestId) {
        this._isBusy = false;
      }
    }
  }

  private async _ensureCountriesLoaded(): Promise<void> {
    if (this._countries.length > 0 || typeof MerchelloApi.getLocalityCountries !== "function") {
      return;
    }
    const { data } = await MerchelloApi.getLocalityCountries();
    if (!this.isConnected || !data) return;
    this._countries = data;
  }

  private async _loadRegionsForCountry(target: "billing" | "shipping", countryCode: string): Promise<void> {
    const code = countryCode.trim().toUpperCase();
    const requestId = target === "billing" ? ++this.#billingRegionsRequestId : ++this.#shippingRegionsRequestId;

    if (!code || typeof MerchelloApi.getLocalityRegions !== "function") {
      if (target === "billing") {
        this._billingRegions = [];
      } else {
        this._shippingRegions = [];
      }
      return;
    }

    const cached = this.#regionsCache.get(code);
    if (cached) {
      if (target === "billing") {
        this._billingRegions = cached;
      } else {
        this._shippingRegions = cached;
      }
      return;
    }

    const { data } = await MerchelloApi.getLocalityRegions(code);
    if (!this.isConnected) return;
    if (target === "billing" && requestId !== this.#billingRegionsRequestId) return;
    if (target === "shipping" && requestId !== this.#shippingRegionsRequestId) return;

    const regions = data ?? [];
    this.#regionsCache.set(code, regions);
    if (target === "billing") {
      this._billingRegions = regions;
    } else {
      this._shippingRegions = regions;
    }
  }

  private async _loadCustomerAddresses(customerId: string, autoPopulateEmptyAddresses: boolean): Promise<void> {
    const requestId = ++this.#customerAddressesRequestId;
    if (typeof MerchelloApi.getCustomerAddresses !== "function") {
      this._customerSavedAddresses = [];
      return;
    }

    const { data } = await MerchelloApi.getCustomerAddresses(customerId);
    if (!this.isConnected || requestId !== this.#customerAddressesRequestId) return;

    const addresses = data ?? [];
    this._customerSavedAddresses = addresses;

    if (!autoPopulateEmptyAddresses || addresses.length === 0) {
      return;
    }

    // AddressType: 1 = Billing, 2 = Shipping, 3 = Both
    const defaultBilling =
      addresses.find((a) => a.isDefault && (a.addressType === 1 || a.addressType === 3)) ??
      addresses.find((a) => a.addressType === 1 || a.addressType === 3) ??
      addresses[0];
    const defaultShipping =
      addresses.find((a) => a.isDefault && (a.addressType === 2 || a.addressType === 3)) ??
      addresses.find((a) => a.addressType === 2 || a.addressType === 3);

    if (defaultBilling) {
      this._billingAddress = mapCustomerAddressToForm(defaultBilling);
      if (defaultBilling.countryCode) {
        void this._loadRegionsForCountry("billing", defaultBilling.countryCode);
      }
    }

    if (defaultShipping && defaultBilling && defaultShipping.id !== defaultBilling.id) {
      this._shippingSameAsBilling = false;
      this._shippingAddress = mapCustomerAddressToForm(defaultShipping);
      if (defaultShipping.countryCode) {
        void this._loadRegionsForCountry("shipping", defaultShipping.countryCode);
      }
    } else {
      this._shippingSameAsBilling = true;
      this._shippingAddress = createEmptyAddressForm(this._billingAddress.countryCode);
    }
  }

  private _openCreateForm(): void {
    this._editingDraftId = null;
    this._editingDraftSnapshot = null;
    this._selectedCustomerId = null;
    this._selectedCustomerLabel = "";
    this._customerSavedAddresses = [];
    this._customerEmail = "";
    this._customerName = "";
    this._billingAddress = createEmptyAddressForm("US");
    this._shippingSameAsBilling = true;
    this._shippingAddress = createEmptyAddressForm("US");
    this._shippingAmount = "0";
    this._discountAmount = "0";
    this._purchaseOrder = "";
    this._notes = "";
    this._taxExempt = false;
    this._reserveInventory = false;
    this._reserveInventoryMinutes = "60";
    this._lineItems = [{ name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true }];
    this._showCreateForm = true;
    void this._ensureCountriesLoaded();
    void this._loadRegionsForCountry("billing", "US");
    void this._loadRegionsForCountry("shipping", "US");
  }

  private _openEditForm(draft: DraftOrderDetailDto): void {
    this._editingDraftId = draft.id;
    this._editingDraftSnapshot = draft;
    this._selectedCustomerId = draft.customerId ?? null;
    this._customerEmail = draft.customerEmail ?? draft.billingAddress?.email ?? "";
    this._customerName = draft.customerName ?? draft.billingAddress?.name ?? "";
    this._selectedCustomerLabel = this._selectedCustomerId
      ? [this._customerName, this._customerEmail].filter(Boolean).join(" · ")
      : "";
    this._customerSavedAddresses = [];
    this._billingAddress = mapAddressDtoToForm(draft.billingAddress, "US");
    if (!this._billingAddress.name && this._customerName) {
      this._billingAddress = { ...this._billingAddress, name: this._customerName };
    }
    this._shippingSameAsBilling = draft.shippingSameAsBilling;
    this._shippingAddress = draft.shippingSameAsBilling
      ? createEmptyAddressForm(this._billingAddress.countryCode || "US")
      : mapAddressDtoToForm(draft.shippingAddress, this._billingAddress.countryCode || "US");
    this._shippingAmount = String(draft.shippingAmount ?? 0);
    this._discountAmount = String(draft.discountAmount ?? 0);
    this._purchaseOrder = draft.purchaseOrder ?? "";
    this._notes = draft.notes ?? "";
    this._taxExempt = draft.taxExempt;
    this._reserveInventory = draft.reserveInventory;
    this._reserveInventoryMinutes = "60";
    this._lineItems =
      draft.lineItems.length > 0
        ? draft.lineItems.map((li) => ({
            productId: li.productId ?? null,
            warehouseId: li.warehouseId ?? null,
            sku: li.sku ?? "",
            name: li.name,
            quantity: li.quantity,
            unitPrice: li.unitPrice,
            cost: li.cost,
            isTaxable: li.isTaxable,
            taxGroupId: li.taxGroupId ?? null,
            taxRate: li.taxRate,
          }))
        : [{ name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true }];
    this._showCreateForm = true;

    void this._ensureCountriesLoaded();
    if (this._billingAddress.countryCode) {
      void this._loadRegionsForCountry("billing", this._billingAddress.countryCode);
    }
    if (!this._shippingSameAsBilling && this._shippingAddress.countryCode) {
      void this._loadRegionsForCountry("shipping", this._shippingAddress.countryCode);
    }
    if (this._selectedCustomerId) {
      void this._loadCustomerAddresses(this._selectedCustomerId, false);
    }
  }

  private async _openCustomerPicker(): Promise<void> {
    if (!this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
      data: { multiSelect: false },
    });

    try {
      const value = await modal.onSubmit();
      const customerId = value?.selectedCustomerIds?.[0];
      if (!customerId) return;

      let customer = value?.selectedCustomers?.find((c) => c.id === customerId) ?? null;
      if (!customer && typeof MerchelloApi.getCustomer === "function") {
        const { data } = await MerchelloApi.getCustomer(customerId);
        customer = data ?? null;
      }
      if (!this.isConnected) return;

      this._selectedCustomerId = customerId;
      if (customer) {
        const fullName = [customer.firstName, customer.lastName].filter(Boolean).join(" ").trim();
        this._customerName = fullName || customer.email;
        this._customerEmail = customer.email;
        this._taxExempt = customer.taxExempt;
        this._selectedCustomerLabel = fullName ? `${fullName} · ${customer.email}` : customer.email;
        this._billingAddress = {
          ...this._billingAddress,
          name: this._billingAddress.name || this._customerName,
          phone: this._billingAddress.phone || customer.phone || "",
        };
      } else {
        this._selectedCustomerLabel = customerId;
      }

      await this._loadCustomerAddresses(customerId, true);
    } catch {
      // User cancelled picker
    }
  }

  private _clearSelectedCustomer(): void {
    this._selectedCustomerId = null;
    this._selectedCustomerLabel = "";
    this._customerSavedAddresses = [];
  }

  private async _openProductPicker(): Promise<void> {
    if (!this.#modalManager) return;
    let currencySymbol = getCurrencySymbol();
    let currencyCode = getCurrencyCode();
    try {
      const storeSettings = await getStoreSettings();
      currencySymbol = storeSettings.currencySymbol || currencySymbol;
      currencyCode = storeSettings.currencyCode || currencyCode;
    } catch {
      // Use cached currency defaults
    }

    const existingProductIds = this._lineItems
      .map((li) => li.productId)
      .filter((id): id is string => Boolean(id));

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol,
          currencyCode,
          selectRoots: false,
          propertyEditorMode: true,
          showAddons: false,
          excludeProductIds: existingProductIds,
        },
      },
    });

    try {
      const value = await modal.onSubmit();
      const selections = value?.selections ?? [];
      if (!this.isConnected || selections.length === 0) return;

      // Remove untouched placeholder empty row when adding picked catalog products
      const currentItems =
        this._lineItems.length === 1 &&
        !this._lineItems[0].productId &&
        !this._lineItems[0].name.trim() &&
        !(this._lineItems[0].sku ?? "").trim() &&
        this._lineItems[0].unitPrice === 0
          ? []
          : [...this._lineItems];

      for (const selection of selections) {
        const existingIndex = currentItems.findIndex(
          (li) => li.productId && li.productId.toLowerCase() === selection.productId.toLowerCase(),
        );
        if (existingIndex >= 0) {
          currentItems[existingIndex] = {
            ...currentItems[existingIndex],
            quantity: currentItems[existingIndex].quantity + 1,
          };
        } else {
          currentItems.push({
            productId: selection.productId,
            warehouseId: selection.warehouseId ?? null,
            sku: selection.sku ?? "",
            name: selection.name,
            quantity: 1,
            unitPrice: selection.price,
            isTaxable: true,
          });
        }
      }

      this._lineItems = currentItems;
    } catch {
      // User cancelled picker
    }
  }

  private _updateLineItem(index: number, patch: Partial<CreateDraftOrderLineItemDto>): void {
    this._lineItems = this._lineItems.map((item, i) => (i === index ? { ...item, ...patch } : item));
  }

  private _updateAddress(target: "billing" | "shipping", patch: Partial<DraftAddressFormState>): void {
    if (target === "billing") {
      this._billingAddress = { ...this._billingAddress, ...patch };
    } else {
      this._shippingAddress = { ...this._shippingAddress, ...patch };
    }
  }

  private _handleCountryChange(target: "billing" | "shipping", countryCode: string): void {
    const normalized = countryCode.trim().toUpperCase();
    const countryMatch = this._countries.find((c) => c.code.toUpperCase() === normalized);
    this._updateAddress(target, {
      countryCode: normalized,
      country: countryMatch?.name ?? normalized,
      regionCode: "",
      countyState: "",
    });
    void this._loadRegionsForCountry(target, normalized);
  }

  private _handleRegionSelect(target: "billing" | "shipping", regionCode: string): void {
    const regions = target === "billing" ? this._billingRegions : this._shippingRegions;
    const match = regions.find((r) => r.regionCode === regionCode);
    this._updateAddress(target, {
      regionCode,
      countyState: match?.name ?? regionCode,
    });
  }

  private _applySavedAddress(target: "billing" | "shipping", addressId: string): void {
    if (!addressId) return;
    const found = this._customerSavedAddresses.find((a) => a.id === addressId);
    if (!found) return;
    const mapped = mapCustomerAddressToForm(found);
    if (target === "billing") {
      this._billingAddress = mapped;
    } else {
      this._shippingAddress = mapped;
    }
    if (mapped.countryCode) {
      void this._loadRegionsForCountry(target, mapped.countryCode);
    }
  }

  private _buildAddressPayload(form: DraftAddressFormState, fallbackEmail?: string, fallbackName?: string): Partial<AddressDto> {
    const normalizedCountryCode = form.countryCode.trim().toUpperCase() || undefined;
    const matchedCountry = normalizedCountryCode
      ? this._countries.find((c) => c.code.toUpperCase() === normalizedCountryCode)?.name
      : undefined;

    return {
      name: form.name.trim() || fallbackName || undefined,
      company: form.company.trim() || undefined,
      addressOne: form.addressOne.trim() || undefined,
      addressTwo: form.addressTwo.trim() || undefined,
      townCity: form.townCity.trim() || undefined,
      countyState: form.countyState.trim() || undefined,
      regionCode: form.regionCode.trim().toUpperCase() || undefined,
      postalCode: form.postalCode.trim() || undefined,
      country: form.country.trim() || matchedCountry || normalizedCountryCode || undefined,
      countryCode: normalizedCountryCode,
      email: fallbackEmail || undefined,
      phone: form.phone.trim() || undefined,
    };
  }

  private async _handleSaveDraft(): Promise<void> {
    if (this._isBusy) return;
    const validItems = this._lineItems.filter((li) => li.name.trim() && li.quantity > 0);
    if (validItems.length === 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloDraftOrders_lineItemRequired", "Line item required"),
          message: localizeTerm(this, "merchelloDraftOrders_lineItemRequiredMessage", "Add at least one named line item."),
        },
      });
      return;
    }
    this._isBusy = true;
    try {
      const reserveMins = Number.parseInt(this._reserveInventoryMinutes, 10);
      const existing = this._editingDraftId ? this._editingDraftSnapshot : null;
      const normalizedEmail = this._customerEmail.trim() || undefined;
      const normalizedName = this._customerName.trim() || this._billingAddress.name.trim() || undefined;
      const billingPayload = this._buildAddressPayload(this._billingAddress, normalizedEmail, normalizedName);
      if (!billingPayload.countryCode) {
        billingPayload.countryCode = "US";
      }
      const shippingPayload = this._shippingSameAsBilling
        ? undefined
        : this._buildAddressPayload(this._shippingAddress, normalizedEmail, normalizedName);

      const payload = {
        customerId: this._selectedCustomerId,
        customerEmail: this._customerEmail.trim() || null,
        billingAddress: billingPayload,
        shippingAddress: shippingPayload,
        shippingSameAsBilling: this._shippingSameAsBilling,
        selectedShippingOptionId: existing?.selectedShippingOptionId ?? null,
        shippingName: existing?.shippingName ?? null,
        discountDescription: existing?.discountDescription ?? null,
        shippingAmount: Number(this._shippingAmount) || 0,
        discountAmount: Number(this._discountAmount) || 0,
        purchaseOrder: this._purchaseOrder.trim() || null,
        notes: this._notes.trim() || null,
        taxExempt: this._taxExempt,
        reserveInventory: this._reserveInventory,
        reserveInventoryMinutes: this._reserveInventory && Number.isFinite(reserveMins) && reserveMins > 0 ? reserveMins : null,
        lineItems: validItems,
      };

      const { data, error } = this._editingDraftId
        ? await MerchelloApi.updateDraftOrder(this._editingDraftId, payload)
        : await MerchelloApi.createDraftOrder(payload);
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: this._editingDraftId
              ? localizeTerm(this, "merchelloDraftOrders_updateFailed", "Update failed")
              : localizeTerm(this, "merchelloDraftOrders_createFailed", "Create failed"),
            message: error?.message ?? localizeTerm(this, "merchelloDraftOrders_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this._showCreateForm = false;
      this._editingDraftId = null;
      this._editingDraftSnapshot = null;
      this._selected = data;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDraftOrders_draftSaved", "Draft saved"),
          message: localizeTerm(this, "merchelloDraftOrders_draftSavedMessage", "Draft %0% saved.", data.draftNumber),
        },
      });
      await this._loadDrafts();
    } finally {
      this._isBusy = false;
    }
  }

  private async _handleGeneratePaymentLink(): Promise<void> {
    if (this._isBusy || !this._selected) return;
    const draftId = this._selected.id;
    this._isBusy = true;
    let shouldReload = false;
    try {
      const expiryHours = Math.max(1, Number(this._linkExpiryHours) || 168);
      const { data, error } = await MerchelloApi.generateDraftOrderPaymentLink(draftId, {
        expiryMinutes: expiryHours * 60,
      });
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloDraftOrders_linkGenerationFailed", "Link generation failed"),
            message: error?.message ?? localizeTerm(this, "merchelloDraftOrders_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDraftOrders_paymentLinkReady", "Payment link ready"),
          message: data.paymentLinkUrl,
        },
      });
      shouldReload = true;
    } finally {
      this._isBusy = false;
    }
    if (shouldReload && this.isConnected) {
      await this._selectDraft(draftId);
      await this._loadDrafts();
    }
  }

  private async _handleConvert(markAsPaid: boolean): Promise<void> {
    if (this._isBusy || !this._selected) return;
    const draftId = this._selected.id;
    this._isBusy = true;
    let shouldReload = false;
    try {
      const { data, error } = await MerchelloApi.convertDraftOrder(draftId, {
        markAsPaid,
        paymentProviderAlias: markAsPaid ? "manual" : null,
      });
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloDraftOrders_conversionFailed", "Conversion failed"),
            message: error?.message ?? localizeTerm(this, "merchelloDraftOrders_unknownError", "Unknown error"),
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDraftOrders_convertedToOrder", "Converted to Order"),
          message: localizeTerm(this, "merchelloDraftOrders_invoiceCreatedMessage", "Invoice %0% created.", data.invoiceNumber),
        },
      });
      shouldReload = true;
    } finally {
      this._isBusy = false;
    }
    if (shouldReload && this.isConnected) {
      await this._selectDraft(draftId);
      await this._loadDrafts();
    }
  }

  private async _handleDownloadQuotePdf(): Promise<void> {
    if (this._isBusy || !this._selected) return;
    const draftId = this._selected.id;
    const draftNumber = this._selected.draftNumber;
    this._isBusy = true;
    try {
      const { blob, error } = await MerchelloApi.downloadDraftOrderQuotePdf(draftId);
      if (!this.isConnected) return;
      if (error || !blob) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloDraftOrders_pdfExportFailed", "PDF export failed"),
            message: error?.message ?? localizeTerm(this, "merchelloDraftOrders_unknownError", "Unknown error"),
          },
        });
        return;
      }
      triggerBlobDownload(blob, `quote-${draftNumber}.pdf`);
    } finally {
      this._isBusy = false;
    }
  }

  private async _confirm(headline: string, content: string, confirmLabel: string): Promise<boolean> {
    if (!this.#modalManager) return true;
    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: { headline, content, confirmLabel, color: "danger" },
    });
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private _localizeDraftStatus(status: string | undefined, statusLabel: string | undefined): string {
    const normalized = (statusLabel || status || "").trim().toLowerCase();
    if (normalized === "open") {
      return localizeTerm(this, "merchelloDraftOrders_statusOpen", "Open");
    }
    if (normalized === "link sent" || normalized === "linksent") {
      return localizeTerm(this, "merchelloDraftOrders_statusLinkSent", "Link Sent");
    }
    return localizeStatusLabel(this, statusLabel || status);
  }

  private async _handleCancel(): Promise<void> {
    if (this._isBusy || !this._selected) return;
    const draftId = this._selected.id;
    const draftNumber = this._selected.draftNumber;
    if (
      !(await this._confirm(
        localizeTerm(this, "merchelloDraftOrders_cancelConfirmHeadline", "Cancel Draft Order"),
        localizeTerm(
          this,
          "merchelloDraftOrders_cancelConfirmMessage",
          "Cancel draft %0%? Any held inventory will be released.",
          draftNumber
        ),
        localizeTerm(this, "merchelloDraftOrders_cancelDraft", "Cancel Draft")
      ))
    ) {
      return;
    }
    if (this._isBusy || !this.isConnected) return;
    this._isBusy = true;
    let shouldReload = false;
    try {
      const { error } = await MerchelloApi.cancelDraftOrder(draftId);
      if (!this.isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloDraftOrders_cancelFailed", "Cancel failed"),
            message: error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDraftOrders_draftCancelled", "Draft cancelled"),
          message: localizeTerm(this, "merchelloDraftOrders_draftCancelledMessage", "The draft order has been cancelled."),
        },
      });
      shouldReload = true;
    } finally {
      this._isBusy = false;
    }
    if (shouldReload && this.isConnected) {
      await this._selectDraft(draftId);
      await this._loadDrafts();
    }
  }

  private async _handleDelete(): Promise<void> {
    if (this._isBusy || !this._selected) return;
    const draftId = this._selected.id;
    const draftNumber = this._selected.draftNumber;
    if (
      !(await this._confirm(
        localizeTerm(this, "merchelloDraftOrders_deleteConfirmHeadline", "Delete Draft Order"),
        localizeTerm(
          this,
          "merchelloDraftOrders_deleteConfirmMessage",
          "Permanently delete draft %0%? This cannot be undone.",
          draftNumber
        ),
        localizeTerm(this, "merchelloDraftOrders_deleteDraft", "Delete Draft")
      ))
    ) {
      return;
    }
    if (this._isBusy || !this.isConnected) return;
    this._isBusy = true;
    try {
      const { error } = await MerchelloApi.deleteDraftOrder(draftId);
      if (!this.isConnected) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloDraftOrders_deleteFailed", "Delete failed"),
            message: error.message,
          },
        });
        return;
      }
      this._selected = null;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDraftOrders_draftDeleted", "Draft deleted"),
          message: localizeTerm(this, "merchelloDraftOrders_draftDeletedMessage", "The draft order was deleted."),
        },
      });
      await this._loadDrafts();
    } finally {
      this._isBusy = false;
    }
  }

  private _getCountrySelectOptions(selectedCode: string): SelectOption[] {
    const normalized = selectedCode.trim().toUpperCase();
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloDraftOrders_selectCountry", "Select country"),
        value: "",
        selected: !normalized,
      },
      ...this._countries.map((country) => ({
        name: `${country.name} (${country.code})`,
        value: country.code,
        selected: country.code.toUpperCase() === normalized,
      })),
    ];

    if (normalized && !this._countries.some((c) => c.code.toUpperCase() === normalized)) {
      options.push({ name: normalized, value: normalized, selected: true });
    }

    return options;
  }

  private _getRegionSelectOptions(regions: SubdivisionInfo[], selectedRegionCode: string): SelectOption[] {
    const normalized = selectedRegionCode.trim().toUpperCase();
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloDraftOrders_selectRegion", "Select county / state"),
        value: "",
        selected: !normalized,
      },
      ...regions.map((region) => ({
        name: region.name,
        value: region.regionCode,
        selected: region.regionCode.toUpperCase() === normalized,
      })),
    ];

    if (normalized && !regions.some((r) => r.regionCode.toUpperCase() === normalized)) {
      options.push({ name: normalized, value: normalized, selected: true });
    }

    return options;
  }

  private _formatSavedAddressOptionLabel(address: CustomerAddressDto): string {
    const prefix = address.label || address.name || "";
    const parts = [address.addressOne, address.townCity, address.countryCode].filter(Boolean).join(", ");
    return [prefix, parts].filter(Boolean).join(" — ");
  }

  private _formatAddressLines(address?: AddressDto | null): string[] {
    if (!address) return [];
    const lines: string[] = [];
    if (address.name) lines.push(address.name);
    if (address.company) lines.push(address.company);
    if (address.addressOne) lines.push(address.addressOne);
    if (address.addressTwo) lines.push(address.addressTwo);
    const cityLine = [address.townCity, address.regionCode || address.countyState, address.postalCode]
      .filter(Boolean)
      .join(", ");
    if (cityLine) lines.push(cityLine);
    const country = address.country || address.countryCode;
    if (country) lines.push(country);
    if (address.phone) lines.push(address.phone);
    return lines;
  }

  private _renderAddressFields(
    target: "billing" | "shipping",
    heading: string,
    address: DraftAddressFormState,
    regions: SubdivisionInfo[],
  ) {
    const fullNameLabel = localizeTerm(this, "merchelloDraftOrders_addressFullName", "Full Name");
    const companyLabel = localizeTerm(this, "merchelloDraftOrders_company", "Company");
    const addressOneLabel = localizeTerm(this, "merchelloDraftOrders_addressLine1", "Address Line 1");
    const addressTwoLabel = localizeTerm(this, "merchelloDraftOrders_addressLine2", "Address Line 2");
    const cityLabel = localizeTerm(this, "merchelloCommon_city", "Town / City");
    const regionLabel = localizeTerm(this, "merchelloCommon_region", "County / State");
    const postalCodeLabel = localizeTerm(this, "merchelloDraftOrders_postalCode", "Postal / ZIP Code");
    const countryLabel = localizeTerm(this, "merchelloCommon_country", "Country");
    const phoneLabel = localizeTerm(this, "merchelloCommon_phone", "Phone");

    const savedOptions: SelectOption[] =
      this._customerSavedAddresses.length > 0
        ? [
            {
              name: localizeTerm(this, "merchelloDraftOrders_applySavedAddress", "Apply saved address..."),
              value: "",
              selected: true,
            },
            ...this._customerSavedAddresses.map((addr) => ({
              name: this._formatSavedAddressOptionLabel(addr),
              value: addr.id,
              selected: false,
            })),
          ]
        : [];

    return html`
      <div class="address-section">
        <div class="section-header">
          <h4>${heading}</h4>
          ${savedOptions.length > 0
            ? html`
                <uui-select
                  class="saved-address-select"
                  label=${localizeTerm(this, "merchelloDraftOrders_applySavedAddress", "Apply saved address...")}
                  .options=${savedOptions}
                  @change=${(e: Event) => {
                    const select = e.target as HTMLSelectElement;
                    this._applySavedAddress(target, select.value);
                    select.value = "";
                  }}
                ></uui-select>
              `
            : nothing}
        </div>
        <div class="grid">
          <label>
            ${fullNameLabel}
            <uui-input
              label=${fullNameLabel}
              .value=${address.name}
              @input=${(e: Event) => this._updateAddress(target, { name: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
          <label>
            ${companyLabel}
            <uui-input
              label=${companyLabel}
              .value=${address.company}
              @input=${(e: Event) => this._updateAddress(target, { company: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
          <label>
            ${addressOneLabel}
            <uui-input
              label=${addressOneLabel}
              .value=${address.addressOne}
              @input=${(e: Event) => this._updateAddress(target, { addressOne: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
          <label>
            ${addressTwoLabel}
            <uui-input
              label=${addressTwoLabel}
              .value=${address.addressTwo}
              @input=${(e: Event) => this._updateAddress(target, { addressTwo: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
          <label>
            ${cityLabel}
            <uui-input
              label=${cityLabel}
              .value=${address.townCity}
              @input=${(e: Event) => this._updateAddress(target, { townCity: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
          <label>
            ${countryLabel}
            ${this._countries.length > 0
              ? html`
                  <uui-select
                    label=${countryLabel}
                    .options=${this._getCountrySelectOptions(address.countryCode)}
                    @change=${(e: Event) =>
                      this._handleCountryChange(target, (e.target as HTMLSelectElement).value)}
                  ></uui-select>
                `
              : html`
                  <uui-input
                    label=${countryLabel}
                    .value=${address.countryCode}
                    @input=${(e: Event) =>
                      this._handleCountryChange(target, (e.target as HTMLInputElement).value)}
                  ></uui-input>
                `}
          </label>
          <label>
            ${regionLabel}
            ${regions.length > 0
              ? html`
                  <uui-select
                    label=${regionLabel}
                    .options=${this._getRegionSelectOptions(regions, address.regionCode)}
                    @change=${(e: Event) =>
                      this._handleRegionSelect(target, (e.target as HTMLSelectElement).value)}
                  ></uui-select>
                `
              : html`
                  <uui-input
                    label=${regionLabel}
                    .value=${address.countyState}
                    @input=${(e: Event) =>
                      this._updateAddress(target, {
                        countyState: (e.target as HTMLInputElement).value,
                        regionCode: "",
                      })}
                  ></uui-input>
                `}
          </label>
          <label>
            ${postalCodeLabel}
            <uui-input
              label=${postalCodeLabel}
              .value=${address.postalCode}
              @input=${(e: Event) => this._updateAddress(target, { postalCode: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
          <label>
            ${phoneLabel}
            <uui-input
              type="tel"
              label=${phoneLabel}
              .value=${address.phone}
              @input=${(e: Event) => this._updateAddress(target, { phone: (e.target as HTMLInputElement).value })}
            ></uui-input>
          </label>
        </div>
      </div>
    `;
  }

  override render() {
    return html`
      <umb-body-layout header-transparent>
        <div class="toolbar">
          <div class="filters">
            <uui-input
              label=${localizeTerm(this, "merchelloDraftOrders_searchLabel", "Search draft orders")}
              placeholder=${localizeTerm(this, "merchelloDraftOrders_searchPlaceholder", "Search draft #, customer, or PO...")}
              .value=${this._search}
              @input=${(e: Event) => {
                this._search = (e.target as HTMLInputElement).value;
                this._scheduleSearch();
              }}
            ></uui-input>
            <select
              aria-label=${localizeTerm(this, "merchelloDraftOrders_filterByStatus", "Filter by status")}
              .value=${this._statusFilter}
              @change=${(e: Event) => {
                this._statusFilter = (e.target as HTMLSelectElement).value;
                this._page = 1;
                void this._loadDrafts();
              }}
            >
              <option value="">${localizeTerm(this, "merchelloDraftOrders_allStatuses", "All statuses")}</option>
              <option value="Open">${localizeTerm(this, "merchelloDraftOrders_statusOpen", "Open")}</option>
              <option value="LinkSent">${localizeTerm(this, "merchelloDraftOrders_statusLinkSent", "Link Sent")}</option>
              <option value="Completed">${localizeTerm(this, "merchelloStatus_completed", "Completed")}</option>
              <option value="Expired">${localizeTerm(this, "merchelloStatus_expired", "Expired")}</option>
              <option value="Cancelled">${localizeTerm(this, "merchelloStatus_cancelled", "Cancelled")}</option>
            </select>
          </div>
          ${this._canWrite
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloDraftOrders_createDraftOrder", "Create Draft Order")}
                  @click=${() => (this._showCreateForm ? (this._showCreateForm = false) : this._openCreateForm())}
                ></uui-button>
              `
            : nothing}
        </div>

        ${this._showCreateForm ? this._renderCreateForm() : nothing}

        <div class="layout ${this._selected ? "has-detail" : ""}">
          <uui-box headline=${localizeTerm(this, "merchelloDraftOrders_headline", "Draft Orders & Quotes")}>
            ${this._isLoading
              ? html`<uui-loader-bar></uui-loader-bar>`
              : this._items.length === 0
                ? html`<p class="empty">${localizeTerm(this, "merchelloDraftOrders_emptyMessage", "No draft orders found. Create a draft quote above.")}</p>`
                : html`
                    <div class="table-container">
                      <uui-table>
                        <uui-table-head>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloDraftOrders_colDraftNumber", "Draft #")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloDraftOrders_customer", "Customer")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloDraftOrders_colItems", "Items")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_total", "Total")}</uui-table-head-cell>
                        </uui-table-head>
                        ${this._items.map(
                          (item) => html`
                            <uui-table-row
                              class="clickable ${this._selected?.id === item.id ? "selected-row" : ""}"
                              @click=${() => void this._selectDraft(item.id)}
                            >
                              <uui-table-cell class="nowrap-col"><strong>${item.draftNumber}</strong></uui-table-cell>
                              <uui-table-cell class="nowrap-col"><uui-tag>${this._localizeDraftStatus(item.status, item.statusLabel)}</uui-tag></uui-table-cell>
                              <uui-table-cell>${item.customerName || item.customerEmail || "—"}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${item.itemCount}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${item.formattedTotal}</uui-table-cell>
                            </uui-table-row>
                          `,
                        )}
                      </uui-table>
                    </div>
                    <merchello-pagination
                      .state=${{
                        page: this._page,
                        pageSize: this._pageSize,
                        totalItems: this._totalItems,
                        totalPages: this._totalPages,
                      }}
                      ?disabled=${this._isLoading || this._isBusy}
                      @page-change=${this._handlePageChange}
                    ></merchello-pagination>
                  `}
          </uui-box>

          ${this._selected ? this._renderDetail(this._selected) : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderCreateForm() {
    const customerNameLabel = localizeTerm(this, "merchelloDraftOrders_customerName", "Customer Name");
    const customerEmailLabel = localizeTerm(this, "merchelloDraftOrders_customerEmail", "Customer Email");
    const poNumberLabel = localizeTerm(this, "merchelloDraftOrders_poNumber", "PO Number");
    const shippingOverrideLabel = localizeTerm(this, "merchelloDraftOrders_shippingOverride", "Shipping Override");
    const discountOverrideLabel = localizeTerm(this, "merchelloDraftOrders_discountOverride", "Discount Override");
    const itemNamePlaceholder = localizeTerm(this, "merchelloDraftOrders_itemNamePlaceholder", "Item Name");
    const skuLabel = localizeTerm(this, "merchelloCommon_sku", "SKU");
    const qtyPlaceholder = localizeTerm(this, "merchelloDraftOrders_qtyPlaceholder", "Qty");
    const unitPricePlaceholder = localizeTerm(this, "merchelloDraftOrders_unitPricePlaceholder", "Unit Price");
    const taxableLabel = localizeTerm(this, "merchelloDraftOrders_taxable", "Taxable");

    return html`
      <uui-box
        headline=${this._editingDraftId
          ? localizeTerm(this, "merchelloDraftOrders_editFormHeadline", "Edit Draft Order / Quote")
          : localizeTerm(this, "merchelloDraftOrders_newFormHeadline", "New Draft Order / B2B Quote")}
        class="form-box"
      >
        <div class="customer-picker-bar">
          <div class="customer-picker-info">
            <strong>${localizeTerm(this, "merchelloDraftOrders_customer", "Customer")}</strong>
            ${this._selectedCustomerId
              ? html`
                  <span class="customer-pill">
                    <uui-icon name="icon-user"></uui-icon>
                    <span>${this._selectedCustomerLabel || this._customerEmail || this._customerName}</span>
                  </span>
                `
              : html`<span class="hint">${localizeTerm(this, "merchelloDraftOrders_customerPickerHint", "Pick an existing customer or enter guest details below.")}</span>`}
          </div>
          <div class="customer-picker-actions">
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloCustomers_selectCustomer", "Select customer")}
              @click=${() => void this._openCustomerPicker()}
            >
              <uui-icon name="icon-search"></uui-icon>
              ${this._selectedCustomerId
                ? localizeTerm(this, "merchelloDraftOrders_changeCustomer", "Change Customer")
                : localizeTerm(this, "merchelloCustomers_selectCustomer", "Select customer")}
            </uui-button>
            ${this._selectedCustomerId
              ? html`
                  <uui-button
                    look="outline"
                    label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                    @click=${this._clearSelectedCustomer}
                  >
                    ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        <div class="grid">
          <label>
            ${customerNameLabel}
            <uui-input
              label=${customerNameLabel}
              .value=${this._customerName}
              @input=${(e: Event) => {
                const value = (e.target as HTMLInputElement).value;
                this._customerName = value;
                if (!this._billingAddress.name) {
                  this._billingAddress = { ...this._billingAddress, name: value };
                }
              }}
            ></uui-input>
          </label>
          <label>
            ${customerEmailLabel}
            <uui-input
              label=${customerEmailLabel}
              type="email"
              .value=${this._customerEmail}
              @input=${(e: Event) => (this._customerEmail = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${poNumberLabel}
            <uui-input
              label=${poNumberLabel}
              .value=${this._purchaseOrder}
              @input=${(e: Event) => (this._purchaseOrder = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${shippingOverrideLabel}
            <uui-input
              label=${shippingOverrideLabel}
              type="number"
              step="0.01"
              .value=${this._shippingAmount}
              @input=${(e: Event) => (this._shippingAmount = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            ${discountOverrideLabel}
            <uui-input
              label=${discountOverrideLabel}
              type="number"
              step="0.01"
              .value=${this._discountAmount}
              @input=${(e: Event) => (this._discountAmount = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
        </div>

        ${this._renderAddressFields(
          "billing",
          localizeTerm(this, "merchelloDraftOrders_billingAddress", "Billing Address"),
          this._billingAddress,
          this._billingRegions,
        )}

        <div class="shipping-same-row">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloDraftOrders_shippingSameAsBilling", "Shipping address same as billing")}
            .checked=${this._shippingSameAsBilling}
            @change=${(e: Event) => {
              this._shippingSameAsBilling = (e.target as HTMLInputElement).checked;
              if (!this._shippingSameAsBilling) {
                const effectiveCode = this._shippingAddress.countryCode || this._billingAddress.countryCode || "US";
                if (!this._shippingAddress.countryCode) {
                  this._shippingAddress = { ...this._shippingAddress, countryCode: effectiveCode };
                }
                if (this._shippingRegions.length === 0) {
                  void this._loadRegionsForCountry("shipping", effectiveCode);
                }
              }
            }}
          ></uui-checkbox>
        </div>

        ${!this._shippingSameAsBilling
          ? this._renderAddressFields(
              "shipping",
              localizeTerm(this, "merchelloDraftOrders_shippingAddress", "Shipping Address"),
              this._shippingAddress,
              this._shippingRegions,
            )
          : nothing}

        <label class="notes-field">
          ${localizeTerm(this, "merchelloDraftOrders_notesTerms", "Notes / Terms")}
          <uui-textarea
            label=${localizeTerm(this, "merchelloDraftOrders_notesLabel", "Draft order notes")}
            rows="2"
            .value=${this._notes}
            @input=${(e: Event) => (this._notes = (e.target as HTMLTextAreaElement).value)}
          ></uui-textarea>
        </label>

        <div class="section-header">
          <h4>${localizeTerm(this, "merchelloDraftOrders_lineItems", "Line Items")}</h4>
          <div class="line-item-toolbar">
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloDraftOrders_pickProducts", "Pick Products")}
              @click=${() => void this._openProductPicker()}
            >
              <uui-icon name="icon-box"></uui-icon>
              ${localizeTerm(this, "merchelloDraftOrders_pickProducts", "Pick Products")}
            </uui-button>
            <uui-button
              look="outline"
              label=${localizeTerm(this, "merchelloDraftOrders_addCustomLineItem", "+ Add Custom Item")}
              @click=${() => (this._lineItems = [...this._lineItems, { name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true }])}
            >
              ${localizeTerm(this, "merchelloDraftOrders_addCustomLineItem", "+ Add Custom Item")}
            </uui-button>
          </div>
        </div>

        ${this._lineItems.map(
          (li, idx) => html`
            <div class="line-row">
              <div class="line-name-cell">
                <uui-input
                  label=${itemNamePlaceholder}
                  placeholder=${itemNamePlaceholder}
                  .value=${li.name}
                  @input=${(e: Event) => this._updateLineItem(idx, { name: (e.target as HTMLInputElement).value })}
                ></uui-input>
                ${li.productId
                  ? html`<uui-tag look="secondary" class="catalog-tag">${localizeTerm(this, "merchelloDraftOrders_catalogProductTag", "Catalog")}</uui-tag>`
                  : nothing}
              </div>
              <uui-input
                label=${skuLabel}
                placeholder=${skuLabel}
                .value=${li.sku ?? ""}
                @input=${(e: Event) => this._updateLineItem(idx, { sku: (e.target as HTMLInputElement).value })}
              ></uui-input>
              <uui-input
                label=${qtyPlaceholder}
                type="number"
                min="1"
                placeholder=${qtyPlaceholder}
                .value=${String(li.quantity)}
                @input=${(e: Event) => this._updateLineItem(idx, { quantity: Number((e.target as HTMLInputElement).value) || 1 })}
              ></uui-input>
              <uui-input
                label=${unitPricePlaceholder}
                type="number"
                step="0.01"
                placeholder=${unitPricePlaceholder}
                .value=${String(li.unitPrice)}
                @input=${(e: Event) => this._updateLineItem(idx, { unitPrice: Number((e.target as HTMLInputElement).value) || 0 })}
              ></uui-input>
              <uui-checkbox
                label=${taxableLabel}
                .checked=${li.isTaxable !== false}
                @change=${(e: Event) => this._updateLineItem(idx, { isTaxable: (e.target as HTMLInputElement).checked })}
              ></uui-checkbox>
              ${this._lineItems.length > 1
                ? html`
                    <uui-button
                      look="secondary"
                      color="danger"
                      compact
                      label=${localizeTerm(this, "merchelloDraftOrders_removeLineItem", "Remove line item")}
                      @click=${() => (this._lineItems = this._lineItems.filter((_, i) => i !== idx))}
                    >×</uui-button>
                  `
                : nothing}
            </div>
          `,
        )}

        <div class="checkbox-row">
          <uui-checkbox
            label=${localizeTerm(this, "merchelloDraftOrders_taxExempt", "Tax exempt (B2B)")}
            .checked=${this._taxExempt}
            @change=${(e: Event) => (this._taxExempt = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
          <uui-checkbox
            label=${localizeTerm(this, "merchelloDraftOrders_holdInventory", "Hold inventory temporarily")}
            .checked=${this._reserveInventory}
            @change=${(e: Event) => (this._reserveInventory = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
          ${this._reserveInventory
            ? html`
                <uui-input
                  type="number"
                  min="5"
                  label=${localizeTerm(this, "merchelloDraftOrders_holdDurationLabel", "Hold duration (minutes)")}
                  placeholder=${localizeTerm(this, "merchelloDraftOrders_holdDurationPlaceholder", "Minutes (e.g. 60)")}
                  .value=${this._reserveInventoryMinutes}
                  @input=${(e: Event) => (this._reserveInventoryMinutes = (e.target as HTMLInputElement).value)}
                ></uui-input>
              `
            : nothing}
        </div>

        <div class="form-actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => {
              this._showCreateForm = false;
              this._editingDraftId = null;
            }}
          ></uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloDraftOrders_saveDraftOrder", "Save Draft Order")}
            ?disabled=${this._isBusy}
            @click=${() => void this._handleSaveDraft()}
          ></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderDetail(draft: DraftOrderDetailDto) {
    const isActionable = draft.status === "Open" || draft.status === "LinkSent";
    const locale = getActiveBackofficeLocale(this);
    const billingLines = this._formatAddressLines(draft.billingAddress);
    const shippingLines = draft.shippingSameAsBilling
      ? billingLines
      : this._formatAddressLines(draft.shippingAddress);

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDraftOrders_detailHeadline", "Draft %0%", draft.draftNumber)}>
        <div slot="header-actions">
          <uui-button
            compact
            look="outline"
            label=${localizeTerm(this, "merchelloCommon_close", "Close")}
            @click=${() => {
              this._selected = null;
            }}
          >
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
        </div>
        <div class="detail-meta">
          <div class="detail-badges">
            <strong>${localizeTerm(this, "merchelloCommon_status", "Status")}:</strong>
            <uui-tag>${this._localizeDraftStatus(draft.status, draft.statusLabel)}</uui-tag>
            ${draft.taxExempt
              ? html`<uui-tag look="secondary">${localizeTerm(this, "merchelloDraftOrders_taxExempt", "Tax exempt (B2B)")}</uui-tag>`
              : nothing}
          </div>
          <div>
            <strong>${localizeTerm(this, "merchelloDraftOrders_customer", "Customer")}:</strong>
            ${draft.customerName || draft.customerEmail || localizeTerm(this, "merchelloDraftOrders_guest", "Guest")}
            ${draft.customerName && draft.customerEmail ? html` <span class="hint">(${draft.customerEmail})</span>` : nothing}
          </div>
          ${draft.purchaseOrder ? html`<div><strong>${localizeTerm(this, "merchelloDraftOrders_poShort", "PO #")}:</strong> ${draft.purchaseOrder}</div>` : nothing}
          ${draft.notes ? html`<div><strong>${localizeTerm(this, "merchelloCommon_notes", "Notes")}:</strong> ${draft.notes}</div>` : nothing}
          <div>
            <strong>${localizeTerm(this, "merchelloCommon_subtotal", "Subtotal")}:</strong> ${formatCurrency(draft.subTotal, draft.currencyCode, draft.currencySymbol)}
            ${draft.discountAmount > 0
              ? html` | <strong>${localizeTerm(this, "merchelloCommon_discount", "Discount")}:</strong> -${formatCurrency(draft.discountAmount, draft.currencyCode, draft.currencySymbol)}`
              : nothing}
            ${draft.shippingAmount > 0
              ? html` | <strong>${localizeTerm(this, "merchelloCommon_shipping", "Shipping")}:</strong> ${formatCurrency(draft.shippingAmount, draft.currencyCode, draft.currencySymbol)}`
              : nothing}
            | <strong>${localizeTerm(this, "merchelloCommon_tax", "Tax")}:</strong> ${formatCurrency(draft.tax, draft.currencyCode, draft.currencySymbol)}
            | <strong>${localizeTerm(this, "merchelloCommon_total", "Total")}:</strong> ${draft.formattedTotal}
          </div>
          ${billingLines.length > 0 || shippingLines.length > 0
            ? html`
                <div class="detail-addresses">
                  ${billingLines.length > 0
                    ? html`
                        <div class="detail-address-card">
                          <strong>${localizeTerm(this, "merchelloDraftOrders_billingAddress", "Billing Address")}</strong>
                          ${billingLines.map((line) => html`<div>${line}</div>`)}
                        </div>
                      `
                    : nothing}
                  ${shippingLines.length > 0
                    ? html`
                        <div class="detail-address-card">
                          <strong>${localizeTerm(this, "merchelloDraftOrders_shippingAddress", "Shipping Address")}</strong>
                          ${draft.shippingSameAsBilling
                            ? html`<div class="hint">${localizeTerm(this, "merchelloDraftOrders_sameAsBilling", "Same as billing")}</div>`
                            : shippingLines.map((line) => html`<div>${line}</div>`)}
                        </div>
                      `
                    : nothing}
                </div>
              `
            : nothing}
          ${draft.paymentLinkUrl
            ? html`
                <div class="link-box">
                  <strong>${localizeTerm(this, "merchelloDraftOrders_paymentLink", "Payment Link")}:</strong>
                  <a href=${draft.paymentLinkUrl} target="_blank" rel="noopener">${draft.paymentLinkUrl}</a>
                  ${draft.paymentLinkExpiresAtUtc
                    ? html`<small>${localizeTerm(this, "merchelloDraftOrders_expiresAt", "Expires %0%", new Date(draft.paymentLinkExpiresAtUtc).toLocaleString(locale))}</small>`
                    : nothing}
                </div>
              `
            : nothing}
        </div>

        <h4>${localizeTerm(this, "merchelloDraftOrders_lineItems", "Line Items")}</h4>
        <ul class="items">
          ${draft.lineItems.map(
            (li) => html`
              <li>
                ${li.quantity} × ${li.name} ${li.sku ? `(${li.sku})` : ""} —
                ${formatCurrency(li.lineTotal ?? li.unitPrice * li.quantity, draft.currencyCode, draft.currencySymbol)}
              </li>
            `,
          )}
        </ul>

        <div class="detail-actions">
          ${this._canExport
            ? html`<uui-button look="secondary" label=${localizeTerm(this, "merchelloDraftOrders_downloadQuotePdf", "Download Quote PDF")} ?disabled=${this._isBusy} @click=${() => void this._handleDownloadQuotePdf()}></uui-button>`
            : nothing}
          ${this._canWrite && isActionable
            ? html`
                <uui-button look="secondary" label=${localizeTerm(this, "merchelloDraftOrders_editDraft", "Edit Draft")} ?disabled=${this._isBusy} @click=${() => this._openEditForm(draft)}></uui-button>
                <div class="row">
                  <uui-input type="number" min="1" label=${localizeTerm(this, "merchelloDraftOrders_expiryHoursLabel", "Expiry (hours)")} .value=${this._linkExpiryHours} @input=${(e: Event) => (this._linkExpiryHours = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="secondary" label=${localizeTerm(this, "merchelloDraftOrders_generatePaymentLink", "Generate Payment Link")} ?disabled=${this._isBusy} @click=${() => void this._handleGeneratePaymentLink()}></uui-button>
                </div>
                <uui-button look="primary" label=${localizeTerm(this, "merchelloDraftOrders_convertToUnpaidInvoice", "Convert to Unpaid Invoice")} ?disabled=${this._isBusy} @click=${() => void this._handleConvert(false)}></uui-button>
                <uui-button look="primary" color="positive" label=${localizeTerm(this, "merchelloDraftOrders_convertAndMarkPaid", "Convert & Mark Paid")} ?disabled=${this._isBusy} @click=${() => void this._handleConvert(true)}></uui-button>
                <uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloDraftOrders_cancelDraft", "Cancel Draft")} ?disabled=${this._isBusy} @click=${() => void this._handleCancel()}></uui-button>
              `
            : nothing}
          ${this._canWrite && draft.status !== "Completed"
            ? html`<uui-button look="outline" color="danger" label=${localizeTerm(this, "merchelloDraftOrders_deleteDraft", "Delete Draft")} ?disabled=${this._isBusy} @click=${() => void this._handleDelete()}></uui-button>`
            : nothing}
        </div>
      </uui-box>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
      :host { display: block; height: 100%; }
      .toolbar { display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 16px; flex-wrap: wrap; }
      .filters { display: flex; gap: 8px; align-items: center; }
      .filters select { padding: 6px 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface); color: var(--uui-color-text); }
      .form-box { margin-bottom: 16px; }
      .customer-picker-bar { display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; padding: 10px 12px; margin-bottom: 14px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface-alt); }
      .customer-picker-info { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; }
      .customer-pill { display: inline-flex; align-items: center; gap: 6px; padding: 2px 10px; border-radius: 999px; background: color-mix(in srgb, var(--uui-color-interactive) 14%, var(--uui-color-surface)); color: var(--uui-color-interactive); font-size: var(--uui-type-small-size); font-weight: 600; }
      .customer-picker-actions { display: flex; gap: 8px; align-items: center; }
      .section-header { display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; margin: 14px 0 8px; }
      .section-header h4 { margin: 0; }
      .saved-address-select { min-width: 220px; }
      .address-section { padding: 12px; margin-bottom: 12px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface-alt); }
      .address-section .section-header { margin-top: 0; }
      .shipping-same-row { margin: 8px 0 12px; }
      .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 12px; margin-bottom: 12px; }
      .grid label, .notes-field { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      .grid uui-input, .grid uui-select { width: 100%; }
      .notes-field { margin-bottom: 12px; }
      .line-item-toolbar { display: flex; gap: 8px; flex-wrap: wrap; }
      .line-row { display: grid; grid-template-columns: 2fr 1fr 0.65fr 0.9fr auto auto; gap: 8px; margin-bottom: 8px; align-items: center; }
      .line-name-cell { display: flex; align-items: center; gap: 6px; min-width: 0; }
      .line-name-cell uui-input { flex: 1 1 auto; }
      .catalog-tag { flex-shrink: 0; }
      .checkbox-row { display: flex; gap: 16px; margin-top: 12px; align-items: center; flex-wrap: wrap; }
      .form-actions, .detail-actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 12px; align-items: center; }
      .layout { display: grid; grid-template-columns: minmax(0, 1fr); gap: 16px; }
      @media (min-width: 1100px) { .layout.has-detail { grid-template-columns: minmax(0, 1.4fr) minmax(360px, 1fr); align-items: start; } }
      uui-table-row.selected-row { background: color-mix(in srgb, var(--uui-color-selected, #3544b1) 8%, transparent); }
      .clickable { cursor: pointer; }
      .detail-meta { display: flex; flex-direction: column; gap: 6px; }
      .detail-badges { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
      .detail-addresses { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 10px; margin-top: 6px; }
      .detail-address-card { padding: 8px 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface-alt); font-size: var(--uui-type-small-size); line-height: 1.45; }
      .detail-address-card strong { display: block; margin-bottom: 4px; }
      .link-box { display: flex; flex-direction: column; gap: 4px; padding: 8px; background: var(--uui-color-surface-alt); border-radius: var(--uui-border-radius); word-break: break-all; }
      .items { padding-inline-start: 18px; margin: 8px 0; }
      .row { display: flex; gap: 8px; align-items: center; }
      .empty, .hint { color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); }
    `,
  ];
}

export default MerchelloDraftOrdersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-draft-orders-list": MerchelloDraftOrdersListElement;
  }
}
