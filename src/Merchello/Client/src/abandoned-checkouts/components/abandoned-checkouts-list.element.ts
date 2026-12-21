import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MERCHELLO_ABANDONED_CHECKOUT_DETAIL_MODAL } from "@abandoned-checkouts/modals/abandoned-checkout-detail-modal.token.js";
import type {
  AbandonedCheckoutListItemDto,
  AbandonedCheckoutStatsDto,
  AbandonedCheckoutQueryParams,
} from "@abandoned-checkouts/types/abandoned-checkout.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatRelativeDate, formatNumber, formatItemCount } from "@shared/utils/formatting.js";
import { getEmailsListHref, getStoreSettingsHref } from "@shared/utils/navigation.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/merchello-status-badge.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { getActiveBackofficeLocale, localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

type FilterTab = "all" | "active" | "abandoned" | "recovered" | "converted" | "expired";
type SortColumn = "DateAbandoned" | "LastActivity" | "Total" | "Email";
type RowAction = "copy" | "resend";

const SEARCH_DEBOUNCE_MS = 300;
const TAB_TO_STATUS: Record<Exclude<FilterTab, "all">, AbandonedCheckoutQueryParams["status"]> = {
  active: "Active",
  abandoned: "Abandoned",
  recovered: "Recovered",
  converted: "Converted",
  expired: "Expired",
};

@customElement("merchello-abandoned-checkouts-list")
export class MerchelloAbandonedCheckoutsListElement extends UmbElementMixin(LitElement) {
  @state() private _checkouts: AbandonedCheckoutListItemDto[] = [];
  @state() private _stats: AbandonedCheckoutStatsDto | null = null;
  @state() private _isLoading = true;
  @state() private _isStatsLoading = false;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _activeTab: FilterTab = "all";
  @state() private _searchTerm = "";
  @state() private _searchInputValue = "";
  @state() private _fromDate = "";
  @state() private _toDate = "";
  @state() private _orderBy: SortColumn = "DateAbandoned";
  @state() private _descending = true;
  @state() private _busyActions = new Set<string>();

  #permissions = new MerchelloPermissionsController(this);
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #isConnected = false;
  #searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #loadRequestToken = 0;
  #statsRequestToken = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  #handleStoreChanged = (): void => {
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
    this._stats = null;
    this._checkouts = [];
    this._totalItems = 0;
    this._totalPages = 0;
    this._errorMessage = null;
    this._activeTab = "all";
    this._searchInputValue = "";
    this._searchTerm = "";
    this._fromDate = "";
    this._toDate = "";
    this._page = 1;
    void this._initializeAndLoad();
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
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    try {
      const settings = await getStoreSettings();
      if (!this.#isConnected) return;
      this._pageSize = settings.defaultPaginationPageSize;
    } catch {
      // Keep defaults if settings are unavailable.
    }

    await Promise.all([this._loadStats(), this._loadCheckouts()]);
  }

  private _getLocalDateBoundaryIso(dateStr: string, endOfDay: boolean): string | undefined {
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(dateStr);
    if (!match) return undefined;
    const year = Number(match[1]);
    const month = Number(match[2]) - 1;
    const day = Number(match[3]);
    const date = endOfDay
      ? new Date(year, month, day, 23, 59, 59, 999)
      : new Date(year, month, day, 0, 0, 0, 0);
    return Number.isNaN(date.getTime()) ? undefined : date.toISOString();
  }

  private _getQueryParams(): AbandonedCheckoutQueryParams {
    const params: AbandonedCheckoutQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
      orderBy: this._orderBy,
      descending: this._descending,
    };

    const search = this._searchTerm.trim();
    if (search) {
      params.search = search;
    }

    if (this._activeTab !== "all") {
      params.status = TAB_TO_STATUS[this._activeTab];
    }

    const fromIso = this._fromDate ? this._getLocalDateBoundaryIso(this._fromDate, false) : undefined;
    if (fromIso) {
      params.fromDate = fromIso;
    }

    const toIso = this._toDate ? this._getLocalDateBoundaryIso(this._toDate, true) : undefined;
    if (toIso) {
      params.toDate = toIso;
    }

