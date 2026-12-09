import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import {
  normalizeGiftCardStatus,
  type BulkGenerateGiftCardsResultDto,
  type GiftCardDetailDto,
  type GiftCardListItemDto,
} from "@gift-cards/types/gift-card.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getActiveStoreId } from "@stores/services/active-store.store.js";
import "@extensions/components/merchello-extension-slots.element.js";

@customElement("merchello-gift-cards-list")
export class MerchelloGiftCardsListElement extends UmbElementMixin(LitElement) {
  @state() private _items: GiftCardListItemDto[] = [];
  @state() private _selectedIds: string[] = [];
  @state() private _selectedCard: GiftCardDetailDto | null = null;
  @state() private _oneTimePin: string | null = null;
  @state() private _bulkGeneratedResult: BulkGenerateGiftCardsResultDto | null = null;
  @state() private _isLoading = true;
  @state() private _isBusy = false;
  @state() private _search = "";
  @state() private _statusFilter = "";
  @state() private _showIssueForm = false;
  @state() private _showBulkForm = false;

  // Issue single card form state
  @state() private _issueBalance = "50";
  @state() private _issueEmail = "";
  @state() private _issueName = "";
  @state() private _issueMessage = "";
  @state() private _issueGeneratePin = false;
  @state() private _issueActivateNow = true;

  // Bulk generate state
  @state() private _bulkCount = "10";
  @state() private _bulkBalance = "25";
  @state() private _bulkBatch = "";
  @state() private _bulkGeneratePin = false;

