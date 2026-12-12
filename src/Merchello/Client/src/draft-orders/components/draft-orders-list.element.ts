import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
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
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import type { PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";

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
  @state() private _customerEmail = "";
  @state() private _customerName = "";
  @state() private _countryCode = "US";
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

  private _openCreateForm(): void {
    this._editingDraftId = null;
    this._editingDraftSnapshot = null;
    this._customerEmail = "";
    this._customerName = "";
    this._countryCode = "US";
    this._shippingAmount = "0";
    this._discountAmount = "0";
    this._purchaseOrder = "";
    this._notes = "";
    this._taxExempt = false;
    this._reserveInventory = false;
    this._reserveInventoryMinutes = "60";
    this._lineItems = [{ name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true }];
    this._showCreateForm = true;
  }

  private _openEditForm(draft: DraftOrderDetailDto): void {
    this._editingDraftId = draft.id;
    this._editingDraftSnapshot = draft;
    this._customerEmail = draft.customerEmail ?? draft.billingAddress?.email ?? "";
    this._customerName = draft.customerName ?? draft.billingAddress?.name ?? "";
    this._countryCode = draft.billingAddress?.countryCode ?? "US";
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
  }

  private _updateLineItem(index: number, patch: Partial<CreateDraftOrderLineItemDto>): void {
    this._lineItems = this._lineItems.map((item, i) => (i === index ? { ...item, ...patch } : item));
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
      const normalizedName = this._customerName.trim() || undefined;
      const normalizedCountry = this._countryCode.trim().toUpperCase() || "US";
      const mergedBillingAddress = {
        ...(existing?.billingAddress ?? {}),
        name: normalizedName,
        email: normalizedEmail,
        countryCode: normalizedCountry,
      };
      const payload = {
        customerId: existing?.customerId ?? null,
        customerEmail: this._customerEmail.trim() || null,
        billingAddress: mergedBillingAddress,
        shippingAddress: existing && !existing.shippingSameAsBilling
          ? existing.shippingAddress ?? null
          : undefined,
        shippingSameAsBilling: existing ? existing.shippingSameAsBilling : true,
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

        <div class="layout">
          <uui-box headline=${localizeTerm(this, "merchelloDraftOrders_headline", "Draft Orders & Quotes")}>
            ${this._isLoading
              ? html`<uui-loader-bar></uui-loader-bar>`
              : this._items.length === 0
                ? html`<p class="empty">${localizeTerm(this, "merchelloDraftOrders_emptyMessage", "No draft orders found. Create a draft quote above.")}</p>`
                : html`
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloDraftOrders_colDraftNumber", "Draft #")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloDraftOrders_customer", "Customer")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloDraftOrders_colItems", "Items")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_total", "Total")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._items.map(
                        (item) => html`
                          <uui-table-row class="clickable" @click=${() => void this._selectDraft(item.id)}>
                            <uui-table-cell><strong>${item.draftNumber}</strong></uui-table-cell>
                            <uui-table-cell><uui-tag>${this._localizeDraftStatus(item.status, item.statusLabel)}</uui-tag></uui-table-cell>
                            <uui-table-cell>${item.customerName || item.customerEmail || "—"}</uui-table-cell>
                            <uui-table-cell>${item.itemCount}</uui-table-cell>
                            <uui-table-cell>${item.formattedTotal}</uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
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
    const countryCodeLabel = localizeTerm(this, "merchelloDraftOrders_countryCode", "Country Code");
    const poNumberLabel = localizeTerm(this, "merchelloDraftOrders_poNumber", "PO Number");
    const shippingOverrideLabel = localizeTerm(this, "merchelloDraftOrders_shippingOverride", "Shipping Override");
    const discountOverrideLabel = localizeTerm(this, "merchelloDraftOrders_discountOverride", "Discount Override");
    const itemNamePlaceholder = localizeTerm(this, "merchelloDraftOrders_itemNamePlaceholder", "Item Name");
    const skuLabel = localizeTerm(this, "merchelloCommon_sku", "SKU");
    const qtyPlaceholder = localizeTerm(this, "merchelloDraftOrders_qtyPlaceholder", "Qty");
    const unitPricePlaceholder = localizeTerm(this, "merchelloDraftOrders_unitPricePlaceholder", "Unit Price");

    return html`
      <uui-box
        headline=${this._editingDraftId
          ? localizeTerm(this, "merchelloDraftOrders_editFormHeadline", "Edit Draft Order / Quote")
          : localizeTerm(this, "merchelloDraftOrders_newFormHeadline", "New Draft Order / B2B Quote")}
        class="form-box"
      >
        <div class="grid">
          <label>
            ${customerNameLabel}
            <uui-input label=${customerNameLabel} .value=${this._customerName} @input=${(e: Event) => (this._customerName = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            ${customerEmailLabel}
            <uui-input label=${customerEmailLabel} type="email" .value=${this._customerEmail} @input=${(e: Event) => (this._customerEmail = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            ${countryCodeLabel}
            <uui-input label=${countryCodeLabel} .value=${this._countryCode} @input=${(e: Event) => (this._countryCode = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            ${poNumberLabel}
            <uui-input label=${poNumberLabel} .value=${this._purchaseOrder} @input=${(e: Event) => (this._purchaseOrder = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            ${shippingOverrideLabel}
            <uui-input label=${shippingOverrideLabel} type="number" step="0.01" .value=${this._shippingAmount} @input=${(e: Event) => (this._shippingAmount = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            ${discountOverrideLabel}
            <uui-input label=${discountOverrideLabel} type="number" step="0.01" .value=${this._discountAmount} @input=${(e: Event) => (this._discountAmount = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
        </div>

        <label class="notes-field">
          ${localizeTerm(this, "merchelloDraftOrders_notesTerms", "Notes / Terms")}
          <uui-textarea
            label=${localizeTerm(this, "merchelloDraftOrders_notesLabel", "Draft order notes")}
            rows="2"
            .value=${this._notes}
            @input=${(e: Event) => (this._notes = (e.target as HTMLTextAreaElement).value)}
          ></uui-textarea>
        </label>

        <h4>${localizeTerm(this, "merchelloDraftOrders_lineItems", "Line Items")}</h4>
        ${this._lineItems.map(
          (li, idx) => html`
            <div class="line-row">
              <uui-input label=${itemNamePlaceholder} placeholder=${itemNamePlaceholder} .value=${li.name} @input=${(e: Event) => this._updateLineItem(idx, { name: (e.target as HTMLInputElement).value })}></uui-input>
              <uui-input label=${skuLabel} placeholder=${skuLabel} .value=${li.sku ?? ""} @input=${(e: Event) => this._updateLineItem(idx, { sku: (e.target as HTMLInputElement).value })}></uui-input>
              <uui-input label=${qtyPlaceholder} type="number" min="1" placeholder=${qtyPlaceholder} .value=${String(li.quantity)} @input=${(e: Event) => this._updateLineItem(idx, { quantity: Number((e.target as HTMLInputElement).value) || 1 })}></uui-input>
              <uui-input label=${unitPricePlaceholder} type="number" step="0.01" placeholder=${unitPricePlaceholder} .value=${String(li.unitPrice)} @input=${(e: Event) => this._updateLineItem(idx, { unitPrice: Number((e.target as HTMLInputElement).value) || 0 })}></uui-input>
              ${this._lineItems.length > 1
                ? html`<uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloDraftOrders_removeLineItem", "Remove line item")} @click=${() => (this._lineItems = this._lineItems.filter((_, i) => i !== idx))}>×</uui-button>`
                : nothing}
            </div>
          `,
        )}
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloDraftOrders_addLineItem", "+ Add Line Item")}
          @click=${() => (this._lineItems = [...this._lineItems, { name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true }])}
        ></uui-button>

        <div class="checkbox-row">
          <uui-checkbox label=${localizeTerm(this, "merchelloDraftOrders_taxExempt", "Tax exempt (B2B)")} .checked=${this._taxExempt} @change=${(e: Event) => (this._taxExempt = (e.target as HTMLInputElement).checked)}></uui-checkbox>
          <uui-checkbox label=${localizeTerm(this, "merchelloDraftOrders_holdInventory", "Hold inventory temporarily")} .checked=${this._reserveInventory} @change=${(e: Event) => (this._reserveInventory = (e.target as HTMLInputElement).checked)}></uui-checkbox>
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
          <uui-button look="primary" color="positive" label=${localizeTerm(this, "merchelloDraftOrders_saveDraftOrder", "Save Draft Order")} ?disabled=${this._isBusy} @click=${() => void this._handleSaveDraft()}></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderDetail(draft: DraftOrderDetailDto) {
    const isActionable = draft.status === "Open" || draft.status === "LinkSent";
    const locale = getActiveBackofficeLocale(this);
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloDraftOrders_detailHeadline", "Draft %0%", draft.draftNumber)}>
        <div class="detail-meta">
          <div><strong>${localizeTerm(this, "merchelloCommon_status", "Status")}:</strong> <uui-tag>${this._localizeDraftStatus(draft.status, draft.statusLabel)}</uui-tag></div>
          <div><strong>${localizeTerm(this, "merchelloDraftOrders_customer", "Customer")}:</strong> ${draft.customerName || draft.customerEmail || localizeTerm(this, "merchelloDraftOrders_guest", "Guest")}</div>
          ${draft.purchaseOrder ? html`<div><strong>${localizeTerm(this, "merchelloDraftOrders_poShort", "PO #")}:</strong> ${draft.purchaseOrder}</div>` : nothing}
          ${draft.notes ? html`<div><strong>${localizeTerm(this, "merchelloCommon_notes", "Notes")}:</strong> ${draft.notes}</div>` : nothing}
          <div>
            <strong>${localizeTerm(this, "merchelloCommon_subtotal", "Subtotal")}:</strong> ${formatCurrency(draft.subTotal, draft.currencyCode, draft.currencySymbol)}
            | <strong>${localizeTerm(this, "merchelloCommon_tax", "Tax")}:</strong> ${formatCurrency(draft.tax, draft.currencyCode, draft.currencySymbol)}
            | <strong>${localizeTerm(this, "merchelloCommon_total", "Total")}:</strong> ${draft.formattedTotal}
          </div>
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
    css`
      :host { display: block; height: 100%; }
      .toolbar { display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 16px; flex-wrap: wrap; }
      .filters { display: flex; gap: 8px; align-items: center; }
      .filters select { padding: 6px 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface); color: var(--uui-color-text); }
      .form-box { margin-bottom: 16px; }
      .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 12px; margin-bottom: 12px; }
      .grid label, .notes-field { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      .notes-field { margin-bottom: 12px; }
      .line-row { display: grid; grid-template-columns: 2fr 1fr 0.7fr 1fr auto; gap: 8px; margin-bottom: 8px; align-items: center; }
      .checkbox-row { display: flex; gap: 16px; margin-top: 12px; align-items: center; flex-wrap: wrap; }
      .form-actions, .detail-actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 12px; align-items: center; }
      .layout { display: grid; grid-template-columns: 1fr; gap: 16px; }
      @media (min-width: 1100px) { .layout { grid-template-columns: 1.4fr 1fr; align-items: start; } }
      .clickable { cursor: pointer; }
      .detail-meta { display: flex; flex-direction: column; gap: 6px; }
      .link-box { display: flex; flex-direction: column; gap: 4px; padding: 8px; background: var(--uui-color-surface-alt); border-radius: var(--uui-border-radius); word-break: break-all; }
      .items { padding-inline-start: 18px; margin: 8px 0; }
      .row { display: flex; gap: 8px; align-items: center; }
      .empty { color: var(--uui-color-text-alt); }
    `,
  ];
}

export default MerchelloDraftOrdersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-draft-orders-list": MerchelloDraftOrdersListElement;
  }
}
