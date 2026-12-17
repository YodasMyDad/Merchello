import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { CustomerListItemDto, CustomerListParams } from "@customers/types/customer.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatShortDate } from "@shared/utils/formatting.js";
import { MERCHELLO_CUSTOMER_EDIT_MODAL } from "@customers/modals/customer-edit-modal.token.js";
import { MERCHELLO_CUSTOMER_MERGE_MODAL } from "@customers/modals/customer-merge-modal.token.js";
import { MERCHELLO_CUSTOMER_ORDERS_MODAL } from "@orders/modals/customer-orders-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { getActiveStoreId, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { getMarketingStatusMeta } from "@customers/utils/marketing-consent.utils.js";

@customElement("merchello-customers-list")
export class MerchelloCustomersListElement extends UmbElementMixin(LitElement) {
  @state() private _customers: CustomerListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _searchTerm = "";
  @state() private _pendingSearchTerm = "";
  @state() private _includeAnonymized = false;
  @state() private _marketingStatus = "";
  @state() private _canWriteCustomers = false;
  @state() private _canReadOrders = false;
  @state() private _selectedCustomers: Set<string> = new Set();

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;
  #unsubscribePermissions?: () => void;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  #handleStoreChanged = (): void => {
    this._selectedCustomers = new Set();
    this._page = 1;
    void this._initializeAndLoad();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._syncPermissions();
    this.#unsubscribePermissions = subscribePermissions(() => {
      this._syncPermissions();
    });
    this._initializeAndLoad();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this.#unsubscribePermissions?.();
    this.#unsubscribePermissions = undefined;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }
  }

  private _syncPermissions(): void {
    this._canWriteCustomers = hasPermission(MERCHELLO_PERMISSIONS.customersWrite);
    this._canReadOrders = hasPermission(MERCHELLO_PERMISSIONS.ordersRead);
  }

  private async _initializeAndLoad(): Promise<void> {
    const [settings] = await Promise.all([
      getStoreSettings(),
      getCurrentUserPermissions(),
    ]);
    if (!this.#isConnected) return;

    this._syncPermissions();
    this._pageSize = settings.defaultPaginationPageSize;
    this._loadCustomers();
  }

  private async _loadCustomers(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const params: CustomerListParams = {
      page: this._page,
      pageSize: this._pageSize,
      includeAnonymized: this._includeAnonymized,
    };

    if (this._searchTerm.trim()) {
      params.search = this._searchTerm.trim();
    }

    if (this._marketingStatus) {
      params.marketingStatus = this._marketingStatus;
    }

    const { data, error } = await MerchelloApi.getCustomers(params);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._customers = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    const value = input.value;
    this._pendingSearchTerm = value;

    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }

    this._searchDebounceTimer = setTimeout(() => {
      this._searchTerm = value;
      this._page = 1;
      this._loadCustomers();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._loadCustomers();
  }

  private _isInteractiveElement(event: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX", "SELECT", "UUI-SELECT"]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowClick(event: Event, customer: CustomerListItemDto): void {
    if (this._isInteractiveElement(event)) return;
    void this._handleEditCustomer(customer);
  }

  private _handleRowKeydown(event: KeyboardEvent, customer: CustomerListItemDto): void {
    if (event.key !== "Enter" && event.key !== " ") return;
    if (this._isInteractiveElement(event)) return;
    event.preventDefault();
    void this._handleEditCustomer(customer);
  }

  private async _handleCopyEmail(event: Event, email: string): Promise<void> {
    event.stopPropagation();
    if (!email || !navigator.clipboard?.writeText) return;
    try {
      await navigator.clipboard.writeText(email);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloCustomers_copiedEmailMessage", "Copied %0% to clipboard.", email),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(this, "merchelloCustomers_copyEmailFailedMessage", "Unable to copy email address."),
        },
      });
    }
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._loadCustomers();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleViewOrders(customer: CustomerListItemDto): void {
    if (!customer.email) return;

    const customerName = [customer.firstName, customer.lastName]
      .filter(Boolean)
      .join(" ") || customer.email;

    this.#modalManager?.open(this, MERCHELLO_CUSTOMER_ORDERS_MODAL, {
      data: {
        email: customer.email,
        customerName,
        customerId: customer.id,
        hasAccountTerms: customer.hasAccountTerms,
      },
    });
  }

  private async _handleCreateCustomer(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_CUSTOMER_EDIT_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isCreated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerCreatedHeadline", "Customer created"),
          message: localizeTerm(this, "merchelloCustomers_customerCreatedMessage", "The customer record has been created."),
        },
      });
      this._loadCustomers();
    }
  }

  private async _handleMergeCustomers(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_CUSTOMER_MERGE_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isMerged) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customersMergedHeadline", "Customers merged"),
          message: localizeTerm(
            this,
            "merchelloCustomers_customersMergedDetailMessage",
            "Customer records have been merged into the surviving profile.",
          ),
        },
      });
      this._loadCustomers();
    }
  }

  private async _handleEditCustomer(customer: CustomerListItemDto): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_CUSTOMER_EDIT_MODAL, {
      data: { customer },
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isUpdated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerUpdatedHeadline", "Customer updated"),
          message: localizeTerm(this, "merchelloCustomers_customerUpdatedMessage", "Customer details have been updated."),
        },
      });
      this._loadCustomers();
    } else if (result?.isDeleted) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerDeletedHeadline", "Customer deleted"),
          message: localizeTerm(
            this,
            "merchelloCustomers_customerDeletedMessage",
            "The customer record has been permanently deleted.",
          ),
        },
      });
      this._loadCustomers();
    } else if (result?.isErased) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerAnonymisedHeadline", "Customer anonymised"),
          message: localizeTerm(
            this,
            "merchelloCustomers_customerAnonymisedMessage",
            "Customer PII has been scrubbed and financial totals preserved.",
          ),
        },
      });
      this._loadCustomers();
    } else if (result?.isMerged) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customersMergedHeadline", "Customers merged"),
          message: localizeTerm(this, "merchelloCustomers_customersMergedMessage", "Customer records have been merged."),
        },
      });
      this._loadCustomers();
    }
  }

  private _getCustomerName(customer: CustomerListItemDto): string {
    const name = [customer.firstName, customer.lastName].filter(Boolean).join(" ");
    return name || localizeTerm(this, "merchelloCustomers_notAvailable", "N/A");
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading" role="status"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloCustomers_retryLoadingCustomers", "Retry loading customers")}
          @click=${() => this._loadCustomers()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this._searchTerm.trim() || this._marketingStatus) {
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloCustomers_noCustomersFound", "No customers found")}
          message=${localizeTerm(this, "merchelloCustomers_tryAdjustingSearch", "Try adjusting your search term.")}>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-users"
        headline=${localizeTerm(this, "merchelloCustomers_noCustomersYet", "No customers yet")}
        message=${localizeTerm(
          this,
          "merchelloCustomers_noCustomersYetDescription",
          "Customers are created automatically when orders are placed.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _renderSearchBox(): unknown {
    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              placeholder=${localizeTerm(this, "merchelloCustomers_searchByNameOrEmail", "Search by name or email")}
              .value=${this._pendingSearchTerm}
              @input=${this._handleSearchInput}
              label=${localizeTerm(this, "merchelloCustomers_searchCustomers", "Search customers")}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._pendingSearchTerm
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCustomers_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <div class="header-actions">
            <uui-select
              class="marketing-filter-select"
              label=${localizeTerm(this, "merchelloCustomers_marketingStatusFilterLabel", "Filter by marketing status")}
              .options=${[
                {
                  name: localizeTerm(this, "merchelloCustomers_marketingStatusAll", "All marketing statuses"),
                  value: "",
                  selected: this._marketingStatus === "",
                },
                {
                  name: localizeTerm(this, "merchelloCustomers_marketingOptInConfirmed", "Confirmed opt-in"),
                  value: "confirmed",
                  selected: this._marketingStatus === "confirmed",
                },
                {
                  name: localizeTerm(this, "merchelloCustomers_marketingOptInSingle", "Single opt-in"),
                  value: "single",
                  selected: this._marketingStatus === "single",
                },
                {
                  name: localizeTerm(this, "merchelloCustomers_marketingOptInPending", "Pending confirmation"),
                  value: "pending",
                  selected: this._marketingStatus === "pending",
                },
                {
                  name: localizeTerm(this, "merchelloCustomers_marketingStatusNotSubscribed", "Not subscribed"),
                  value: "unsubscribed",
                  selected: this._marketingStatus === "unsubscribed",
                },
              ]}
              @change=${(e: Event) => {
                this._marketingStatus = (e.target as HTMLSelectElement).value ?? "";
                this._page = 1;
                this._loadCustomers();
              }}>
            </uui-select>
            <merchello-bulk-actions-slot
              target="customers"
              .selectedIds=${Array.from(this._selectedCustomers)}
              .storeId=${getActiveStoreId() ?? null}
              @merchello-bulk-action=${() => {
                this._selectedCustomers = new Set();
                void this._loadCustomers();
              }}
            ></merchello-bulk-actions-slot>
            <uui-toggle
              label=${localizeTerm(this, "merchelloCustomers_showAnonymisedCustomers", "Show anonymised customers")}
              .checked=${this._includeAnonymized}
              @change=${(e: Event) => {
                this._includeAnonymized = (e.target as HTMLInputElement).checked;
                this._page = 1;
                this._loadCustomers();
              }}>
              ${localizeTerm(this, "merchelloCustomers_showAnonymised", "Show anonymised")}
            </uui-toggle>
            ${this._canWriteCustomers
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}
                    @click=${this._handleMergeCustomers}>
                    ${localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}
                  </uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
                    @click=${this._handleCreateCustomer}>
                    <uui-icon name="icon-add"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
      </div>
    `;
  }

  private _toggleCustomerSelection(customerId: string, checked: boolean): void {
    const next = new Set(this._selectedCustomers);
    if (checked) {
      next.add(customerId);
    } else {
      next.delete(customerId);
    }
    this._selectedCustomers = next;
  }

  private _toggleAllCustomers(checked: boolean): void {
    if (checked) {
      this._selectedCustomers = new Set(this._customers.map((c) => c.id));
    } else {
      this._selectedCustomers = new Set();
    }
  }

  private _renderCustomerRow(customer: CustomerListItemDto): unknown {
    const customerName = this._getCustomerName(customer);
    const isSelected = this._selectedCustomers.has(customer.id);

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, customer)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, customer)}>
        <uui-table-cell class="select-cell" @click=${(e: Event) => e.stopPropagation()}>
          <uui-checkbox
            aria-label=${localizeTerm(this, "merchelloCustomers_selectNamedItem", "Select %0%", customerName)}
            .checked=${isSelected}
            @change=${(e: Event) =>
              this._toggleCustomerSelection(customer.id, (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
        </uui-table-cell>
        <uui-table-cell>
          <div class="customer-info">
            <div class="customer-name-row">
              <button
                type="button"
                class="customer-name-link"
                aria-label=${this._canWriteCustomers && !customer.isAnonymized
                  ? localizeTerm(this, "merchelloCustomers_editNamedItem", "Edit %0%", customerName)
                  : localizeTerm(this, "merchelloCustomers_viewNamedItem", "View %0%", customerName)}
                @click=${() => this._handleEditCustomer(customer)}>
                ${customerName}
              </button>
              ${customer.isAnonymized
                ? html`<span class="anonymized-badge">${localizeTerm(this, "merchelloCustomers_anonymisedBadge", "Anonymised")}</span>`
                : nothing}
            </div>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <div class="email-cell">
            <span>${customer.email}</span>
            ${customer.email && !customer.isAnonymized
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloCustomers_copyEmailAddress", "Copy email %0%", customer.email)}
                    title=${localizeTerm(this, "merchelloCustomers_copyEmail", "Copy email")}
                    @click=${(e: Event) => void this._handleCopyEmail(e, customer.email!)}>
                    <uui-icon name="icon-documents"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          ${(() => {
            const marketingMeta = getMarketingStatusMeta(this, customer);
            return html`<span class="marketing-badge marketing-badge--${marketingMeta.variant}">${marketingMeta.label}</span>`;
          })()}
        </uui-table-cell>
        <uui-table-cell
          class="center"
          title=${localizeTerm(
            this,
            "merchelloCustomers_ordersCellTooltip",
            "Active and completed orders (click orders icon to view all including cancelled)",
          )}>
          ${customer.orderCount}
        </uui-table-cell>
        <uui-table-cell>${formatShortDate(customer.dateCreated)}</uui-table-cell>
        <uui-table-cell>
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              label=${this._canWriteCustomers && !customer.isAnonymized
                ? localizeTerm(this, "merchelloCustomers_editNamedItem", "Edit %0%", customerName)
                : localizeTerm(this, "merchelloCustomers_viewNamedItem", "View %0%", customerName)}
              @click=${() => this._handleEditCustomer(customer)}>
              <uui-icon name=${this._canWriteCustomers && !customer.isAnonymized ? "icon-edit" : "icon-eye"}></uui-icon>
            </uui-button>
            ${this._canReadOrders
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    ?disabled=${!customer.email}
                    title=${customer.email
                      ? localizeTerm(this, "merchelloCustomers_viewOrdersForCustomer", "View orders for %0%", customerName)
                      : localizeTerm(this, "merchelloCustomers_noEmailAddress", "Customer has no email address")}
                    label=${customer.email
                      ? localizeTerm(this, "merchelloCustomers_viewOrdersForCustomer", "View orders for %0%", customerName)
                      : localizeTerm(this, "merchelloCustomers_noEmailOnFile", "No email address on file")}
                    @click=${() => this._handleViewOrders(customer)}>
                    <uui-icon name="icon-receipt-dollar"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderCustomersTable(): unknown {
    const allSelected =
      this._customers.length > 0 && this._customers.every((c) => this._selectedCustomers.has(c.id));
    const partiallySelected =
      this._customers.some((c) => this._selectedCustomers.has(c.id)) && !allSelected;
    return html`
      <div class="table-container">
        <uui-table class="customers-table">
          <uui-table-head>
            <uui-table-head-cell class="select-cell" @click=${(e: Event) => e.stopPropagation()}>
              <uui-checkbox
                aria-label=${localizeTerm(this, "merchelloCustomers_selectAllCustomers", "Select all customers")}
                .checked=${allSelected}
                .indeterminate=${partiallySelected}
                @change=${(e: Event) => this._toggleAllCustomers((e.target as HTMLInputElement).checked)}
              ></uui-checkbox>
            </uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_marketingColumn", "Marketing")}</uui-table-head-cell>
            <uui-table-head-cell
              class="center"
              title=${localizeTerm(
                this,
                "merchelloCustomers_ordersHeaderTooltip",
                "Active and completed orders (excludes cancelled)",
              )}>
              ${localizeTerm(this, "merchello_orders", "Orders")}
            </uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_created", "Created")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._customers.map((customer) => this._renderCustomerRow(customer))}
        </uui-table>
      </div>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._customers.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderCustomersTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="customers-container layout-container">
          ${this._renderSearchBox()}

          ${this._renderContent()}

          ${this._customers.length > 0 && !this._isLoading
            ? html`
                <merchello-pagination
                  .state=${this._getPaginationState()}
                  .disabled=${this._isLoading}
                  @page-change=${this._handlePageChange}>
                </merchello-pagination>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .search-box uui-input {
        max-width: 420px;
      }

      .table-container {
        overflow-x: auto;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .customers-table {
        width: 100%;
      }

      .select-cell {
        width: 44px;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      uui-table-row.clickable:focus-visible {
        background: var(--uui-color-surface-emphasis);
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: -2px;
      }

      .email-cell {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      uui-table-head-cell.center,
      uui-table-cell.center {
        text-align: center;
      }

      .customer-info {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .customer-name-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .anonymized-badge {
        display: inline-block;
        padding: 2px 8px;
        border-radius: 10px;
        font-size: 0.75rem;
        font-weight: 600;
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .marketing-filter-select {
        min-width: 190px;
      }

      .marketing-badge {
        display: inline-block;
        padding: 2px 8px;
        border-radius: 12px;
        font-size: 0.75rem;
        font-weight: 600;
      }

      .marketing-badge--confirmed {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .marketing-badge--single {
        background: color-mix(in srgb, var(--uui-color-positive) 16%, var(--uui-color-surface));
        color: var(--uui-color-positive-emphasis, var(--uui-color-positive));
        border: 1px solid color-mix(in srgb, var(--uui-color-positive) 35%, transparent);
      }

      .marketing-badge--pending {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .marketing-badge--unsubscribed {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
        border: 1px solid var(--uui-color-border);
      }

      .customer-name-link {
        background: none;
        border: none;
        padding: 0;
        font: inherit;
        font-weight: 500;
        color: var(--uui-color-interactive);
        cursor: pointer;
        text-align: start;
        align-self: flex-start;
      }

      .customer-name-link:hover {
        text-decoration: underline;
      }

      .customer-name-link:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .actions-header {
        text-align: end;
      }

      .actions-cell {
        display: flex;
        gap: var(--uui-size-space-1);
        justify-content: flex-end;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        margin-bottom: var(--uui-size-space-4);
        justify-content: space-between;
        flex-wrap: wrap;
      }

      .error-banner uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

export default MerchelloCustomersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customers-list": MerchelloCustomersListElement;
  }
}
