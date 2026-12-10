import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import {
  UpsellStatus,
  UpsellDisplayLocation,
  UpsellOrderBy,
  CheckoutUpsellMode,
  type UpsellListItemDto,
  type UpsellQueryParams,
} from "@upsells/types/upsell.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_CREATE_UPSELL_MODAL } from "@upsells/modals/create-upsell-modal.token.js";
import { getUpsellDetailHref, navigateToUpsellDetail } from "@shared/utils/navigation.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-upsells-list")
export class MerchelloUpsellsListElement extends UmbElementMixin(LitElement) {
  @state() private _upsells: UpsellListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _activeTab = "all";
  @state() private _selectedUpsells: Set<string> = new Set();
  @state() private _searchTerm = "";
  @state() private _displayLocationFilter = 0;
  @state() private _orderBy: UpsellOrderBy = UpsellOrderBy.DateCreated;
  @state() private _descending = true;
  @state() private _isDeleting = false;
  @state() private _isBulkActionRunning = false;

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;
  #currencyCode?: string;
  #currencySymbol?: string;
  #unsubscribeStoreSettings?: () => void;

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
    this._page = 1;
    void this._initializeAndLoad();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener("merchello:store-changed", this.#handleStoreChanged);
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this.#currencyCode = settings.currencyCode;
      this.#currencySymbol = settings.currencySymbol;
      this.requestUpdate();
    });
    void this._initializeAndLoad();
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize;
    this.#currencyCode = settings.currencyCode;
    this.#currencySymbol = settings.currencySymbol;
    void this._loadUpsells();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener("merchello:store-changed", this.#handleStoreChanged);
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private async _loadUpsells(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const params: UpsellQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
      orderBy: this._orderBy,
      descending: this._descending,
    };

    if (this._searchTerm.trim()) {
      params.search = this._searchTerm.trim();
    }

    if (this._displayLocationFilter > 0) {
      params.displayLocation = this._displayLocationFilter;
    }

    if (this._activeTab === "active") {
      params.status = UpsellStatus.Active;
    } else if (this._activeTab === "scheduled") {
      params.status = UpsellStatus.Scheduled;
    } else if (this._activeTab === "expired") {
      params.status = UpsellStatus.Expired;
    } else if (this._activeTab === "draft") {
      params.status = UpsellStatus.Draft;
    } else if (this._activeTab === "disabled") {
      params.status = UpsellStatus.Disabled;
    }

    const { data, error } = await MerchelloApi.getUpsells(params);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._upsells = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _hasActiveFilters(): boolean {
    return (
      this._activeTab !== "all" ||
      this._searchTerm.trim().length > 0 ||
      this._displayLocationFilter > 0
    );
  }

  private _handleClearFilters(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._activeTab = "all";
    this._searchTerm = "";
    this._displayLocationFilter = 0;
    this._page = 1;
    this._selectedUpsells = new Set();
    void this._loadUpsells();
  }

  private _handleTabClick(tab: string): void {
    this._activeTab = tab;
    this._page = 1;
    this._selectedUpsells = new Set();
    void this._loadUpsells();
  }

  private _handleSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._searchTerm = value;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }
    this._searchDebounceTimer = setTimeout(() => {
      this._searchDebounceTimer = null;
      this._page = 1;
      this._selectedUpsells = new Set();
      void this._loadUpsells();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._searchTerm = "";
    this._page = 1;
    this._selectedUpsells = new Set();
    void this._loadUpsells();
  }

  private _handleLocationFilterChange(e: Event): void {
    const raw = Number((e.target as HTMLSelectElement).value);
    this._displayLocationFilter = Number.isFinite(raw) ? raw : 0;
    this._page = 1;
    this._selectedUpsells = new Set();
    void this._loadUpsells();
  }

  private _handleSortChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value;
    const [field, dir] = value.split(":");
    this._orderBy = (field as UpsellOrderBy) || UpsellOrderBy.DateCreated;
    this._descending = dir !== "asc";
    this._page = 1;
    this._selectedUpsells = new Set();
    void this._loadUpsells();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._selectedUpsells = new Set();
    void this._loadUpsells();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _isAnchorClick(e: Event): boolean {
    const anchor = e
      .composedPath()
      .find((elem): elem is HTMLAnchorElement | SVGAElement => {
        const isSvgAnchor = typeof SVGAElement !== "undefined" && elem instanceof SVGAElement;
        return elem instanceof HTMLAnchorElement || isSvgAnchor;
      });
    return anchor !== undefined;
  }

  private _isInteractiveElement(e: Event): boolean {
    if (this._isAnchorClick(e)) return true;
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX", "SELECT", "UUI-SELECT"]);
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowClick(e: Event, upsell: UpsellListItemDto): void {
    if (this._isInteractiveElement(e)) return;
    navigateToUpsellDetail(upsell.id);
  }

  private _handleRowKeydown(e: KeyboardEvent, upsell: UpsellListItemDto): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (this._isInteractiveElement(e)) return;
    e.preventDefault();
    navigateToUpsellDetail(upsell.id);
  }

  private _handleCheckboxChange(upsellId: string, checked: boolean): void {
    const newSet = new Set(this._selectedUpsells);
    if (checked) {
      newSet.add(upsellId);
    } else {
      newSet.delete(upsellId);
    }
    this._selectedUpsells = newSet;
  }

  private _handleSelectAll(checked: boolean): void {
    if (checked) {
      this._selectedUpsells = new Set(this._upsells.map((u) => u.id));
    } else {
      this._selectedUpsells = new Set();
    }
  }

  private async _handleDeleteSelected(): Promise<void> {
    const count = this._selectedUpsells.size;
    if (count === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloUpsells_deleteSelectedHeadline", "Delete Upsells"),
        content:
          count === 1
            ? localizeTerm(
                this,
                "merchelloUpsells_deleteSelectedConfirmSingular",
                "Delete %0% upsell permanently. This action cannot be undone.",
                count,
              )
            : localizeTerm(
                this,
                "merchelloUpsells_deleteSelectedConfirmPlural",
                "Delete %0% upsells permanently. This action cannot be undone.",
                count,
              ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._isDeleting = true;

    let successCount = 0;
    let errorCount = 0;

    for (const id of this._selectedUpsells) {
      const { error } = await MerchelloApi.deleteUpsell(id);
      if (!this.#isConnected) {
        this._isDeleting = false;
        return;
      }
      if (error) {
        errorCount++;
      } else {
        successCount++;
      }
    }

    this._isDeleting = false;

    if (errorCount > 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_partialSuccess", "Partial success"),
          message: localizeTerm(this, "merchelloUpsells_deletedPartialMessage", "Deleted %0% of %1% upsells", successCount, count),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_upsellsDeleted", "Upsells deleted"),
          message:
            count === 1
              ? localizeTerm(this, "merchelloUpsells_deletedSuccessSingular", "%0% upsell deleted successfully", count)
              : localizeTerm(this, "merchelloUpsells_deletedSuccessPlural", "%0% upsells deleted successfully", count),
        },
      });
    }

    this._selectedUpsells = new Set();
    this._loadUpsells();
  }

  private async _handleActivateSelected(): Promise<void> {
    const count = this._selectedUpsells.size;
    if (count === 0 || this._isBulkActionRunning) return;

    this._isBulkActionRunning = true;
    let successCount = 0;
    let errorCount = 0;

    for (const id of this._selectedUpsells) {
      const { error } = await MerchelloApi.activateUpsell(id);
      if (!this.#isConnected) {
        this._isBulkActionRunning = false;
        return;
      }
      if (error) {
        errorCount++;
      } else {
        successCount++;
      }
    }

    this._isBulkActionRunning = false;

    if (errorCount > 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_partialSuccess", "Partial success"),
          message: localizeTerm(this, "merchelloUpsells_activatedPartialMessage", "Activated %0% of %1% upsells", successCount, count),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_upsellsActivated", "Upsells activated"),
          message:
            count === 1
              ? localizeTerm(this, "merchelloUpsells_activatedSuccessSingular", "%0% upsell activated", count)
              : localizeTerm(this, "merchelloUpsells_activatedSuccessPlural", "%0% upsells activated", count),
        },
      });
    }

    this._selectedUpsells = new Set();
    this._loadUpsells();
  }

  private async _handleDeactivateSelected(): Promise<void> {
    const count = this._selectedUpsells.size;
    if (count === 0 || this._isBulkActionRunning) return;

    this._isBulkActionRunning = true;
    let successCount = 0;
    let errorCount = 0;

    for (const id of this._selectedUpsells) {
      const { error } = await MerchelloApi.deactivateUpsell(id);
      if (!this.#isConnected) {
        this._isBulkActionRunning = false;
        return;
      }
      if (error) {
        errorCount++;
      } else {
        successCount++;
      }
    }

    this._isBulkActionRunning = false;

    if (errorCount > 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_partialSuccess", "Partial success"),
          message: localizeTerm(this, "merchelloUpsells_deactivatedPartialMessage", "Deactivated %0% of %1% upsells", successCount, count),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_upsellsDeactivated", "Upsells deactivated"),
          message:
            count === 1
              ? localizeTerm(this, "merchelloUpsells_deactivatedSuccessSingular", "%0% upsell deactivated", count)
              : localizeTerm(this, "merchelloUpsells_deactivatedSuccessPlural", "%0% upsells deactivated", count),
        },
      });
    }

    this._selectedUpsells = new Set();
    this._loadUpsells();
  }

  private async _handleCreateUpsell(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CREATE_UPSELL_MODAL, {
      data: {},
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.id) {
      navigateToUpsellDetail(result.id);
    }
  }

  private _getDisplayLocationIcons(location: number): string[] {
    const icons: string[] = [];
    if (location & UpsellDisplayLocation.Checkout) icons.push("icon-credit-card");
    if (location & UpsellDisplayLocation.Basket) icons.push("icon-shopping-basket");
    if (location & UpsellDisplayLocation.ProductPage) icons.push("icon-box");
    if (location & UpsellDisplayLocation.Email) icons.push("icon-mailbox");
    if (location & UpsellDisplayLocation.Confirmation) icons.push("icon-check");
    return icons;
  }

  private _getDisplayLocationIconLabel(icon: string): string {
    switch (icon) {
      case "icon-credit-card": return localizeTerm(this, "merchelloUpsells_locationCheckout", "Checkout");
      case "icon-shopping-basket": return localizeTerm(this, "merchelloUpsells_locationBasket", "Basket");
      case "icon-box": return localizeTerm(this, "merchelloUpsells_locationProductPage", "Product page");
      case "icon-mailbox": return localizeTerm(this, "merchelloCommon_email", "Email");
      case "icon-check": return localizeTerm(this, "merchelloUpsells_locationConfirmation", "Confirmation");
      default: return localizeTerm(this, "merchelloUpsells_displayLocation", "Display location");
    }
  }

  private _getCheckoutModeLabel(mode: CheckoutUpsellMode): string {
    switch (mode) {
      case CheckoutUpsellMode.Inline: return localizeTerm(this, "merchelloUpsells_modeInline", "Inline");
      case CheckoutUpsellMode.Interstitial: return localizeTerm(this, "merchelloUpsells_modeInterstitial", "Interstitial");
      case CheckoutUpsellMode.OrderBump: return localizeTerm(this, "merchelloUpsells_modeOrderBump", "Order Bump");
      case CheckoutUpsellMode.PostPurchase: return localizeTerm(this, "merchelloUpsells_modePostPurchase", "Post Purchase");
      default: return mode;
    }
  }

  private _shouldShowCheckoutMode(upsell: UpsellListItemDto): boolean {
    const hasCheckoutOrConfirmation =
      (upsell.displayLocation & (UpsellDisplayLocation.Checkout | UpsellDisplayLocation.Confirmation)) !== 0;
    return hasCheckoutOrConfirmation;
  }

  private _formatCtr(clickThroughRate: number): string {
    return `${formatNumber(clickThroughRate ?? 0, 1)}%`;
  }

  private _renderTable(): unknown {
    const allSelected = this._upsells.length > 0 && this._upsells.every((u) => this._selectedUpsells.has(u.id));
    const someSelected = this._selectedUpsells.size > 0 && !allSelected;

    return html`
      <div class="table-container">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell class="checkbox-col">
              <uui-checkbox
                aria-label=${localizeTerm(this, "merchelloUpsells_selectAll", "Select all upsells")}
                .checked=${allSelected}
                .indeterminate=${someSelected}
                @change=${(e: Event) => this._handleSelectAll((e.target as HTMLInputElement).checked)}
              ></uui-checkbox>
            </uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloUpsells_columnDisplay", "Display")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloUpsells_columnRules", "Rules")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloUpsells_impressions", "Impressions")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloUpsells_ctr", "CTR")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloUpsells_conversions", "Conversions")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloUpsells_revenue", "Revenue")}</uui-table-head-cell>
          </uui-table-head>

          ${this._upsells.map(
            (upsell) => html`
              <uui-table-row
                class="clickable"
                tabindex="0"
                @click=${(e: Event) => this._handleRowClick(e, upsell)}
                @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, upsell)}
              >
                <uui-table-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
                  <uui-checkbox
                    aria-label=${localizeTerm(this, "merchelloUpsells_selectUpsell", "Select %0%", upsell.name?.trim() || upsell.id)}
                    .checked=${this._selectedUpsells.has(upsell.id)}
                    @change=${(e: Event) =>
                      this._handleCheckboxChange(upsell.id, (e.target as HTMLInputElement).checked)}
                  ></uui-checkbox>
                </uui-table-cell>
                <uui-table-cell>
                  <div class="name-cell">
                    <a
                      class="name-link"
                      href=${getUpsellDetailHref(upsell.id)}
                    >
                      ${upsell.name}
                    </a>
                    ${upsell.heading ? html`<small class="heading-preview">${upsell.heading}</small>` : nothing}
                  </div>
                </uui-table-cell>
                <uui-table-cell>
                  <span class="badge ${upsell.statusColor}">${localizeStatusLabel(this, upsell.statusLabel, upsell.statusColor)}</span>
                </uui-table-cell>
                <uui-table-cell>
                  <div class="display-cell">
                    ${this._shouldShowCheckoutMode(upsell)
                      ? html`<span class="checkout-mode-label">${this._getCheckoutModeLabel(upsell.checkoutMode)}</span>`
                      : nothing}
                    <div class="display-icons">
                      ${this._getDisplayLocationIcons(upsell.displayLocation).map(
                        (icon) =>
                          html`<span class="display-location-chip" title=${this._getDisplayLocationIconLabel(icon)}>
                            <uui-icon
                              name=${icon}
                              aria-hidden="true"
                            ></uui-icon>
                            <span>${this._getDisplayLocationIconLabel(icon)}</span>
                          </span>`
                      )}
                    </div>
                  </div>
                </uui-table-cell>
                <uui-table-cell>
                  <span class="rules-summary">
                    ${upsell.triggerRuleCount === 1
                      ? localizeTerm(this, "merchelloUpsells_triggerCountSingular", "%0% trigger", upsell.triggerRuleCount)
                      : localizeTerm(this, "merchelloUpsells_triggerCountPlural", "%0% triggers", upsell.triggerRuleCount)}
                    &rarr;
                    ${upsell.recommendationRuleCount === 1
                      ? localizeTerm(this, "merchelloUpsells_recCountSingular", "%0% rec", upsell.recommendationRuleCount)
                      : localizeTerm(this, "merchelloUpsells_recCountPlural", "%0% recs", upsell.recommendationRuleCount)}
                  </span>
                </uui-table-cell>
                <uui-table-cell class="numeric-col">${formatNumber(upsell.totalImpressions)}</uui-table-cell>
                <uui-table-cell class="numeric-col">${this._formatCtr(upsell.clickThroughRate)}</uui-table-cell>
                <uui-table-cell class="numeric-col">${formatNumber(upsell.totalConversions)}</uui-table-cell>
                <uui-table-cell class="numeric-col">${formatCurrency(upsell.totalRevenue, this.#currencyCode, this.#currencySymbol)}</uui-table-cell>
              </uui-table-row>
            `
          )}
        </uui-table>
      </div>

      <merchello-pagination
        .state=${this._getPaginationState()}
        .disabled=${this._isLoading}
        @page-change=${this._handlePageChange}
      ></merchello-pagination>
    `;
  }

  private _renderErrorState(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloUpsells_couldNotLoad", "Could not load upsells")} role="alert">
        <p class="error-message">${this._errorMessage}</p>
        <uui-button look="secondary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${() => this._loadUpsells()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </uui-box>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._upsells.length === 0) {
      if (this._hasActiveFilters()) {
        return html`
          <merchello-empty-state
            icon="icon-search"
            headline=${localizeTerm(this, "merchelloUpsells_noMatchingHeadline", "No matching upsells")}
            message=${localizeTerm(this, "merchelloUpsells_noMatchingMessage", "No upsells match your current status, location, or search filters.")}>
            <uui-button
              slot="actions"
              look="secondary"
              label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
              @click=${this._handleClearFilters}
            >${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}</uui-button>
          </merchello-empty-state>
        `;
      }
      return html`
        <merchello-empty-state
          icon="icon-chart-curve"
          headline=${localizeTerm(this, "merchelloUpsells_emptyHeadline", "No upsells found")}
          message=${localizeTerm(this, "merchelloUpsells_emptyMessage", "Create your first upsell rule to recommend products to your customers.")}>
        </merchello-empty-state>
      `;
    }
    return this._renderTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="upsells-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="filter-controls">
                <div class="search-box">
                  <uui-input
                    type="search"
                    placeholder=${localizeTerm(this, "merchelloUpsells_searchPlaceholder", "Search upsells by name...")}
                    .value=${this._searchTerm}
                    @input=${this._handleSearchInput}
                    label=${localizeTerm(this, "merchelloUpsells_searchLabel", "Search upsells")}
                  >
                    <uui-icon name="icon-search" slot="prepend"></uui-icon>
                    ${this._searchTerm
                      ? html`
                          <uui-button slot="append" compact look="secondary" label=${localizeTerm(this, "merchelloUpsells_clearSearch", "Clear search")} @click=${this._handleSearchClear}>
                            <uui-icon name="icon-wrong"></uui-icon>
                          </uui-button>
                        `
                      : nothing}
                  </uui-input>
                </div>

                <uui-select
                  class="filter-select"
                  label=${localizeTerm(this, "merchelloUpsells_filterByLocation", "Filter by display location")}
                  .options=${[
                    { name: localizeTerm(this, "merchelloUpsells_allLocations", "All locations"), value: "0", selected: this._displayLocationFilter === 0 },
                    { name: localizeTerm(this, "merchelloUpsells_locationCheckout", "Checkout"), value: String(UpsellDisplayLocation.Checkout), selected: this._displayLocationFilter === UpsellDisplayLocation.Checkout },
                    { name: localizeTerm(this, "merchelloUpsells_locationBasket", "Basket"), value: String(UpsellDisplayLocation.Basket), selected: this._displayLocationFilter === UpsellDisplayLocation.Basket },
                    { name: localizeTerm(this, "merchelloUpsells_locationProductPage", "Product page"), value: String(UpsellDisplayLocation.ProductPage), selected: this._displayLocationFilter === UpsellDisplayLocation.ProductPage },
                    { name: localizeTerm(this, "merchelloCommon_email", "Email"), value: String(UpsellDisplayLocation.Email), selected: this._displayLocationFilter === UpsellDisplayLocation.Email },
                    { name: localizeTerm(this, "merchelloUpsells_locationConfirmation", "Confirmation"), value: String(UpsellDisplayLocation.Confirmation), selected: this._displayLocationFilter === UpsellDisplayLocation.Confirmation },
                  ]}
                  @change=${this._handleLocationFilterChange}
                ></uui-select>

                <uui-select
                  class="filter-select"
                  label=${localizeTerm(this, "merchelloUpsells_sortUpsells", "Sort upsells")}
                  .options=${[
                    { name: localizeTerm(this, "merchelloUpsells_sortNewestFirst", "Newest first"), value: `${UpsellOrderBy.DateCreated}:desc`, selected: this._orderBy === UpsellOrderBy.DateCreated && this._descending },
                    { name: localizeTerm(this, "merchelloUpsells_sortOldestFirst", "Oldest first"), value: `${UpsellOrderBy.DateCreated}:asc`, selected: this._orderBy === UpsellOrderBy.DateCreated && !this._descending },
                    { name: localizeTerm(this, "merchelloUpsells_sortPriority", "Priority (highest first)"), value: `${UpsellOrderBy.Priority}:asc`, selected: this._orderBy === UpsellOrderBy.Priority && !this._descending },
                    { name: localizeTerm(this, "merchelloUpsells_sortNameAsc", "Name (A-Z)"), value: `${UpsellOrderBy.Name}:asc`, selected: this._orderBy === UpsellOrderBy.Name && !this._descending },
                    { name: localizeTerm(this, "merchelloUpsells_sortNameDesc", "Name (Z-A)"), value: `${UpsellOrderBy.Name}:desc`, selected: this._orderBy === UpsellOrderBy.Name && this._descending },
                    { name: localizeTerm(this, "merchelloCommon_status", "Status"), value: `${UpsellOrderBy.Status}:asc`, selected: this._orderBy === UpsellOrderBy.Status },
                  ]}
                  @change=${this._handleSortChange}
                ></uui-select>
              </div>
              <div class="header-actions">
                ${this._selectedUpsells.size > 0 && this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite)
                  ? html`
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloCommon_activate", "Activate")}
                        ?disabled=${this._isBulkActionRunning || this._isDeleting}
                        @click=${this._handleActivateSelected}
                      >
                        ${this._isBulkActionRunning
                          ? localizeTerm(this, "merchelloUpsells_applying", "Applying...")
                          : localizeTerm(this, "merchelloUpsells_activateCount", "Activate (%0%)", this._selectedUpsells.size)}
                      </uui-button>
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_deactivate", "Deactivate")}
                        ?disabled=${this._isBulkActionRunning || this._isDeleting}
                        @click=${this._handleDeactivateSelected}
                      >
                        ${this._isBulkActionRunning
                          ? localizeTerm(this, "merchelloUpsells_applying", "Applying...")
                          : localizeTerm(this, "merchelloUpsells_deactivateCount", "Deactivate (%0%)", this._selectedUpsells.size)}
                      </uui-button>
                      <uui-button
                        look="primary"
                        color="danger"
                        label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                        ?disabled=${this._isDeleting || this._isBulkActionRunning}
                        @click=${this._handleDeleteSelected}
                      >
                        ${this._isDeleting
                          ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                          : localizeTerm(this, "merchelloUpsells_deleteCount", "Delete (%0%)", this._selectedUpsells.size)}
                      </uui-button>
                    `
                  : nothing}
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite)
                  ? html`
                      <uui-button look="primary" color="positive" label=${localizeTerm(this, "merchelloUpsells_createUpsell", "Create upsell")} @click=${this._handleCreateUpsell}>
                        ${localizeTerm(this, "merchelloUpsells_createUpsell", "Create upsell")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </div>

            <uui-tab-group class="tabs">
              <uui-tab label=${localizeTerm(this, "merchelloCommon_all", "All")} ?active=${this._activeTab === "all"} @click=${() => this._handleTabClick("all")}>${localizeTerm(this, "merchelloCommon_all", "All")}</uui-tab>
              <uui-tab label=${localizeTerm(this, "merchelloStatus_active", "Active")} ?active=${this._activeTab === "active"} @click=${() => this._handleTabClick("active")}>${localizeTerm(this, "merchelloStatus_active", "Active")}</uui-tab>
              <uui-tab label=${localizeTerm(this, "merchelloStatus_scheduled", "Scheduled")} ?active=${this._activeTab === "scheduled"} @click=${() => this._handleTabClick("scheduled")}>${localizeTerm(this, "merchelloStatus_scheduled", "Scheduled")}</uui-tab>
              <uui-tab label=${localizeTerm(this, "merchelloStatus_expired", "Expired")} ?active=${this._activeTab === "expired"} @click=${() => this._handleTabClick("expired")}>${localizeTerm(this, "merchelloStatus_expired", "Expired")}</uui-tab>
              <uui-tab label=${localizeTerm(this, "merchelloStatus_draft", "Draft")} ?active=${this._activeTab === "draft"} @click=${() => this._handleTabClick("draft")}>${localizeTerm(this, "merchelloStatus_draft", "Draft")}</uui-tab>
              <uui-tab label=${localizeTerm(this, "merchelloStatus_disabled", "Disabled")} ?active=${this._activeTab === "disabled"} @click=${() => this._handleTabClick("disabled")}>${localizeTerm(this, "merchelloStatus_disabled", "Disabled")}</uui-tab>
            </uui-tab-group>
          </div>

          ${this._renderContent()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    badgeStyles,
    css`
    :host {
      display: block;
      height: 100%;
      background: var(--uui-color-background);
    }

    .filter-controls {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      align-items: center;
      flex: 1;
      min-width: 0;
    }

    .search-box {
      max-width: 360px;
      flex: 1;
      min-width: 200px;
    }

    .filter-select {
      min-width: 170px;
    }

    .search-box uui-icon[slot="prepend"] {
      margin-inline-start: 2px;
      color: var(--uui-color-text-alt);
    }

    .table-container {
      overflow-x: auto;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
    }

    uui-table {
      width: 100%;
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

    .checkbox-col {
      width: 40px;
    }

    .numeric-col {
      text-align: end;
    }

    .name-cell {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .name-link {
      font-weight: 600;
      color: var(--uui-color-interactive);
      text-decoration: none;
    }

    .name-link:hover {
      color: var(--uui-color-interactive-emphasis);
      text-decoration: underline;
    }

    .heading-preview {
      color: var(--uui-color-text-alt);
      font-size: 0.85em;
    }

    .display-cell {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .checkout-mode-label {
      font-size: 0.85em;
      font-weight: 600;
    }

    .display-icons {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-1);
      color: var(--uui-color-text-alt);
    }

    .display-location-chip {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      padding: 1px 6px;
      font-size: 0.75rem;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      white-space: nowrap;
    }

    .rules-summary {
      font-size: 0.9em;
      color: var(--uui-color-text-alt);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-message {
      margin: 0 0 var(--uui-size-space-3) 0;
      color: var(--uui-color-danger);
    }

    merchello-pagination {
      padding: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }
  `,
  ];
}

export default MerchelloUpsellsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upsells-list": MerchelloUpsellsListElement;
  }
}
