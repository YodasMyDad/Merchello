import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { formatShortDate } from "@shared/utils/formatting.js";
import {
  getOrderDetailHref,
  getReturnDetailHref,
  navigateToReturnDetail,
} from "@shared/utils/navigation.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import {
  ReturnStatus,
  ReturnType,
  type ReturnListItemDto,
  type ReturnQueryParams,
} from "@returns/types/return.types.js";

type ReturnStatusTab =
  | "all"
  | "requested"
  | "approved"
  | "inTransit"
  | "received"
  | "completed"
  | "rejected";

@customElement("merchello-returns-list")
export class MerchelloReturnsListElement extends UmbElementMixin(LitElement) {
  @state() private _returns: ReturnListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 25;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _activeTab: ReturnStatusTab = "all";
  @state() private _returnTypeFilter = "all";
  @state() private _searchTerm = "";
  @state() private _pendingSearchTerm = "";

  #searchTimer: number | null = null;
  #loadRequestId = 0;
  #isConnected = false;

  #handleStoreChanged = (): void => {
    this._page = 1;
    void this._loadReturns();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._initializeAndLoad();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.#searchTimer) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize || 25;
    await this._loadReturns();
  }

  private _mapTabToStatus(tab: ReturnStatusTab): ReturnStatus | undefined {
    switch (tab) {
      case "requested":
        return ReturnStatus.Requested;
      case "approved":
        return ReturnStatus.Approved;
      case "inTransit":
        return ReturnStatus.InTransit;
      case "received":
        return ReturnStatus.Received;
      case "completed":
        return ReturnStatus.Completed;
      case "rejected":
        return ReturnStatus.Rejected;
      default:
        return undefined;
    }
  }

  private async _loadReturns(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const params: ReturnQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
      status: this._mapTabToStatus(this._activeTab),
      returnType:
        this._returnTypeFilter && this._returnTypeFilter !== "all"
          ? (Number(this._returnTypeFilter) as ReturnType)
          : undefined,
      search: this._searchTerm.trim() || undefined,
    };

    const { data, error } = await MerchelloApi.getReturns(params);
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToLoadReturns", "Failed to load returns.");
      this._returns = [];
      this._totalItems = 0;
      this._totalPages = 0;
      this._isLoading = false;
      return;
    }

    this._returns = data.items;
    this._totalItems = data.totalItems;
    this._totalPages = data.totalPages;
    this._isLoading = false;
  }

  private _handleTabChange(tab: ReturnStatusTab): void {
    if (this._activeTab === tab) return;
    this._activeTab = tab;
    this._page = 1;
    void this._loadReturns();
  }

  private _handleSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._pendingSearchTerm = value;
    if (this.#searchTimer) {
      window.clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = window.setTimeout(() => {
      this.#searchTimer = null;
      this._searchTerm = this._pendingSearchTerm;
      this._page = 1;
      void this._loadReturns();
    }, 300);
  }

  private _handleTypeFilterChange(e: Event): void {
    this._returnTypeFilter = (e.target as HTMLSelectElement).value;
    this._page = 1;
    void this._loadReturns();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadReturns();
  }

  private _isAnchorClick(e: Event): boolean {
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && Boolean(node.closest?.("a, uui-button, button, input")));
  }

  private _handleRowClick(e: MouseEvent, id: string): void {
    if (this._isAnchorClick(e)) {
      return;
    }
    navigateToReturnDetail(id);
  }

  private _getReturnTypeLabel(type: ReturnType, fallback: string): string {
    switch (type) {
      case ReturnType.Refund:
        return localizeTerm(this, "merchelloReturns_typeRefundShort", "Refund");
      case ReturnType.Exchange:
        return localizeTerm(this, "merchelloReturns_typeExchange", "Exchange");
      case ReturnType.StoreCredit:
        return localizeTerm(this, "merchelloReturns_typeStoreCreditShort", "Store Credit");
      default:
        return fallback;
    }
  }

  override render() {
    const typeOptions = [
      {
        name: localizeTerm(this, "merchelloReturns_allTypes", "All Types"),
        value: "all",
        selected: this._returnTypeFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeRefundShort", "Refund"),
        value: String(ReturnType.Refund),
        selected: this._returnTypeFilter === String(ReturnType.Refund),
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeStoreCreditShort", "Store Credit"),
        value: String(ReturnType.StoreCredit),
        selected: this._returnTypeFilter === String(ReturnType.StoreCredit),
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeExchange", "Exchange"),
        value: String(ReturnType.Exchange),
        selected: this._returnTypeFilter === String(ReturnType.Exchange),
      },
    ];

    const paginationState: PaginationState = {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };

    const tabs: Array<{ key: ReturnStatusTab; label: string }> = [
      { key: "all", label: localizeTerm(this, "merchelloCommon_all", "All") },
      { key: "requested", label: localizeTerm(this, "merchelloStatus_requested", "Requested") },
      { key: "approved", label: localizeTerm(this, "merchelloStatus_approved", "Approved") },
      { key: "inTransit", label: localizeTerm(this, "merchelloStatus_inTransit", "In Transit") },
      { key: "received", label: localizeTerm(this, "merchelloStatus_received", "Received") },
      { key: "completed", label: localizeTerm(this, "merchelloStatus_completed", "Completed") },
      { key: "rejected", label: localizeTerm(this, "merchelloStatus_rejected", "Rejected") },
    ];

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="returns-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloReturns_searchAria", "Search returns")}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloReturns_searchPlaceholder",
                    "Search by RMA, invoice, tracking, or customer...",
                  )}
                  .value=${this._pendingSearchTerm}
                  @input=${this._handleSearchInput}
                >
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                </uui-input>
              </div>
              <uui-select
                class="type-filter"
                label=${localizeTerm(this, "merchelloReturns_filterByTypeAria", "Filter by resolution type")}
                .options=${typeOptions}
                @change=${this._handleTypeFilterChange}
              ></uui-select>
            </div>

            <uui-tab-group class="tabs">
              ${tabs.map(
                (t) => html`
                  <uui-tab
                    label=${t.label}
                    ?active=${this._activeTab === t.key}
                    @click=${() => this._handleTabChange(t.key)}
                  >
                    ${t.label}
                  </uui-tab>
                `,
              )}
            </uui-tab-group>
          </div>

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadReturns()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : nothing}

          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : this._returns.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-undo"
                    headline=${localizeTerm(this, "merchelloReturns_noReturnsFound", "No returns found")}
                    message=${localizeTerm(
                      this,
                      "merchelloReturns_noReturnsDescription",
                      "Customer return requests and staff-initiated RMAs will appear here. You can also create a return from any order detail page.",
                    )}
                  ></merchello-empty-state>
                `
              : html`
                  <div class="table-container">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colRma", "RMA")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colOrder", "Order")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colCustomer", "Customer")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloReturns_colItems", "Items")}</uui-table-head-cell>
                        <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloReturns_colRefundAmount", "Refund")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colRequested", "Requested")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._returns.map(
                        (ret) => html`
                          <uui-table-row
                            class="clickable-row"
                            @click=${(e: MouseEvent) => this._handleRowClick(e, ret.id)}
                          >
                            <uui-table-cell>
                              <a class="rma-link" href=${getReturnDetailHref(ret.id)}>${ret.rmaNumber}</a>
                            </uui-table-cell>
                            <uui-table-cell>
                              <a class="order-link" href=${getOrderDetailHref(ret.invoiceId)}>
                                ${ret.invoiceNumber || "—"}
                              </a>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div>${ret.customerName || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</div>
                              ${ret.customerEmail ? html`<div class="sub-text">${ret.customerEmail}</div>` : nothing}
                            </uui-table-cell>
                            <uui-table-cell>
                              ${this._getReturnTypeLabel(ret.returnType, ret.returnTypeLabel)}
                            </uui-table-cell>
                            <uui-table-cell>
                              <span class="status-badge ${ret.statusCssClass}">
                                ${localizeStatusLabel(this, ret.statusLabel)}
                              </span>
                            </uui-table-cell>
                            <uui-table-cell class="num-col">${ret.itemCount}</uui-table-cell>
                            <uui-table-cell class="num-col"><strong>${ret.formattedRefundAmount}</strong></uui-table-cell>
                            <uui-table-cell>${formatShortDate(ret.dateRequested)}</uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  </div>

                  <merchello-pagination
                    .state=${paginationState}
                    @page-change=${this._handlePageChange}
                  ></merchello-pagination>
                `}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    css`
      .type-filter {
        min-width: 180px;
      }

      .table-container {
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow-x: auto;
      }

      .clickable-row {
        cursor: pointer;
      }

      .clickable-row:hover {
        background: var(--uui-color-surface-emphasis);
      }

      .rma-link,
      .order-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-weight: 600;
      }

      .rma-link:hover,
      .order-link:hover {
        text-decoration: underline;
      }

      .sub-text {
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
      }

      .num-col {
        text-align: end;
        white-space: nowrap;
      }

      .status-badge {
        display: inline-block;
        padding: 2px 10px;
        border-radius: 12px;
        font-size: 0.75rem;
        font-weight: 600;
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
      }

      .status-badge.warning,
      .status-badge.return-pending,
      .status-badge.return-received,
      .status-badge.return-processing {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .status-badge.info,
      .status-badge.return-requested,
      .status-badge.return-approved,
      .status-badge.return-in-transit {
        background: var(--uui-color-interactive);
        color: var(--uui-color-selected-contrast, #fff);
      }

      .status-badge.positive,
      .status-badge.return-completed {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .status-badge.danger,
      .status-badge.cancelled,
      .status-badge.return-rejected,
      .status-badge.return-cancelled {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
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
    `,
  ];
}

export default MerchelloReturnsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-returns-list": MerchelloReturnsListElement;
  }
}
