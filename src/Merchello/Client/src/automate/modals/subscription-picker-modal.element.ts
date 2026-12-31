import { html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { SubscriptionListItemDto } from "@subscriptions/types/subscription.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { automateModalStyles } from "@automate/styles/automate-picker.styles.js";
import type {
  SubscriptionPickerModalData,
  SubscriptionPickerModalValue,
} from "@automate/modals/subscription-picker-modal.token.js";

@customElement("merchello-subscription-picker-modal")
export class MerchelloSubscriptionPickerModalElement extends UmbModalBaseElement<
  SubscriptionPickerModalData,
  SubscriptionPickerModalValue
> {
  @state() private _items: SubscriptionListItemDto[] = [];
  @state() private _selectedId: string | null = null;
  @state() private _search = "";
  @state() private _page = 1;
  @state() private _totalPages = 1;
  @state() private _totalItems = 0;
  @state() private _isLoading = false;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;
  #debounceTimer: ReturnType<typeof setTimeout> | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._selectedId = this.data?.selectedId ?? null;
    void this.#loadSubscriptions();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this.#debounceTimer) {
      clearTimeout(this.#debounceTimer);
    }
  }

  async #loadSubscriptions(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getSubscriptions({
      search: this._search.trim() || undefined,
      page: this._page,
      pageSize: 20,
    });

    if (!this.#isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(this, "merchelloAutomate_unableToLoadSubscriptions", "Unable to load subscriptions.");
      return;
    }

    this._items = data?.items ?? [];
    this._totalPages = Math.max(1, data?.totalPages ?? 1);
    this._totalItems = data?.totalItems ?? 0;
  }

  #onSearchInput(event: Event): void {
    const input = event.target as HTMLInputElement;
    this._search = input.value;
    this._page = 1;
    if (this.#debounceTimer) {
      clearTimeout(this.#debounceTimer);
    }
    this.#debounceTimer = setTimeout(() => {
      void this.#loadSubscriptions();
    }, 250);
  }

  #onClearSearch(): void {
    this._search = "";
    this._page = 1;
    void this.#loadSubscriptions();
  }

  #selectItem(item: SubscriptionListItemDto): void {
    this._selectedId = item.id;
  }

  #changePage(delta: number): void {
    const next = this._page + delta;
    if (next < 1 || next > this._totalPages) {
      return;
    }
    this._page = next;
    void this.#loadSubscriptions();
  }

  #handleSubmit(): void {
    if (!this._selectedId) {
      return;
    }
    const matched = this._items.find((s) => s.id === this._selectedId);
    this.value = {
      selectedId: this._selectedId,
      selectedPlanName: matched?.planName ?? this._selectedId,
    };
    this.modalContext?.submit();
  }

  #handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloAutomate_chooseSubscription", "Choose subscription")}>
        <div class="modal-body">
          <div class="toolbar">
            <uui-input
              ${umbFocus()}
              type="search"
              label=${localizeTerm(this, "merchelloAutomate_searchSubscriptions", "Search subscriptions")}
              placeholder=${localizeTerm(this, "merchelloAutomate_searchSubscriptionsPlaceholder", "Search by plan name, customer email, or provider ID...")}
              .value=${this._search}
              @input=${this.#onSearchInput}
            >
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._search
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${this.#onClearSearch}
                    >
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>

          ${this.#renderContent()}
        </div>

        <div slot="actions" class="footer-actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this.#handleCancel}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            ?disabled=${!this._selectedId}
            label=${localizeTerm(this, "merchelloAutomate_selectSubscription", "Select subscription")}
            @click=${this.#handleSubmit}
          >
            ${localizeTerm(this, "merchelloAutomate_selectSubscription", "Select subscription")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  #renderContent(): unknown {
    if (this._isLoading) {
      return html`<div class="loading-state"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      return html`
        <div class="error-banner" role="alert">
          <span>${this._errorMessage}</span>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
            @click=${() => void this.#loadSubscriptions()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    if (this._items.length === 0) {
      return html`
        <p class="empty-state">
          ${localizeTerm(this, "merchelloAutomate_noSubscriptionsFound", "No subscriptions found.")}
        </p>
      `;
    }

    return html`
      <uui-table class="results-table">
        <uui-table-head>
          <uui-table-head-cell class="selection-cell"></uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_planColumn", "Plan")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_customerColumn", "Customer")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_amountColumn", "Amount")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
        </uui-table-head>
        ${this._items.map((item) => {
          const isSelected = this._selectedId === item.id;
          return html`
            <uui-table-row selectable ?selected=${isSelected} @click=${() => this.#selectItem(item)}>
              <uui-table-cell class="selection-cell">
                <uui-radio
                  aria-label=${item.planName}
                  .checked=${isSelected}
                  @click=${(e: Event) => e.stopPropagation()}
                  @change=${() => this.#selectItem(item)}
                ></uui-radio>
              </uui-table-cell>
              <uui-table-cell>
                <div class="cell-stack">
                  <span class="primary-text">${item.planName}</span>
                  <span class="secondary-text">${item.paymentProviderAlias}</span>
                </div>
              </uui-table-cell>
              <uui-table-cell>
                <div class="cell-stack">
                  <span>${item.customerName || item.customerEmail}</span>
                  ${item.customerName ? html`<span class="secondary-text">${item.customerEmail}</span>` : nothing}
                </div>
              </uui-table-cell>
              <uui-table-cell>${formatCurrency(item.amount, item.currencyCode)}</uui-table-cell>
              <uui-table-cell>
                <uui-tag look="secondary">${item.statusLabel ?? item.status}</uui-tag>
              </uui-table-cell>
            </uui-table-row>
          `;
        })}
      </uui-table>

      ${this._totalPages > 1
        ? html`
            <div class="pagination-bar">
              <span>${localizeTerm(this, "merchelloAutomate_pageOfTotal", "Page %0% of %1% (%2% total)", this._page, this._totalPages, this._totalItems)}</span>
              <div class="pagination-controls">
                <uui-button
                  compact
                  look="secondary"
                  ?disabled=${this._page <= 1}
                  label=${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                  @click=${() => this.#changePage(-1)}
                >
                  ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  ?disabled=${this._page >= this._totalPages}
                  label=${localizeTerm(this, "merchelloCommon_next", "Next")}
                  @click=${() => this.#changePage(1)}
                >
                  ${localizeTerm(this, "merchelloCommon_next", "Next")}
                </uui-button>
              </div>
            </div>
          `
        : nothing}
    `;
  }

  static override readonly styles = [modalLayoutStyles, automateModalStyles];
}

export default MerchelloSubscriptionPickerModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-subscription-picker-modal": MerchelloSubscriptionPickerModalElement;
  }
}