    return params;
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _hasActiveFilters(): boolean {
    return (
      this._activeTab !== "all" ||
      this._searchTerm.trim().length > 0 ||
      this._fromDate.length > 0 ||
      this._toDate.length > 0
    );
  }

  private _getMaxEmails(checkout?: AbandonedCheckoutListItemDto): number {
    return checkout?.maxRecoveryEmails ?? this._stats?.maxRecoveryEmails ?? 3;
  }

  private _getActionKey(action: RowAction, checkoutId: string): string {
    return `${action}:${checkoutId}`;
  }

  private _isActionBusy(action: RowAction, checkoutId: string): boolean {
    return this._busyActions.has(this._getActionKey(action, checkoutId));
  }

  private _setActionBusy(action: RowAction, checkoutId: string, isBusy: boolean): void {
    const key = this._getActionKey(action, checkoutId);
    const next = new Set(this._busyActions);

    if (isBusy) {
      next.add(key);
    } else {
      next.delete(key);
    }

    this._busyActions = next;
  }

  private _canCopyLink(checkout: AbandonedCheckoutListItemDto): boolean {
    return checkout.status === "Abandoned" || checkout.status === "Recovered";
  }

  private _canResend(checkout: AbandonedCheckoutListItemDto): boolean {
    const maxEmails = this._getMaxEmails(checkout);
    return (
      checkout.status === "Abandoned" &&
      !!checkout.customerEmail &&
      !checkout.isUnsubscribed &&
      maxEmails > 0 &&
      checkout.recoveryEmailsSent < maxEmails
    );
  }

  private _getResendTitle(checkout: AbandonedCheckoutListItemDto): string {
    if (!checkout.customerEmail) {
      return localizeTerm(this, "merchelloAbandoned_resendNoEmail", "No customer email available for resend");
    }

    if (checkout.isUnsubscribed) {
      return localizeTerm(this, "merchelloAbandoned_resendUnsubscribed", "Customer unsubscribed from recovery emails");
    }

    const maxEmails = this._getMaxEmails(checkout);
    if (maxEmails <= 0) {
      return localizeTerm(
        this,
        "merchelloAbandoned_resendDisabled",
        "Recovery emails are disabled (Max Recovery Emails is 0)",
      );
    }

    if (checkout.recoveryEmailsSent >= maxEmails) {
      return maxEmails === 1
        ? localizeTerm(
            this,
            "merchelloAbandoned_resendMaxReachedSingular",
            "Maximum %0% recovery email already sent",
            maxEmails,
          )
        : localizeTerm(
            this,
            "merchelloAbandoned_resendMaxReachedPlural",
            "Maximum %0% recovery emails already sent",
            maxEmails,
          );
    }

    if (checkout.status !== "Abandoned") {
      return localizeTerm(
        this,
        "merchelloAbandoned_resendOnlyAbandoned",
        "Recovery email is available only for abandoned checkouts",
      );
    }

    return localizeTerm(this, "merchelloAbandoned_resendSendNext", "Send next recovery email");
  }

  private _formatDateTitle(dateString: string): string {
    const date = new Date(dateString);
    return Number.isNaN(date.getTime()) ? dateString : date.toLocaleString(getActiveBackofficeLocale(this));
  }

  private _renderDateValue(dateString: string | null): unknown {
    if (!dateString) {
      return html`<span class="no-date">-</span>`;
    }

    return html`
      <span class="date-value" title=${this._formatDateTitle(dateString)}>
        ${formatRelativeDate(dateString)}
      </span>
    `;
  }