  // Reload / adjust state
  @state() private _reloadAmount = "25";
  @state() private _adjustAmount = "";
  @state() private _adjustReason = "";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadRequestId = 0;
  #selectRequestId = 0;
  #searchTimer: number | null = null;
  private readonly _onStoreChanged = () => {
    this.#selectRequestId++;
    this._selectedCard = null;
    this._selectedIds = [];
    this._items = [];
    this._oneTimePin = null;
    this._bulkGeneratedResult = null;
    void this._loadGiftCards();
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
    void this._loadGiftCards();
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
    return this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite);
  }

  private _scheduleSearch(): void {
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = window.setTimeout(() => {
      this.#searchTimer = null;
      void this._loadGiftCards();
    }, 250);
  }

  private async _loadGiftCards(): Promise<void> {
    if (this.#searchTimer !== null) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    try {
      const { data, error } = await MerchelloApi.getGiftCards({
        search: this._search.trim() || undefined,
        status: this._statusFilter ? Number(this._statusFilter) : undefined,
        page: 1,
        pageSize: 100,
      });
      if (!this.isConnected || requestId !== this.#loadRequestId) return;
      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Error", message: error.message },
        });
        return;
      }
      this._items = data?.items ?? [];
    } finally {
      if (this.isConnected && requestId === this.#loadRequestId) {
        this._isLoading = false;
      }
    }
  }

  private async _selectCard(id: string): Promise<void> {
    const requestId = ++this.#selectRequestId;
    this._isBusy = true;
    this._oneTimePin = null;
    try {
      const { data, error } = await MerchelloApi.getGiftCard(id);
      if (!this.isConnected || requestId !== this.#selectRequestId) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Error", message: error?.message ?? "Unable to load gift card." },
        });
        return;
      }
      this._selectedCard = data;
    } finally {
      if (this.isConnected && requestId === this.#selectRequestId) {
        this._isBusy = false;
      }
    }
  }

  private _toggleSelectedId(id: string, checked: boolean): void {
    if (checked) {
      this._selectedIds = this._selectedIds.includes(id) ? this._selectedIds : [...this._selectedIds, id];
    } else {
      this._selectedIds = this._selectedIds.filter((x) => x !== id);
    }
  }

  private async _handleIssueCard(): Promise<void> {
    const balance = Number(this._issueBalance);
    if (!Number.isFinite(balance) || balance <= 0) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Initial balance must be greater than zero." },
      });
      return;
    }
    this._isBusy = true;
    const { data, error } = await MerchelloApi.createGiftCard({
      initialBalance: balance,
      recipientEmail: this._issueEmail.trim() || null,
      recipientName: this._issueName.trim() || null,
      personalMessage: this._issueMessage.trim() || null,
      generatePin: this._issueGeneratePin,
      activateImmediately: this._issueActivateNow,
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to issue gift card", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this._oneTimePin = data.generatedPin ?? null;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Gift card issued",
        message: data.generatedPin ? `Code: ${data.code} (PIN: ${data.generatedPin} — shown once)` : `Code: ${data.code}`,
      },
    });
    this._showIssueForm = false;
    this._selectedCard = data;
    await this._loadGiftCards();
  }

  private async _handleBulkGenerate(): Promise<void> {
    const count = Number(this._bulkCount);
    const balance = Number(this._bulkBalance);
    if (!Number.isFinite(count) || count < 1 || !Number.isFinite(balance) || balance <= 0) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Enter a valid card count (at least 1) and positive initial balance." },
      });
      return;
    }
    this._isBusy = true;
    const { data, error } = await MerchelloApi.bulkGenerateGiftCards({
      count,
      initialBalance: balance,
      batchNumber: this._bulkBatch.trim() || null,
      generatePin: this._bulkGeneratePin,
      activateImmediately: true,
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Bulk generation failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this._bulkGeneratedResult = data;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Batch generated",
        message: `Created ${data.generatedCount} gift cards in batch ${data.batchNumber}.`,
      },
    });
    this._showBulkForm = false;
    await this._loadGiftCards();
  }

  private async _handleReload(): Promise<void> {
    if (!this._selectedCard) return;
    const amount = Number(this._reloadAmount);
    if (!Number.isFinite(amount) || amount <= 0) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Reload amount must be greater than zero." },
      });
      return;
    }
    this._isBusy = true;
    const { data, error } = await MerchelloApi.reloadGiftCard(this._selectedCard.id, {
      amount,
      description: "Backoffice reload",
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Reload failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this._selectedCard = data;
    this.#notificationContext?.peek("positive", { data: { headline: "Balance reloaded", message: "Gift card balance updated." } });
    await this._loadGiftCards();
  }

  private async _handleAdjust(): Promise<void> {
    if (!this._selectedCard) return;
    const deltaAmount = Number(this._adjustAmount);
    if (!Number.isFinite(deltaAmount) || deltaAmount === 0 || !this._adjustReason.trim()) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Provide a non-zero adjustment amount and a reason." },
      });
      return;
    }
    this._isBusy = true;
    const { data, error } = await MerchelloApi.adjustGiftCardBalance(this._selectedCard.id, {
      deltaAmount,
      reason: this._adjustReason.trim(),
    });
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Adjustment failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this._selectedCard = data;
    this._adjustAmount = "";
    this._adjustReason = "";
    this.#notificationContext?.peek("positive", { data: { headline: "Balance adjusted", message: "Gift card adjustment recorded." } });
    await this._loadGiftCards();
  }

  private async _handleLifecycle(action: "activate" | "suspend" | "cancel"): Promise<void> {
    if (!this._selectedCard) return;
    if ((action === "suspend" || action === "cancel") && this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: action === "suspend" ? "Suspend Gift Card" : "Cancel Gift Card",
          content:
            action === "suspend"
              ? `Suspend gift card ${this._selectedCard.maskedCode}? It cannot be redeemed while suspended.`
              : `Permanently cancel gift card ${this._selectedCard.maskedCode}? Any remaining balance will no longer be redeemable.`,
          confirmLabel: action === "suspend" ? "Suspend" : "Cancel Card",
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }

    this._isBusy = true;
    const res =
      action === "activate"
        ? await MerchelloApi.activateGiftCard(this._selectedCard.id)
        : action === "suspend"
          ? await MerchelloApi.suspendGiftCard(this._selectedCard.id, "Suspended in Backoffice")
          : await MerchelloApi.cancelGiftCard(this._selectedCard.id, "Cancelled in Backoffice");
    if (!this.isConnected) return;
    this._isBusy = false;
    if (res.error || !res.data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Action failed", message: res.error?.message ?? "Unknown error" },
      });
      return;
    }
    this._selectedCard = res.data;
    this.#notificationContext?.peek("positive", { data: { headline: `Gift card ${action}d`, message: "Gift card status updated." } });
    await this._loadGiftCards();
  }

  override render() {
    return html`
      <umb-body-layout header-transparent>
        <div class="toolbar">
          <div class="filters">
            <uui-input
              label="Search gift cards"
              placeholder="Search code, recipient, or batch..."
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
                void this._loadGiftCards();
              }}
            >
              <option value="">All statuses</option>
              <option value="10">Active</option>
              <option value="0">Inactive</option>
              <option value="20">Depleted</option>
              <option value="30">Expired</option>
              <option value="40">Suspended</option>
              <option value="50">Cancelled</option>
            </select>
          </div>
          <div class="actions">
            <merchello-bulk-actions-slot
              target="gift-cards"
              .storeId=${getActiveStoreId()}
              .selectedIds=${this._selectedIds}
              @merchello-bulk-action=${() => {
                this._selectedIds = [];
                void this._loadGiftCards();
              }}
            ></merchello-bulk-actions-slot>
            ${this._canWrite
              ? html`
                  <uui-button
                    look="secondary"
                    label="Bulk Generate"
                    @click=${() => {
                      this._showBulkForm = !this._showBulkForm;
                      this._showIssueForm = false;
                    }}
                  ></uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    label="Issue Gift Card"
                    @click=${() => {
                      this._showIssueForm = !this._showIssueForm;
                      this._showBulkForm = false;
                    }}
                  ></uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._showIssueForm ? this._renderIssueForm() : nothing}
        ${this._showBulkForm ? this._renderBulkForm() : nothing}
        ${this._bulkGeneratedResult
          ? html`
              <uui-box headline="Generated Batch: ${this._bulkGeneratedResult.batchNumber} (One-Time Codes &amp; PINs)">
                <p>Save or copy these codes and one-time PINs now — PINs are hashed and cannot be displayed again.</p>
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Code</uui-table-head-cell>
                    <uui-table-head-cell>One-Time PIN</uui-table-head-cell>
                    <uui-table-head-cell>Initial Balance</uui-table-head-cell>
                  </uui-table-head>
                  ${this._bulkGeneratedResult.giftCards.map(
                    (gc) => html`
                      <uui-table-row>
                        <uui-table-cell><code>${gc.code}</code></uui-table-cell>
                        <uui-table-cell>${gc.generatedPin ? html`<code>${gc.generatedPin}</code>` : "—"}</uui-table-cell>
                        <uui-table-cell>${formatCurrency(gc.initialBalance, gc.currencyCode)}</uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
                <div style="margin-top: var(--uui-size-space-3); display: flex; gap: var(--uui-size-space-2);">
                  <uui-button
                    look="secondary"
                    label="Copy CSV"
                    @click=${() => {
                      const rows = ["Code,PIN,InitialBalance,Currency"];
                      for (const gc of this._bulkGeneratedResult?.giftCards ?? []) {
                        rows.push(`${gc.code},${gc.generatedPin ?? ""},${gc.initialBalance},${gc.currencyCode}`);
                      }
                      void navigator.clipboard?.writeText(rows.join("\n"));
                      this.#notificationContext?.peek("positive", {
                        data: { headline: "Copied", message: "Batch codes copied to clipboard as CSV." },
                      });
                    }}
                  ></uui-button>
                  <uui-button
                    look="outline"
                    label="Dismiss"
                    @click=${() => (this._bulkGeneratedResult = null)}
                  ></uui-button>
                </div>
              </uui-box>
            `
          : nothing}

        <div class="layout">
          <uui-box headline="Issued Gift Cards">
            ${this._isLoading
              ? html`<uui-loader-bar></uui-loader-bar>`
              : this._items.length === 0
                ? html`<p class="empty">No gift cards found. Issue your first gift card above.</p>`
                : html`
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell style="width: 36px;"></uui-table-head-cell>
                        <uui-table-head-cell>Code</uui-table-head-cell>
                        <uui-table-head-cell>Status</uui-table-head-cell>
                        <uui-table-head-cell>Recipient</uui-table-head-cell>
                        <uui-table-head-cell>Balance</uui-table-head-cell>
                        <uui-table-head-cell>Created</uui-table-head-cell>
                      </uui-table-head>
                      ${this._items.map(
                        (item) => html`
                          <uui-table-row
                            class="clickable"
                            @click=${() => void this._selectCard(item.id)}
                          >
                            <uui-table-cell @click=${(e: Event) => e.stopPropagation()}>
                              <uui-checkbox
                                aria-label=${`Select ${item.maskedCode}`}
                                .checked=${this._selectedIds.includes(item.id)}
                                @change=${(e: Event) =>
                                  this._toggleSelectedId(item.id, (e.target as HTMLInputElement).checked)}
                              ></uui-checkbox>
                            </uui-table-cell>
                            <uui-table-cell><code>${item.maskedCode}</code></uui-table-cell>
                            <uui-table-cell><uui-tag>${item.statusLabel || normalizeGiftCardStatus(item.status)}</uui-tag></uui-table-cell>
                            <uui-table-cell>${item.recipientEmail || item.recipientName || "—"}</uui-table-cell>
                            <uui-table-cell>
                              <strong>${formatCurrency(item.currentBalance, item.currencyCode)}</strong>
                              / ${formatCurrency(item.initialBalance, item.currencyCode)}
                            </uui-table-cell>
                            <uui-table-cell>${new Date(item.dateCreated).toLocaleDateString()}</uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  `}
          </uui-box>

          ${this._selectedCard ? this._renderDetailPanel(this._selectedCard) : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderIssueForm() {
    return html`
      <uui-box headline="Issue New Gift Card" class="form-box">
        <div class="grid">
          <label>
            Initial Balance
            <uui-input
              type="number"
              step="0.01"
              .value=${this._issueBalance}
              @input=${(e: Event) => (this._issueBalance = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            Recipient Email
            <uui-input
              type="email"
              placeholder="recipient@example.com"
              .value=${this._issueEmail}
              @input=${(e: Event) => (this._issueEmail = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            Recipient Name
            <uui-input
              placeholder="Jane Doe"
              .value=${this._issueName}
              @input=${(e: Event) => (this._issueName = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            Personal Message
            <uui-input
              placeholder="Happy Birthday!"
              .value=${this._issueMessage}
              @input=${(e: Event) => (this._issueMessage = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
        </div>
        <div class="checkbox-row">
          <uui-checkbox
            label="Activate immediately"
            .checked=${this._issueActivateNow}
            @change=${(e: Event) => (this._issueActivateNow = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
          <uui-checkbox
            label="Generate security PIN"
            .checked=${this._issueGeneratePin}
            @change=${(e: Event) => (this._issueGeneratePin = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
        </div>
        <div class="form-actions">
          <uui-button look="secondary" label="Cancel" @click=${() => (this._showIssueForm = false)}></uui-button>
          <uui-button
            look="primary"
            color="positive"
            label="Create Gift Card"
            ?disabled=${this._isBusy}
            @click=${() => void this._handleIssueCard()}
          ></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderBulkForm() {
    return html`
      <uui-box headline="Bulk Generate Gift Cards" class="form-box">
        <div class="grid">
          <label>
            Quantity (1–500)
            <uui-input
              type="number"
              min="1"
              max="500"
              .value=${this._bulkCount}
              @input=${(e: Event) => (this._bulkCount = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            Balance Each
            <uui-input
              type="number"
              step="0.01"
              .value=${this._bulkBalance}
              @input=${(e: Event) => (this._bulkBalance = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
          <label>
            Batch Label
            <uui-input
              placeholder="HOLIDAY-2026"
              .value=${this._bulkBatch}
              @input=${(e: Event) => (this._bulkBatch = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </label>
        </div>
        <div class="checkbox-row">
          <uui-checkbox
            label="Generate security PINs for each card"
            .checked=${this._bulkGeneratePin}
            @change=${(e: Event) => (this._bulkGeneratePin = (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
        </div>
        <div class="form-actions">
          <uui-button look="secondary" label="Cancel" @click=${() => (this._showBulkForm = false)}></uui-button>
          <uui-button
            look="primary"
            label="Generate Batch"
            ?disabled=${this._isBusy}
            @click=${() => void this._handleBulkGenerate()}
          ></uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderDetailPanel(card: GiftCardDetailDto) {
    const statusName = normalizeGiftCardStatus(card.status);
    return html`
      <uui-box headline="Gift Card ${card.maskedCode}">
        ${this._oneTimePin
          ? html`
              <div class="pin-banner" role="status">
                <strong>One-Time Security PIN:</strong> <code>${this._oneTimePin}</code>
                <small>Record this PIN now — it is hashed and cannot be viewed again.</small>
              </div>
            `
          : nothing}
        <div class="detail-meta">
          <div><strong>Full Code:</strong> <code>${card.code}</code></div>
          <div><strong>Status:</strong> <uui-tag>${card.statusLabel || statusName}</uui-tag></div>
          <div>
            <strong>Current Balance:</strong>
            ${formatCurrency(card.currentBalance, card.currencyCode)}
            (Initial: ${formatCurrency(card.initialBalance, card.currencyCode)})
          </div>
          ${card.recipientEmail ? html`<div><strong>Recipient:</strong> ${card.recipientName ?? ""} (${card.recipientEmail})</div>` : nothing}
          ${card.expirationDate ? html`<div><strong>Expires:</strong> ${new Date(card.expirationDate).toLocaleDateString()}</div>` : nothing}
        </div>

        ${this._canWrite
          ? html`
              <div class="detail-actions">
                ${statusName === "Inactive" || statusName === "Suspended"
                  ? html`<uui-button look="primary" color="positive" label="Activate" ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("activate")}></uui-button>`
                  : nothing}
                ${statusName === "Active"
                  ? html`<uui-button look="secondary" label="Suspend" ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("suspend")}></uui-button>`
                  : nothing}
                ${statusName !== "Cancelled"
                  ? html`<uui-button look="secondary" color="danger" label="Cancel Card" ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("cancel")}></uui-button>`
                  : nothing}
              </div>

              <div class="mini-form">
                <h4>Reload / Adjust Balance</h4>
                <div class="row">
                  <uui-input type="number" step="0.01" label="Reload amount" .value=${this._reloadAmount} @input=${(e: Event) => (this._reloadAmount = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="secondary" label="Reload" ?disabled=${this._isBusy} @click=${() => void this._handleReload()}></uui-button>
                </div>
                <div class="row">
                  <uui-input type="number" step="0.01" placeholder="+/- delta amount" .value=${this._adjustAmount} @input=${(e: Event) => (this._adjustAmount = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-input placeholder="Adjustment reason" .value=${this._adjustReason} @input=${(e: Event) => (this._adjustReason = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="secondary" label="Adjust" ?disabled=${this._isBusy} @click=${() => void this._handleAdjust()}></uui-button>
                </div>
              </div>
            `
          : nothing}

        <h4>Transaction Ledger</h4>
        ${card.transactions.length === 0
          ? html`<p class="empty">No transactions yet.</p>`
          : html`
              <ul class="ledger">
                ${card.transactions.map(
                  (tx) => html`
                    <li>
                      <span>
                        <strong>${tx.transactionTypeLabel || String(tx.transactionType)}</strong>
                        (${formatCurrency(tx.amount, card.currencyCode)}) — Balance: ${formatCurrency(tx.balanceAfter, card.currencyCode)}
                      </span>
                      <small>${tx.description || ""} • ${new Date(tx.dateCreated).toLocaleString()}</small>
                    </li>
                  `,
                )}
              </ul>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    css`
      :host { display: block; height: 100%; }
      .toolbar { display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 16px; flex-wrap: wrap; }
      .filters { display: flex; gap: 8px; align-items: center; }
      .filters select { padding: 6px 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface); color: var(--uui-color-text); }
      .actions, .form-actions, .detail-actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 12px; align-items: center; }
      .form-box { margin-bottom: 16px; }
      .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 12px; }
      .grid label { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      .checkbox-row { display: flex; gap: 16px; margin-top: 12px; }
      .layout { display: grid; grid-template-columns: 1fr; gap: 16px; }
      @media (min-width: 1100px) { .layout { grid-template-columns: 1.4fr 1fr; align-items: start; } }
      .clickable { cursor: pointer; }
      .pin-banner { display: flex; flex-direction: column; gap: 4px; padding: 10px 12px; margin-bottom: 12px; border: 1px solid var(--uui-color-positive-standalone); border-radius: var(--uui-border-radius); background: var(--uui-color-surface-alt); }
      .detail-meta { display: flex; flex-direction: column; gap: 6px; font-size: var(--uui-type-default-size); }
      .mini-form { margin-top: 16px; padding-top: 12px; border-top: 1px solid var(--uui-color-border); }
      .row { display: flex; gap: 8px; margin-bottom: 8px; align-items: center; }
      .ledger { list-style: none; padding: 0; margin: 0; display: flex; flex-direction: column; gap: 8px; }
      .ledger li { display: flex; flex-direction: column; padding: 8px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); }
      .empty { color: var(--uui-color-text-alt); }
    `,
  ];
}

export default MerchelloGiftCardsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-gift-cards-list": MerchelloGiftCardsListElement;
  }
}
