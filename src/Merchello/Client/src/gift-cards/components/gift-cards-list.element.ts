import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { GiftCardDetailDto, GiftCardListItemDto } from "@gift-cards/types/gift-card.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";

@customElement("merchello-gift-cards-list")
export class MerchelloGiftCardsListElement extends UmbElementMixin(LitElement) {
  @state() private _items: GiftCardListItemDto[] = [];
  @state() private _selectedCard: GiftCardDetailDto | null = null;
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

  // Reload / adjust state
  @state() private _reloadAmount = "25";
  @state() private _adjustAmount = "";
  @state() private _adjustReason = "";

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
    void this._loadGiftCards();
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite);
  }

  private async _loadGiftCards(): Promise<void> {
    this._isLoading = true;
    const { data, error } = await MerchelloApi.getGiftCards({
      search: this._search.trim() || undefined,
      status: this._statusFilter || undefined,
      page: 1,
      pageSize: 100,
    });
    if (!this.isConnected) return;
    this._isLoading = false;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Error", message: error.message },
      });
      return;
    }
    this._items = data?.items ?? [];
  }

  private async _selectCard(id: string): Promise<void> {
    this._isBusy = true;
    const { data, error } = await MerchelloApi.getGiftCard(id);
    if (!this.isConnected) return;
    this._isBusy = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Error", message: error?.message ?? "Unable to load gift card." },
      });
      return;
    }
    this._selectedCard = data;
  }

  private async _handleIssueCard(): Promise<void> {
    const balance = Number(this._issueBalance);
    if (!Number.isFinite(balance) || balance <= 0) return;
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
    this.#notificationContext?.peek("positive", {
      data: { headline: "Gift card issued", message: `Code: ${data.code}` },
    });
    this._showIssueForm = false;
    this._selectedCard = data;
    await this._loadGiftCards();
  }

  private async _handleBulkGenerate(): Promise<void> {
    const count = Number(this._bulkCount);
    const balance = Number(this._bulkBalance);
    if (!Number.isFinite(count) || count < 1 || !Number.isFinite(balance) || balance <= 0) return;
    this._isBusy = true;
    const { data, error } = await MerchelloApi.bulkGenerateGiftCards({
      count,
      initialBalance: balance,
      batchNumber: this._bulkBatch.trim() || null,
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
    this.#notificationContext?.peek("positive", {
      data: { headline: "Batch generated", message: `Created ${data.length} gift cards.` },
    });
    this._showBulkForm = false;
    await this._loadGiftCards();
  }

  private async _handleReload(): Promise<void> {
    if (!this._selectedCard) return;
    const amount = Number(this._reloadAmount);
    if (!Number.isFinite(amount) || amount <= 0) return;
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
    const amount = Number(this._adjustAmount);
    if (!Number.isFinite(amount) || amount === 0 || !this._adjustReason.trim()) return;
    this._isBusy = true;
    const { data, error } = await MerchelloApi.adjustGiftCardBalance(this._selectedCard.id, {
      amount,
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
                void this._loadGiftCards();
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
              <option value="Active">Active</option>
              <option value="Inactive">Inactive</option>
              <option value="Depleted">Depleted</option>
              <option value="Expired">Expired</option>
              <option value="Suspended">Suspended</option>
              <option value="Cancelled">Cancelled</option>
            </select>
          </div>
          ${this._canWrite
            ? html`
                <div class="actions">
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
                </div>
              `
            : nothing}
        </div>

        ${this._showIssueForm ? this._renderIssueForm() : nothing}
        ${this._showBulkForm ? this._renderBulkForm() : nothing}

        <div class="layout">
          <uui-box headline="Issued Gift Cards">
            ${this._isLoading
              ? html`<uui-loader-bar></uui-loader-bar>`
              : this._items.length === 0
                ? html`<p class="empty">No gift cards found. Issue your first gift card above.</p>`
                : html`
                    <uui-table>
                      <uui-table-head>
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
                            <uui-table-cell><code>${item.maskedCode}</code></uui-table-cell>
                            <uui-table-cell><uui-tag>${item.statusLabel}</uui-tag></uui-table-cell>
                            <uui-table-cell>${item.recipientEmail || item.recipientName || "—"}</uui-table-cell>
                            <uui-table-cell>
                              <strong>${item.formattedCurrentBalance}</strong> / ${item.formattedInitialBalance}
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
    return html`
      <uui-box headline="Gift Card ${card.maskedCode}">
        <div class="detail-meta">
          <div><strong>Full Code:</strong> <code>${card.code}</code></div>
          <div><strong>Status:</strong> <uui-tag>${card.statusLabel}</uui-tag></div>
          <div><strong>Current Balance:</strong> ${card.formattedCurrentBalance} (Initial: ${card.formattedInitialBalance})</div>
          ${card.recipientEmail ? html`<div><strong>Recipient:</strong> ${card.recipientName ?? ""} (${card.recipientEmail})</div>` : nothing}
          ${card.expirationDate ? html`<div><strong>Expires:</strong> ${new Date(card.expirationDate).toLocaleDateString()}</div>` : nothing}
        </div>

        ${this._canWrite
          ? html`
              <div class="detail-actions">
                ${card.status === "Inactive" || card.status === "Suspended"
                  ? html`<uui-button look="primary" color="positive" label="Activate" ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("activate")}></uui-button>`
                  : nothing}
                ${card.status === "Active"
                  ? html`<uui-button look="secondary" label="Suspend" ?disabled=${this._isBusy} @click=${() => void this._handleLifecycle("suspend")}></uui-button>`
                  : nothing}
                ${card.status !== "Cancelled"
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
                  <uui-input type="number" step="0.01" placeholder="+/- amount" .value=${this._adjustAmount} @input=${(e: Event) => (this._adjustAmount = (e.target as HTMLInputElement).value)}></uui-input>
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
                      <span><strong>${tx.transactionType}</strong> (${tx.formattedAmount}) — Balance: ${tx.formattedBalanceAfter}</span>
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
      .actions, .form-actions, .detail-actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 12px; }
      .form-box { margin-bottom: 16px; }
      .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 12px; }
      .grid label { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      .checkbox-row { display: flex; gap: 16px; margin-top: 12px; }
      .layout { display: grid; grid-template-columns: 1fr; gap: 16px; }
      @media (min-width: 1100px) { .layout { grid-template-columns: 1.4fr 1fr; align-items: start; } }
      .clickable { cursor: pointer; }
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