  private async _loadStats(): Promise<void> {
    this._isStatsLoading = true;
    const requestToken = ++this.#statsRequestToken;

    const fromIso = this._fromDate ? this._getLocalDateBoundaryIso(this._fromDate, false) : undefined;
    const toIso = this._toDate ? this._getLocalDateBoundaryIso(this._toDate, true) : undefined;

    const { data, error } = await MerchelloApi.getAbandonedCheckoutStats(fromIso, toIso);
    if (!this.#isConnected || requestToken !== this.#statsRequestToken) return;

    if (error) {
      this._isStatsLoading = false;
      return;
    }

    this._stats = data ?? null;
    this._isStatsLoading = false;
  }

  private async _loadCheckouts(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;
    const requestToken = ++this.#loadRequestToken;

    const { data, error } = await MerchelloApi.getAbandonedCheckouts(this._getQueryParams());
    if (!this.#isConnected || requestToken !== this.#loadRequestToken) return;

    if (error) {
      this._errorMessage =
        error.message || localizeTerm(this, "merchelloAbandoned_unableToLoad", "Unable to load abandoned checkouts.");
      this._checkouts = [];
      this._totalItems = 0;
      this._totalPages = 0;
      this._isLoading = false;
      return;
    }

    this._checkouts = data?.items ?? [];
    this._totalItems = data?.totalItems ?? 0;
    this._totalPages = data?.totalPages ?? 0;
    this._isLoading = false;
  }

  private _handleTabClick(tab: FilterTab): void {
    if (this._activeTab === tab) return;
    this._activeTab = tab;
    this._page = 1;
    void this._loadCheckouts();
  }

  private _handleSort(column: SortColumn): void {
    if (this._orderBy === column) {
      this._descending = !this._descending;
    } else {
      this._orderBy = column;
      this._descending = column !== "Email";
    }
    this._page = 1;
    void this._loadCheckouts();
  }

  private _handleSearchInput(event: Event): void {
    this._searchInputValue = (event.target as HTMLInputElement).value;

    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
    }

    this.#searchDebounceTimer = setTimeout(() => {
      if (!this.#isConnected) return;
      this._searchTerm = this._searchInputValue.trim();
      this._page = 1;
      void this._loadCheckouts();
    }, SEARCH_DEBOUNCE_MS);
  }

  private _handleSearchClear(): void {
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
    if (!this._searchInputValue && !this._searchTerm) return;
    this._searchInputValue = "";
    this._searchTerm = "";
    this._page = 1;
    void this._loadCheckouts();
  }

  private _handleFromDateChange(event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    this._fromDate = value;
    if (value && this._toDate && value > this._toDate) {
      this._toDate = value;
    }
    this._page = 1;
    void Promise.all([this._loadStats(), this._loadCheckouts()]);
  }

  private _handleToDateChange(event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    this._toDate = value;
    if (value && this._fromDate && value < this._fromDate) {
      this._fromDate = value;
    }
    this._page = 1;
    void Promise.all([this._loadStats(), this._loadCheckouts()]);
  }

  private _handleResetFilters(): void {
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
    this._activeTab = "all";
    this._searchInputValue = "";
    this._searchTerm = "";
    this._fromDate = "";
    this._toDate = "";
    this._orderBy = "DateAbandoned";
    this._descending = true;
    this._page = 1;
    void Promise.all([this._loadStats(), this._loadCheckouts()]);
  }

  private _handlePageChange(event: CustomEvent<PageChangeEventDetail>): void {
    if (this._page === event.detail.page) return;
    this._page = event.detail.page;
    void this._loadCheckouts();
  }

  private async _handleRowClick(checkout: AbandonedCheckoutListItemDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_ABANDONED_CHECKOUT_DETAIL_MODAL, {
      data: {
        checkoutId: checkout.id,
        maxRecoveryEmails: this._getMaxEmails(checkout),
      },
    });

    const result = await modal?.onSubmit().catch(() => modal?.getValue());
    if (!this.#isConnected) return;
    if (result?.resent || result?.expired || result?.regenerated) {
      await Promise.all([this._loadCheckouts(), this._loadStats()]);
    }
  }

  private _isInteractiveElement(event: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX", "SELECT", "UUI-SELECT"]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowKeydown(event: KeyboardEvent, checkout: AbandonedCheckoutListItemDto): void {
    if (event.key !== "Enter" && event.key !== " ") return;
    if (this._isInteractiveElement(event)) return;
    event.preventDefault();
    void this._handleRowClick(checkout);
  }

