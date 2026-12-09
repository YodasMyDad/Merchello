import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import type {
  CreateDraftOrderLineItemDto,
  DraftOrderDetailDto,
  DraftOrderListItemDto,
} from "@draft-orders/types/draft-order.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";

@customElement("merchello-draft-orders-list")
export class MerchelloDraftOrdersListElement extends UmbElementMixin(LitElement) {
  @state() private _items: DraftOrderListItemDto[] = [];
  @state() private _selected: DraftOrderDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _isBusy = false;
  @state() private _search = "";
  @state() private _statusFilter = "";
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
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = window.setTimeout(() => {
      this.#searchTimer = null;
      void this._loadDrafts();
    }, 250);
  }

  private async _loadDrafts(): Promise<void> {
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
        page: 1,
        pageSize: 100,
      });
      if (!this.isConnected || requestId !== this.#loadRequestId) return;
      if (error) {
        this.#notificationContext?.peek("danger", { data: { headline: "Error", message: error.message } });
        return;
      }
      this._items = data?.items ?? [];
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
          data: { headline: "Error", message: error?.message ?? "Unable to load draft order." },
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
    const validItems = this._lineItems.filter((li) => li.name.trim() && li.quantity > 0);
    if (validItems.length === 0) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Line item required", message: "Add at least one named line item." },
      });
      return;
    }
    this._isBusy = true;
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
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: this._editingDraftId ? "Update failed" : "Create failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this._showCreateForm = false;
    this._editingDraftId = null;
    this._editingDraftSnapshot = null;
    this._selected = data;
    this.#notificationContext?.peek("positive", {
      data: { headline: "Draft saved", message: `Draft ${data.draftNumber} saved.` },
    });
    await this._loadDrafts();
  }

  private async _handleGeneratePaymentLink(): Promise<void> {
    if (!this._selected) return;
    this._isBusy = true;
    const expiryHours = Math.max(1, Number(this._linkExpiryHours) || 168);
    const { data, error } = await MerchelloApi.generateDraftOrderPaymentLink(this._selected.id, {
      expiryMinutes: expiryHours * 60,
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Link generation failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this.#notificationContext?.peek("positive", {
      data: { headline: "Payment link ready", message: data.paymentLinkUrl },
    });
    await this._selectDraft(this._selected.id);
    await this._loadDrafts();
  }

  private async _handleConvert(markAsPaid: boolean): Promise<void> {
    if (!this._selected) return;
    this._isBusy = true;
    const { data, error } = await MerchelloApi.convertDraftOrder(this._selected.id, {
      markAsPaid,
      paymentProviderAlias: markAsPaid ? "manual" : null,
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Conversion failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this.#notificationContext?.peek("positive", {
      data: { headline: "Converted to Order", message: `Invoice ${data.invoiceNumber} created.` },
    });
    await this._selectDraft(this._selected.id);
    await this._loadDrafts();
  }

  private async _handleDownloadQuotePdf(): Promise<void> {
    if (!this._selected) return;
    this._isBusy = true;
    const { blob, error } = await MerchelloApi.downloadDraftOrderQuotePdf(this._selected.id);
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "PDF export failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = `quote-${this._selected.draftNumber}.pdf`;
    a.click();
    URL.revokeObjectURL(url);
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

  private async _handleCancel(): Promise<void> {
    if (!this._selected) return;
    if (!(await this._confirm("Cancel Draft Order", `Cancel draft ${this._selected.draftNumber}? Any held inventory will be released.`, "Cancel Draft"))) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.cancelDraftOrder(this._selected.id);
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error) {
      this.#notificationContext?.peek("danger", { data: { headline: "Cancel failed", message: error.message } });
      return;
    }
    this.#notificationContext?.peek("positive", { data: { headline: "Draft cancelled", message: "The draft order has been cancelled." } });
    await this._selectDraft(this._selected.id);
    await this._loadDrafts();
  }

  private async _handleDelete(): Promise<void> {
    if (!this._selected) return;
    if (!(await this._confirm("Delete Draft Order", `Permanently delete draft ${this._selected.draftNumber}? This cannot be undone.`, "Delete Draft"))) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deleteDraftOrder(this._selected.id);
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error) {
      this.#notificationContext?.peek("danger", { data: { headline: "Delete failed", message: error.message } });
      return;
    }
    this._selected = null;
    this.#notificationContext?.peek("positive", { data: { headline: "Draft deleted", message: "The draft order was deleted." } });
    await this._loadDrafts();
  }

  override render() {
    return html`
      <umb-body-layout header-transparent>
        <div class="toolbar">
          <div class="filters">
            <uui-input
              label="Search draft orders"
              placeholder="Search draft #, customer, or PO..."
              .value=${this._search}
              @input=${(e: Event) => {
                this._search = (e.target as HTMLInputElement).value;
                this._scheduleSearch();
              }}
            ></uui-input>
            <select
              aria-label="Filter by status"
              .value=${this._statusFilter}
              @change=${(e: Event) => {
                this._statusFilter = (e.target as HTMLSelectElement).value;
                void this._loadDrafts();
              }}
            >
              <option value="">All statuses</option>
              <option value="Open">Open</option>
              <option value="LinkSent">Link Sent</option>
              <option value="Completed">Completed</option>
              <option value="Expired">Expired</option>
              <option value="Cancelled">Cancelled</option>
            </select>
          </div>
          ${this._canWrite
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Create Draft Order"
                  @click=${() => (this._showCreateForm ? (this._showCreateForm = false) : this._openCreateForm())}
                ></uui-button>
              `
            : nothing}
        </div>

        ${this._showCreateForm ? this._renderCreateForm() : nothing}

        <div class="layout">
          <uui-box headline="Draft Orders &amp; Quotes">
            ${this._isLoading
              ? html`<uui-loader-bar></uui-loader-bar>`
              : this._items.length === 0
                ? html`<p class="empty">No draft orders found. Create a draft quote above.</p>`
                : html`
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>Draft #</uui-table-head-cell>
                        <uui-table-head-cell>Status</uui-table-head-cell>
                        <uui-table-head-cell>Customer</uui-table-head-cell>
                        <uui-table-head-cell>Items</uui-table-head-cell>
                        <uui-table-head-cell>Total</uui-table-head-cell>
                      </uui-table-head>
                      ${this._items.map(
                        (item) => html`
                          <uui-table-row class="clickable" @click=${() => void this._selectDraft(item.id)}>
                            <uui-table-cell><strong>${item.draftNumber}</strong></uui-table-cell>
                            <uui-table-cell><uui-tag>${item.statusLabel}</uui-tag></uui-table-cell>
                            <uui-table-cell>${item.customerName || item.customerEmail || "—"}</uui-table-cell>
                            <uui-table-cell>${item.itemCount}</uui-table-cell>
                            <uui-table-cell>${item.formattedTotal}</uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  `}
          </uui-box>

          ${this._selected ? this._renderDetail(this._selected) : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderCreateForm() {
    return html`
      <uui-box headline=${this._editingDraftId ? "Edit Draft Order / Quote" : "New Draft Order / B2B Quote"} class="form-box">
        <div class="grid">
          <label>
            Customer Name
            <uui-input .value=${this._customerName} @input=${(e: Event) => (this._customerName = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            Customer Email
            <uui-input type="email" .value=${this._customerEmail} @input=${(e: Event) => (this._customerEmail = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            Country Code
            <uui-input .value=${this._countryCode} @input=${(e: Event) => (this._countryCode = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            PO Number
            <uui-input .value=${this._purchaseOrder} @input=${(e: Event) => (this._purchaseOrder = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            Shipping Override
            <uui-input type="number" step="0.01" .value=${this._shippingAmount} @input=${(e: Event) => (this._shippingAmount = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
          <label>
            Discount Override
            <uui-input type="number" step="0.01" .value=${this._discountAmount} @input=${(e: Event) => (this._discountAmount = (e.target as HTMLInputElement).value)}></uui-input>
          </label>
        </div>

        <label class="notes-field">
          Notes / Terms
          <uui-textarea
            label="Draft order notes"
            rows="2"
            .value=${this._notes}
            @input=${(e: Event) => (this._notes = (e.target as HTMLTextAreaElement).value)}
          ></uui-textarea>
        </label>

        <h4>Line Items</h4>
        ${this._lineItems.map(
          (li, idx) => html`
            <div class="line-row">
              <uui-input placeholder="Item Name" .value=${li.name} @input=${(e: Event) => this._updateLineItem(idx, { name: (e.target as HTMLInputElement).value })}></uui-input>
              <uui-input placeholder="SKU" .value=${li.sku ?? ""} @input=${(e: Event) => this._updateLineItem(idx, { sku: (e.target as HTMLInputElement).value })}></uui-input>
              <uui-input type="number" min="1" placeholder="Qty" .value=${String(li.quantity)} @input=${(e: Event) => this._updateLineItem(idx, { quantity: Number((e.target as HTMLInputElement).value) || 1 })}></uui-input>
              <uui-input type="number" step="0.01" placeholder="Unit Price" .value=${String(li.unitPrice)} @input=${(e: Event) => this._updateLineItem(idx, { unitPrice: Number((e.target as HTMLInputElement).value) || 0 })}></uui-input>
              ${this._lineItems.length > 1
                ? html`<uui-button look="secondary" color="danger" label="×" @click=${() => (this._lineItems = this._lineItems.filter((_, i) => i !== idx))}></uui-button>`
                : nothing}
            </div>
          `,
        )}
        <uui-button
          look="secondary"
          label="+ Add Line Item"
          @click=${() => (this._lineItems = [...this._lineItems, { name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true }])}
        ></uui-button>

        <div class="checkbox-row">
          <uui-checkbox label="Tax exempt (B2B)" .checked=${this._taxExempt} @change=${(e: Event) => (this._taxExempt = (e.target as HTMLInputElement).checked)}></uui-checkbox>
          <uui-checkbox label="Hold inventory temporarily" .checked=${this._reserveInventory} @change=${(e: Event) => (this._reserveInventory = (e.target as HTMLInputElement).checked)}></uui-checkbox>
          ${this._reserveInventory
            ? html`
                <uui-input
                  type="number"
                  min="5"
                  label="Hold duration (minutes)"
                  placeholder="Minutes (e.g. 60)"
                  .value=${this._reserveInventoryMinutes}
                  @input=${(e: Event) => (this._reserveInventoryMinutes = (e.target as HTMLInputElement).value)}
                ></uui-input>
              `
            : nothing}
        </div>

        <div class="form-actions">
          <uui-button
            look="secondary"
            label="Cancel"
            @click=${() => {
              this._showCreateForm = false;
              this._editingDraftId = null;
            }}
          ></uui-button>
          <uui-button look="primary" color="positive" label="Save Draft Order" ?disabled=${this._isBusy} @click=${() => void this._handleSaveDraft()}></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderDetail(draft: DraftOrderDetailDto) {
    const isActionable = draft.status === "Open" || draft.status === "LinkSent";
    return html`
      <uui-box headline="Draft ${draft.draftNumber}">
        <div class="detail-meta">
          <div><strong>Status:</strong> <uui-tag>${draft.statusLabel}</uui-tag></div>
          <div><strong>Customer:</strong> ${draft.customerName || draft.customerEmail || "Guest"}</div>
          ${draft.purchaseOrder ? html`<div><strong>PO #:</strong> ${draft.purchaseOrder}</div>` : nothing}
          ${draft.notes ? html`<div><strong>Notes:</strong> ${draft.notes}</div>` : nothing}
          <div>
            <strong>Subtotal:</strong> ${formatCurrency(draft.subTotal, draft.currencyCode, draft.currencySymbol)}
            | <strong>Tax:</strong> ${formatCurrency(draft.tax, draft.currencyCode, draft.currencySymbol)}
            | <strong>Total:</strong> ${draft.formattedTotal}
          </div>
          ${draft.paymentLinkUrl
            ? html`
                <div class="link-box">
                  <strong>Payment Link:</strong>
                  <a href=${draft.paymentLinkUrl} target="_blank" rel="noopener">${draft.paymentLinkUrl}</a>
                  ${draft.paymentLinkExpiresAtUtc ? html`<small>Expires ${new Date(draft.paymentLinkExpiresAtUtc).toLocaleString()}</small>` : nothing}
                </div>
              `
            : nothing}
        </div>

        <h4>Line Items</h4>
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
            ? html`<uui-button look="secondary" label="Download Quote PDF" ?disabled=${this._isBusy} @click=${() => void this._handleDownloadQuotePdf()}></uui-button>`
            : nothing}
          ${this._canWrite && isActionable
            ? html`
                <uui-button look="secondary" label="Edit Draft" ?disabled=${this._isBusy} @click=${() => this._openEditForm(draft)}></uui-button>
                <div class="row">
                  <uui-input type="number" min="1" label="Expiry (hours)" .value=${this._linkExpiryHours} @input=${(e: Event) => (this._linkExpiryHours = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="secondary" label="Generate Payment Link" ?disabled=${this._isBusy} @click=${() => void this._handleGeneratePaymentLink()}></uui-button>
                </div>
                <uui-button look="primary" label="Convert to Unpaid Invoice" ?disabled=${this._isBusy} @click=${() => void this._handleConvert(false)}></uui-button>
                <uui-button look="primary" color="positive" label="Convert & Mark Paid" ?disabled=${this._isBusy} @click=${() => void this._handleConvert(true)}></uui-button>
                <uui-button look="secondary" color="danger" label="Cancel Draft" ?disabled=${this._isBusy} @click=${() => void this._handleCancel()}></uui-button>
              `
            : nothing}
          ${this._canWrite && draft.status !== "Completed"
            ? html`<uui-button look="outline" color="danger" label="Delete Draft" ?disabled=${this._isBusy} @click=${() => void this._handleDelete()}></uui-button>`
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
      .items { padding-left: 18px; margin: 8px 0; }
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
