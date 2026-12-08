import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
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

  // Create Draft Order state
  @state() private _customerEmail = "";
  @state() private _customerName = "";
  @state() private _countryCode = "US";
  @state() private _shippingAmount = "0";
  @state() private _discountAmount = "0";
  @state() private _purchaseOrder = "";
  @state() private _notes = "";
  @state() private _taxExempt = false;
  @state() private _reserveInventory = false;
  @state() private _lineItems: CreateDraftOrderLineItemDto[] = [
    { name: "", sku: "", quantity: 1, unitPrice: 0, isTaxable: true },
  ];

  // Payment link expiry (hours)
  @state() private _linkExpiryHours = "168";

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadDrafts();
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
  }

  private get _canExport(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead);
  }

  private async _loadDrafts(): Promise<void> {
    this._isLoading = true;
    const { data, error } = await MerchelloApi.getDraftOrders({
      search: this._search.trim() || undefined,
      status: this._statusFilter || undefined,
      page: 1,
      pageSize: 100,
    });
    if (!this.isConnected) return;
    this._isLoading = false;
    if (error) {
      this.#notificationContext?.peek("danger", { data: { headline: "Error", message: error.message } });
      return;
    }
    this._items = data?.items ?? [];
  }

  private async _selectDraft(id: string): Promise<void> {
    this._isBusy = true;
    const { data, error } = await MerchelloApi.getDraftOrder(id);
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Error", message: error?.message ?? "Unable to load draft order." },
      });
      return;
    }
    this._selected = data;
  }

  private _updateLineItem(index: number, patch: Partial<CreateDraftOrderLineItemDto>): void {
    this._lineItems = this._lineItems.map((item, i) => (i === index ? { ...item, ...patch } : item));
  }

  private async _handleCreateDraft(): Promise<void> {
    const validItems = this._lineItems.filter((li) => li.name.trim() && li.quantity > 0);
    if (validItems.length === 0) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Line item required", message: "Add at least one named line item." },
      });
      return;
    }
    this._isBusy = true;
    const { data, error } = await MerchelloApi.createDraftOrder({
      customerEmail: this._customerEmail.trim() || null,
      billingAddress: {
        name: this._customerName.trim() || undefined,
        email: this._customerEmail.trim() || undefined,
        countryCode: this._countryCode.trim().toUpperCase() || "US",
      },
      shippingSameAsBilling: true,
      shippingAmount: Number(this._shippingAmount) || 0,
      discountAmount: Number(this._discountAmount) || 0,
      purchaseOrder: this._purchaseOrder.trim() || null,
      notes: this._notes.trim() || null,
      taxExempt: this._taxExempt,
      reserveInventory: this._reserveInventory,
      lineItems: validItems,
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Create failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this._showCreateForm = false;
    this._selected = data;
    this.#notificationContext?.peek("positive", {
      data: { headline: "Draft created", message: `Draft ${data.draftNumber} saved.` },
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
      paymentReference: markAsPaid ? "Backoffice manual settlement" : null,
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

  private async _handleCancel(): Promise<void> {
    if (!this._selected) return;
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
                void this._loadDrafts();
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
                  @click=${() => (this._showCreateForm = !this._showCreateForm)}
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
      <uui-box headline="New Draft Order / B2B Quote" class="form-box">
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
        </div>

        <div class="form-actions">
          <uui-button look="secondary" label="Cancel" @click=${() => (this._showCreateForm = false)}></uui-button>
          <uui-button look="primary" color="positive" label="Save Draft Order" ?disabled=${this._isBusy} @click=${() => void this._handleCreateDraft()}></uui-button>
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
          <div><strong>Subtotal:</strong> ${draft.currencySymbol}${draft.subTotal.toFixed(2)} | <strong>Tax:</strong> ${draft.currencySymbol}${draft.tax.toFixed(2)} | <strong>Total:</strong> ${draft.formattedTotal}</div>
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
            (li) => html`<li>${li.quantity} × ${li.name} ${li.sku ? `(${li.sku})` : ""} — ${draft.currencySymbol}${(li.unitPrice * li.quantity).toFixed(2)}</li>`,
          )}
        </ul>

        <div class="detail-actions">
          ${this._canExport
            ? html`<uui-button look="secondary" label="Download Quote PDF" ?disabled=${this._isBusy} @click=${() => void this._handleDownloadQuotePdf()}></uui-button>`
            : nothing}
          ${this._canWrite && isActionable
            ? html`
                <div class="row">
                  <uui-input type="number" min="1" label="Expiry (hours)" .value=${this._linkExpiryHours} @input=${(e: Event) => (this._linkExpiryHours = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="secondary" label="Generate Payment Link" ?disabled=${this._isBusy} @click=${() => void this._handleGeneratePaymentLink()}></uui-button>
                </div>
                <uui-button look="primary" label="Convert to Unpaid Invoice" ?disabled=${this._isBusy} @click=${() => void this._handleConvert(false)}></uui-button>
                <uui-button look="primary" color="positive" label="Convert & Mark Paid" ?disabled=${this._isBusy} @click=${() => void this._handleConvert(true)}></uui-button>
                <uui-button look="secondary" color="danger" label="Cancel Draft" ?disabled=${this._isBusy} @click=${() => void this._handleCancel()}></uui-button>
              `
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
      .grid label { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      .line-row { display: grid; grid-template-columns: 2fr 1fr 0.7fr 1fr auto; gap: 8px; margin-bottom: 8px; align-items: center; }
      .checkbox-row { display: flex; gap: 16px; margin-top: 12px; }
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