  private async _handleCopyLink(checkout: AbandonedCheckoutListItemDto): Promise<void> {
    if (!this._canCopyLink(checkout) || this._isActionBusy("copy", checkout.id)) return;
    this._setActionBusy("copy", checkout.id, true);

    try {
      // Read existing recovery link without rotating or invalidating links already sent in emails
      const { data, error } = await MerchelloApi.getRecoveryLink(checkout.id);
      if (!this.#isConnected) return;

      if (error || !data?.recoveryLink) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloAbandoned_linkUnavailable", "Link unavailable"),
            message:
              error?.message ||
              localizeTerm(
                this,
                "merchelloAbandoned_linkUnavailableMessage",
                "No active recovery link exists for this checkout. Open details to regenerate one.",
              ),
          },
        });
        return;
      }

      try {
        if (!navigator.clipboard?.writeText) {
          throw new Error("Clipboard API unavailable");
        }
        await navigator.clipboard.writeText(data.recoveryLink);
        if (!this.#isConnected) return;
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloAbandoned_linkCopiedHeadline", "Recovery link copied"),
            message: localizeTerm(
              this,
              "merchelloAbandoned_linkCopiedMessage",
              "Existing recovery link copied to your clipboard.",
            ),
          },
        });
      } catch {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloAbandoned_copyFailedHeadline", "Copy failed"),
            message: localizeTerm(
              this,
              "merchelloAbandoned_copyFailedMessage",
              "Could not copy the recovery link to your clipboard.",
            ),
          },
        });
      }
    } finally {
      if (this.#isConnected) {
        this._setActionBusy("copy", checkout.id, false);
      }
    }
  }

  private async _handleResendEmail(checkout: AbandonedCheckoutListItemDto): Promise<void> {
    if (!this._canResend(checkout) || this._isActionBusy("resend", checkout.id)) return;
    this._setActionBusy("resend", checkout.id, true);

    try {
      const { data, error } = await MerchelloApi.resendRecoveryEmail(checkout.id);
      if (!this.#isConnected) return;

      if (error || !data?.success) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloAbandoned_emailSendFailedHeadline", "Email send failed"),
            message:
              error?.message ||
              data?.message ||
              localizeTerm(this, "merchelloAbandoned_emailSendFailedMessage", "Failed to send recovery email."),
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_emailSentHeadline", "Recovery email sent"),
          message:
            data.message ||
            localizeTerm(this, "merchelloAbandoned_emailSentMessage", "Recovery email sent successfully."),
        },
      });

      await Promise.all([this._loadCheckouts(), this._loadStats()]);
    } finally {
      if (this.#isConnected) {
        this._setActionBusy("resend", checkout.id, false);
      }
    }
  }

  private _handleRetry(): void {
    void Promise.all([this._loadCheckouts(), this._loadStats()]);
  }

  private _renderSetupBanner(): unknown {
    if (!this._stats) return nothing;
    const canReadSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsRead);

    if (!this._stats.isEnabled) {
      return html`
        <div class="setup-banner warning" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <div class="setup-banner-text">
            <strong>
              ${localizeTerm(
                this,
                "merchelloAbandoned_disabledBannerHeadline",
                "Abandoned checkout detection is currently disabled.",
              )}
            </strong>
            <span>
              ${localizeTerm(
                this,
                "merchelloAbandoned_disabledBannerMessage",
                "Enable it in Store Settings > Checkout to track abandoned baskets and send recovery emails.",
              )}
            </span>
          </div>
          ${canReadSettings
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloAbandoned_openStoreSettingsLabel", "Open Store Settings")}
                  href=${getStoreSettingsHref()}
                >
                  ${localizeTerm(this, "merchello_storeSettings", "Store Settings")}
                </uui-button>
              `
            : nothing}
        </div>
      `;
    }

    if (!this._stats.hasEnabledRecoveryEmails) {
      const configureEmailsLabel = localizeTerm(this, "merchelloAbandoned_configureEmails", "Configure Emails");
      return html`
        <div class="setup-banner warning" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <div class="setup-banner-text">
            <strong>
              ${localizeTerm(this, "merchelloAbandoned_noEmailsBannerHeadline", "No recovery emails are enabled.")}
            </strong>
            <span>
              ${localizeTerm(
                this,
                "merchelloAbandoned_noEmailsBannerMessage",
                "Abandoned checkouts are being tracked, but automated recovery emails will not be sent until at least one abandoned basket email configuration is enabled.",
              )}
            </span>
          </div>
          ${canReadSettings
            ? html`
                <uui-button look="secondary" compact label=${configureEmailsLabel} href=${getEmailsListHref()}>
                  ${configureEmailsLabel}
                </uui-button>
              `
            : nothing}
        </div>
      `;
    }

    return nothing;
  }

  private _renderStats(): unknown {
    if (this._isStatsLoading && !this._stats) {
      return html`
        <div class="stats-grid">
          <uui-box><uui-loader-bar></uui-loader-bar></uui-box>
          <uui-box><uui-loader-bar></uui-loader-bar></uui-box>
          <uui-box><uui-loader-bar></uui-loader-bar></uui-box>
          <uui-box><uui-loader-bar></uui-loader-bar></uui-box>
          <uui-box><uui-loader-bar></uui-loader-bar></uui-box>
        </div>
      `;
    }

    if (!this._stats) {
      return nothing;
    }

    return html`
      <div class="stats-grid">
        <uui-box class="stat-card">
          <div class="stat-label">${localizeTerm(this, "merchelloStatus_abandoned", "Abandoned")}</div>
          <div class="stat-value">${formatNumber(this._stats.totalAbandoned)}</div>
        </uui-box>
        <uui-box class="stat-card">
          <div class="stat-label">${localizeTerm(this, "merchelloStatus_recovered", "Recovered")}</div>
          <div class="stat-value">${formatNumber(this._stats.totalRecovered)}</div>
          <div class="stat-meta">
            ${localizeTerm(
              this,
              "merchelloAbandoned_recoveryRate",
              "%0%% recovery rate",
              formatNumber(this._stats.recoveryRate, 1),
            )}
          </div>
        </uui-box>
        <uui-box class="stat-card">
          <div class="stat-label">${localizeTerm(this, "merchelloStatus_converted", "Converted")}</div>
          <div class="stat-value">${formatNumber(this._stats.totalConverted)}</div>
          <div class="stat-meta">
            ${localizeTerm(
              this,
              "merchelloAbandoned_conversionRate",
              "%0%% conversion rate",
              formatNumber(this._stats.conversionRate, 1),
            )}
          </div>
        </uui-box>
        <uui-box class="stat-card">
          <div class="stat-label">${localizeTerm(this, "merchelloAbandoned_valueAbandoned", "Value Abandoned")}</div>
          <div class="stat-value">${this._stats.formattedValueAbandoned}</div>
        </uui-box>
        <uui-box class="stat-card">
          <div class="stat-label">${localizeTerm(this, "merchelloAbandoned_valueRecovered", "Value Recovered")}</div>
          <div class="stat-value">${this._stats.formattedValueRecovered}</div>
        </uui-box>
      </div>
    `;
  }

  private _renderFilters(): unknown {
    const allLabel = localizeTerm(this, "merchelloCommon_all", "All");
    const activeLabel = localizeTerm(this, "merchelloStatus_active", "Active");
    const abandonedLabel = localizeTerm(this, "merchelloStatus_abandoned", "Abandoned");
    const recoveredLabel = localizeTerm(this, "merchelloStatus_recovered", "Recovered");
    const convertedLabel = localizeTerm(this, "merchelloStatus_converted", "Converted");
    const expiredLabel = localizeTerm(this, "merchelloStatus_expired", "Expired");

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              .value=${this._searchInputValue}
              placeholder=${localizeTerm(
                this,
                "merchelloAbandoned_searchPlaceholder",
                "Search by customer email or name...",
              )}
              label=${localizeTerm(this, "merchelloAbandoned_searchLabel", "Search abandoned checkouts")}
              @input=${this._handleSearchInput}
            >
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._searchInputValue
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloAbandoned_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}
                    >
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>

          <div class="date-filters">
            <label class="date-filter-field">
              <span>${localizeTerm(this, "merchelloAbandoned_from", "From")}</span>
              <input
                type="date"
                aria-label=${localizeTerm(this, "merchelloAbandoned_filterFromDateLabel", "Filter from date")}
                .value=${this._fromDate}
                max=${this._toDate || nothing}
                @change=${this._handleFromDateChange}
              />
            </label>
            <label class="date-filter-field">
              <span>${localizeTerm(this, "merchelloAbandoned_to", "To")}</span>
              <input
                type="date"
                aria-label=${localizeTerm(this, "merchelloAbandoned_filterToDateLabel", "Filter to date")}
                .value=${this._toDate}
                min=${this._fromDate || nothing}
                @change=${this._handleToDateChange}
              />
            </label>
          </div>

          ${this._hasActiveFilters()
            ? html`
                <div class="header-actions">
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloAbandoned_resetFilters", "Reset filters")}
                    @click=${this._handleResetFilters}
                  >
                    ${localizeTerm(this, "merchelloCommon_reset", "Reset")}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        <uui-tab-group class="tabs">
          <uui-tab label=${allLabel} ?active=${this._activeTab === "all"} @click=${() => this._handleTabClick("all")}>
            ${allLabel}
          </uui-tab>
          <uui-tab
            label=${activeLabel}
            ?active=${this._activeTab === "active"}
            @click=${() => this._handleTabClick("active")}
          >
            ${activeLabel}
          </uui-tab>
          <uui-tab
            label=${abandonedLabel}
            ?active=${this._activeTab === "abandoned"}
            @click=${() => this._handleTabClick("abandoned")}
          >
            ${abandonedLabel}
          </uui-tab>
          <uui-tab
            label=${recoveredLabel}
            ?active=${this._activeTab === "recovered"}
            @click=${() => this._handleTabClick("recovered")}
          >
            ${recoveredLabel}
          </uui-tab>
          <uui-tab
            label=${convertedLabel}
            ?active=${this._activeTab === "converted"}
            @click=${() => this._handleTabClick("converted")}
          >
            ${convertedLabel}
          </uui-tab>
          <uui-tab
            label=${expiredLabel}
            ?active=${this._activeTab === "expired"}
            @click=${() => this._handleTabClick("expired")}
          >
            ${expiredLabel}
          </uui-tab>
        </uui-tab-group>
      </div>
    `;
  }

  private _renderSortHeader(label: string, column: SortColumn): unknown {
    const isActive = this._orderBy === column;
    const iconName = isActive ? (this._descending ? "icon-navigation-down" : "icon-navigation-up") : "icon-navigation-down";
    return html`
      <button
        type="button"
        class="sort-button ${isActive ? "active" : ""}"
        @click=${() => this._handleSort(column)}
        aria-label=${localizeTerm(this, "merchelloAbandoned_sortBy", "Sort by %0%", label)}>
        <span>${label}</span>
        <uui-icon name=${iconName} class="sort-icon ${isActive ? "visible" : ""}"></uui-icon>
      </button>
    `;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloAbandoned_retryLoadingLabel", "Retry loading abandoned checkouts")}
          @click=${this._handleRetry}
        >
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderLoadingState(): unknown {
    return html`
      <div
        class="loading"
        role="status"
        aria-live="polite"
        aria-label=${localizeTerm(this, "merchelloAbandoned_loadingLabel", "Loading abandoned checkouts")}
      >
        <uui-loader></uui-loader>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this._hasActiveFilters()) {
      const resetFiltersLabel = localizeTerm(this, "merchelloAbandoned_resetFilters", "Reset filters");
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(
            this,
            "merchelloAbandoned_emptyFilteredHeadline",
            "No abandoned checkouts match your filters",
          )}
          message=${localizeTerm(
            this,
            "merchelloAbandoned_emptyFilteredMessage",
            "Try a different search term, date range, or status filter.",
          )}
        >
          <uui-button slot="actions" look="secondary" label=${resetFiltersLabel} @click=${this._handleResetFilters}>
            ${resetFiltersLabel}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-shopping-basket-alt-2"
        headline=${localizeTerm(this, "merchelloAbandoned_emptyHeadline", "No abandoned checkouts yet")}
        message=${localizeTerm(
          this,
          "merchelloAbandoned_emptyMessage",
          "Checkouts will appear here when customers leave without completing payment.",
        )}
      >
      </merchello-empty-state>
    `;
  }

  private _renderRow(checkout: AbandonedCheckoutListItemDto, canWriteOrders: boolean): unknown {
    const canCopy = this._canCopyLink(checkout);
    const canResend = this._canResend(checkout);
    const isCopyBusy = this._isActionBusy("copy", checkout.id);
    const isResendBusy = this._isActionBusy("resend", checkout.id);
    const maxEmails = this._getMaxEmails(checkout);
    const localizedStatus = localizeStatusLabel(this, checkout.statusDisplay, checkout.statusCssClass);

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${() => this._handleRowClick(checkout)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, checkout)}>
        <uui-table-cell>
          <div class="customer-cell">
            <span class="customer-email">
              ${checkout.customerEmail || localizeTerm(this, "merchelloAbandoned_guestCheckout", "Guest checkout")}
            </span>
            ${checkout.customerName
              ? html`<span class="customer-name">${checkout.customerName}</span>`
              : nothing}
            ${checkout.isUnsubscribed
              ? html`<span class="unsubscribed-tag">${localizeTerm(this, "merchelloAbandoned_unsubscribed", "Unsubscribed")}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell class="numeric-col">
          <div class="amount-cell">
            <span class="amount-value">${checkout.formattedTotal}</span>
            <span class="item-count">${formatItemCount(checkout.itemCount)}</span>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <merchello-status-badge
            .cssClass=${checkout.statusCssClass}
            .label=${checkout.statusDisplay}
          ></merchello-status-badge>
        </uui-table-cell>
        <uui-table-cell>${this._renderDateValue(checkout.dateAbandoned)}</uui-table-cell>
        <uui-table-cell>${this._renderDateValue(checkout.lastActivityUtc)}</uui-table-cell>
        <uui-table-cell class="numeric-col">
          <div class="email-count-cell">
            <span class="tabular">${checkout.recoveryEmailsSent} / ${maxEmails}</span>
            ${maxEmails > 0 && checkout.recoveryEmailsSent >= maxEmails
              ? html`<span class="email-limit-label">${localizeTerm(this, "merchelloAbandoned_maxReached", "Max reached")}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell class="actions-cell">
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloAbandoned_copyLinkLabel", "Copy recovery link")}
            title=${canCopy
              ? localizeTerm(
                  this,
                  "merchelloAbandoned_copyLinkTooltip",
                  "Copy existing recovery link (does not invalidate sent links)",
                )
              : localizeTerm(
                  this,
                  "merchelloAbandoned_copyLinkDisabledTooltip",
                  "Recovery links are only available for abandoned or recovered checkouts (%0%)",
                  localizedStatus,
                )}
            ?disabled=${!canCopy || isCopyBusy}
            @click=${(e: Event) => { e.stopPropagation(); void this._handleCopyLink(checkout); }}
          >
            <uui-icon name="icon-link"></uui-icon>
            ${isCopyBusy
              ? localizeTerm(this, "merchelloAbandoned_copying", "Copying...")
              : localizeTerm(this, "merchelloAbandoned_copyLink", "Copy link")}
          </uui-button>
          ${canWriteOrders && checkout.customerEmail
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloAbandoned_resendEmailLabel", "Resend recovery email")}
                  title=${this._getResendTitle(checkout)}
                  ?disabled=${!canResend || isResendBusy}
                  @click=${(e: Event) => { e.stopPropagation(); void this._handleResendEmail(checkout); }}
                >
                  <uui-icon name="icon-message"></uui-icon>
                  ${isResendBusy
                    ? localizeTerm(this, "merchelloCommon_sending", "Sending...")
                    : localizeTerm(this, "merchelloCommon_resend", "Resend")}
                </uui-button>
              `
            : nothing}
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderTable(): unknown {
    if (this._checkouts.length === 0) {
      return this._renderEmptyState();
    }

    const canWriteOrders = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);

    return html`
      <div class="table-container">
        <uui-table class="checkouts-table">
          <uui-table-head>
            <uui-table-head-cell>
              ${this._renderSortHeader(localizeTerm(this, "merchelloAbandoned_colCustomer", "Customer"), "Email")}
            </uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">
              ${this._renderSortHeader(localizeTerm(this, "merchelloCommon_total", "Total"), "Total")}
            </uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell>
              ${this._renderSortHeader(
                localizeTerm(this, "merchelloAbandoned_colDateAbandoned", "Date Abandoned"),
                "DateAbandoned",
              )}
            </uui-table-head-cell>
            <uui-table-head-cell>
              ${this._renderSortHeader(
                localizeTerm(this, "merchelloAbandoned_colLastActivity", "Last Activity"),
                "LastActivity",
              )}
            </uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAbandoned_colEmailsSent", "Emails Sent")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._checkouts.map((checkout) => this._renderRow(checkout, canWriteOrders))}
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
    return this._renderTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="abandoned-checkouts-container layout-container">
          ${this._renderSetupBanner()}
          ${this._renderStats()}
          ${this._renderFilters()}
          ${this._renderContent()}
          ${this._totalPages > 1 && !this._errorMessage
            ? html`
                <merchello-pagination
                  .state=${this._getPaginationState()}
                  .disabled=${this._isLoading}
                  @page-change=${this._handlePageChange}
                ></merchello-pagination>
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

    .setup-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      color: var(--uui-color-text);
    }

    .setup-banner uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .setup-banner-text {
      display: flex;
      flex-direction: column;
      gap: 2px;
      flex: 1;
      min-width: 220px;
      font-size: var(--uui-type-small-size);
    }

    .stats-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(170px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .stats-grid uui-box {
      --uui-box-default-padding: var(--uui-size-space-4);
    }

    .stat-card {
      display: grid;
      gap: var(--uui-size-space-1);
    }

    .stat-label {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .stat-value {
      color: var(--uui-color-text);
      font-size: 1.5rem;
      font-weight: 700;
      line-height: 1.15;
      font-variant-numeric: tabular-nums;
    }

    .stat-meta {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      font-variant-numeric: tabular-nums;
    }

    .search-box {
      width: 100%;
      max-width: 360px;
    }

    .date-filters {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .date-filter-field {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .date-filter-field input[type="date"] {
      height: var(--uui-size-11, 34px);
      padding: 0 var(--uui-size-space-2);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font-family: inherit;
      font-size: var(--uui-type-small-size);
    }

    .table-container {
      overflow-x: auto;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .checkouts-table {
      width: 100%;
    }

    .sort-button {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: 0;
      border: none;
      background: none;
      color: inherit;
      font: inherit;
      font-weight: 600;
      cursor: pointer;
    }

    .sort-button:hover {
      color: var(--uui-color-interactive);
    }

    .sort-icon {
      opacity: 0.25;
      font-size: 0.75rem;
    }

    .sort-icon.visible {
      opacity: 1;
      color: var(--uui-color-interactive);
    }

    uui-table-head-cell,
    uui-table-cell {
      white-space: nowrap;
      vertical-align: middle;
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

    .customer-cell,
    .amount-cell,
    .email-count-cell {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .amount-cell,
    .email-count-cell {
      align-items: flex-end;
    }

    uui-table-head-cell.numeric-col .sort-button {
      margin-inline-start: auto;
    }

    .customer-email {
      font-weight: 600;
      color: var(--uui-color-interactive);
    }

    .unsubscribed-tag {
      display: inline-block;
      align-self: flex-start;
      padding: 1px 6px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
      font-size: 0.7rem;
      font-weight: 600;
    }

    .amount-value,
    .tabular {
      font-variant-numeric: tabular-nums;
    }

    .amount-value {
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .customer-name,
    .item-count,
    .email-limit-label,
    .no-date {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .date-value {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .actions-header {
      text-align: end;
    }

    .actions-cell {
      display: flex;
      justify-content: flex-end;
      gap: var(--uui-size-space-2);
    }

    .actions-cell uui-button uui-icon {
      margin-inline-end: var(--uui-size-space-1);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }
  `,
  ];
}

export default MerchelloAbandonedCheckoutsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-abandoned-checkouts-list": MerchelloAbandonedCheckoutsListElement;
  }
}
