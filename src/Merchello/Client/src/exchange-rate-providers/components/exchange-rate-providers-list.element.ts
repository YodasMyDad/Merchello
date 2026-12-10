import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatNumber } from "@shared/utils/formatting.js";
import type { ExchangeRateProviderDto, ExchangeRateSnapshotDto } from '@exchange-rate-providers/types/exchange-rate-providers.types.js';
import { MERCHELLO_EXCHANGE_RATE_PROVIDER_CONFIG_MODAL } from "@exchange-rate-providers/modals/exchange-rate-provider-config-modal.token.js";
import { MERCHELLO_TEST_EXCHANGE_RATE_PROVIDER_MODAL } from "@exchange-rate-providers/modals/test-provider-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-exchange-rate-providers-list")
export class MerchelloExchangeRateProvidersListElement extends UmbElementMixin(LitElement) {
  @state() private _providers: ExchangeRateProviderDto[] = [];
  @state() private _snapshot: ExchangeRateSnapshotDto | null = null;
  @state() private _isLoading = true;
  @state() private _isRefreshing = false;
  @state() private _errorMessage: string | null = null;
  @state() private _storeCurrency = "USD";
  @state() private _ratesFilter = "";
  @state() private _showAllRates = false;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #onStoreChanged = (): void => {
    if (this.#isConnected) void this._loadData();
  };

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this._loadData();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadData(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const storeSettings = await getStoreSettings();
      if (storeSettings) {
        this._storeCurrency = storeSettings.currencyCode;
      }

      const [providersResult, snapshotResult] = await Promise.all([
        MerchelloApi.getExchangeRateProviders(),
        MerchelloApi.getExchangeRateSnapshot(),
      ]);

      if (!this.#isConnected) return;

      if (providersResult.error) {
        this._errorMessage = providersResult.error.message;
        this._isLoading = false;
        return;
      }

      this._providers = providersResult.data ?? [];
      this._snapshot = snapshotResult.data ?? null;
    } catch (err) {
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloProviders_failedToLoadProviders", "Failed to load providers");
    }

    this._isLoading = false;
  }

  private async _activateProvider(provider: ExchangeRateProviderDto): Promise<void> {
    if (provider.isActive) return;

    const { error } = await MerchelloApi.activateExchangeRateProvider(provider.alias);

    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStatus_success", "Success"),
        message: localizeTerm(
          this,
          "merchelloExchangeRates_providerNowActive",
          "%0% is now the active exchange rate provider",
          provider.displayName,
        ),
      },
    });

    await this._loadData();
  }

  private async _refreshRates(): Promise<void> {
    this._isRefreshing = true;

    const { error } = await MerchelloApi.refreshExchangeRates();

    if (!this.#isConnected) return;

    this._isRefreshing = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStatus_success", "Success"),
        message: localizeTerm(
          this,
          "merchelloExchangeRates_ratesRefreshed",
          "Exchange rates refreshed",
        ),
      },
    });

    await this._loadData();
  }

  private _openConfigModal(provider: ExchangeRateProviderDto): void {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_EXCHANGE_RATE_PROVIDER_CONFIG_MODAL, {
      data: { provider },
    });

    modal.onSubmit().then((result) => {
      if (result?.isSaved) {
        this._loadData();
      }
    }).catch(() => {
      // Modal was closed without saving
    });
  }

  private _openTestModal(provider: ExchangeRateProviderDto): void {
    if (!this.#modalManager) return;

    this.#modalManager.open(this, MERCHELLO_TEST_EXCHANGE_RATE_PROVIDER_MODAL, {
      data: { provider },
    });
  }

  private _formatDate(dateString?: string): string {
    if (!dateString) return localizeTerm(this, "merchelloCommon_never", "Never");
    const date = new Date(dateString);
    return date.toLocaleString(getActiveBackofficeLocale(this));
  }

  private _getActiveProvider(): ExchangeRateProviderDto | undefined {
    return this._providers.find(p => p.isActive);
  }

  private _renderStatusBox(): unknown {
    const activeProvider = this._getActiveProvider();
    const rateCount = this._snapshot?.rates ? Object.keys(this._snapshot.rates).length : 0;
    const lastUpdated = this._formatDate(this._snapshot?.lastFetchedAt ?? this._snapshot?.timestampUtc);
    const currencyUnit =
      rateCount === 1
        ? localizeTerm(this, "merchelloExchangeRates_currencyUnitSingular", "currency")
        : localizeTerm(this, "merchelloExchangeRates_currencyUnitPlural", "currencies");

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloExchangeRates_statusHeadline",
          "Exchange Rate Status",
        )}
      >
        ${this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage)
          ? html`
              <uui-button
                slot="header-actions"
                look="secondary"
                label=${localizeTerm(this, "merchelloExchangeRates_refreshNow", "Refresh Now")}
                ?disabled=${this._isRefreshing || !activeProvider}
                @click=${this._refreshRates}
              >
                ${this._isRefreshing ? html`<uui-loader-circle></uui-loader-circle>` : html`<uui-icon name="icon-sync"></uui-icon>`}
                <span>
                  ${this._isRefreshing
                    ? localizeTerm(this, "merchelloExchangeRates_refreshing", "Refreshing...")
                    : localizeTerm(this, "merchelloExchangeRates_refreshNow", "Refresh Now")}
                </span>
              </uui-button>
            `
          : nothing}

        <div class="status-grid">
          <div class="status-card">
            <div class="status-card-icon">
              <uui-icon name="icon-server-alt"></uui-icon>
            </div>
            <div class="status-card-content">
              <span class="status-card-label">
                ${localizeTerm(this, "merchelloProviders_activeProvider", "Active Provider")}
              </span>
              <span class="status-card-value">
                ${activeProvider?.displayName ??
                localizeTerm(this, "merchelloProviders_noneConfigured", "None configured")}
              </span>
            </div>
          </div>

          <div class="status-card">
            <div class="status-card-icon">
              <uui-icon name="icon-coins-dollar-alt"></uui-icon>
            </div>
            <div class="status-card-content">
              <span class="status-card-label">
                ${localizeTerm(this, "merchelloExchangeRates_baseCurrency", "Base Currency")}
              </span>
              <span class="status-card-value">${this._snapshot?.baseCurrency ?? this._storeCurrency}</span>
            </div>
          </div>

          <div class="status-card">
            <div class="status-card-icon">
              <uui-icon name="icon-axis-rotation"></uui-icon>
            </div>
            <div class="status-card-content">
              <span class="status-card-label">
                ${localizeTerm(this, "merchelloExchangeRates_availableRates", "Available Rates")}
              </span>
              <span class="status-card-value">${rateCount} <span class="status-card-unit">${currencyUnit}</span></span>
            </div>
          </div>

          <div class="status-card">
            <div class="status-card-icon">
              <uui-icon name="icon-time"></uui-icon>
            </div>
            <div class="status-card-content">
              <span class="status-card-label">
                ${localizeTerm(this, "merchelloExchangeRates_lastUpdated", "Last Updated")}
              </span>
              <span class="status-card-value small">${lastUpdated}</span>
            </div>
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderRatesSnapshotBox(): unknown {
    const rates = this._snapshot?.rates;
    if (!rates || Object.keys(rates).length === 0) {
      return nothing;
    }

    const baseCurrency = this._snapshot?.baseCurrency ?? this._storeCurrency;
    const filter = this._ratesFilter.trim().toUpperCase();
    const entries = Object.entries(rates)
      .filter(([code]) => !filter || code.toUpperCase().includes(filter))
      .sort(([a], [b]) => a.localeCompare(b));
    const visibleEntries = this._showAllRates || filter ? entries : entries.slice(0, 12);
    const toggleRatesLabel = this._showAllRates
      ? localizeTerm(this, "merchelloExchangeRates_showFewerRates", "Show fewer rates")
      : localizeTerm(
          this,
          "merchelloExchangeRates_showAllRates",
          "Show all %0% rates",
          entries.length,
        );

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloExchangeRates_cachedRatesHeadline",
          "Cached Exchange Rates",
        )}
      >
        <div class="rates-toolbar">
          <p class="section-description rates-description">
            ${localizeTerm(
              this,
              "merchelloExchangeRates_cachedRatesDescription",
              "Rates are relative to store base currency %0% (display multiplies by store→target; invoicing locks target→store).",
              baseCurrency,
            )}
          </p>
          <uui-input
            class="rates-filter-input"
            type="search"
            label=${localizeTerm(
              this,
              "merchelloExchangeRates_filterCurrencies",
              "Filter currencies",
            )}
            placeholder=${localizeTerm(
              this,
              "merchelloExchangeRates_filterPlaceholder",
              "Filter (e.g. EUR, GBP)...",
            )}
            .value=${this._ratesFilter}
            @input=${(e: Event) => {
              this._ratesFilter = (e.target as HTMLInputElement).value;
            }}
          >
            <uui-icon name="icon-search" slot="prepend"></uui-icon>
          </uui-input>
        </div>

        ${entries.length === 0
          ? html`<p class="section-description">
              ${localizeTerm(
                this,
                "merchelloExchangeRates_noCachedRatesMatch",
                'No cached rates match "%0%".',
                this._ratesFilter,
              )}
            </p>`
          : html`
              <uui-table class="rates-table">
                <uui-table-head>
                  <uui-table-head-cell>
                    ${localizeTerm(this, "merchelloCommon_currency", "Currency")}
                  </uui-table-head-cell>
                  <uui-table-head-cell>
                    ${localizeTerm(
                      this,
                      "merchelloExchangeRates_colDisplayRate",
                      "1 %0% = (Display)",
                      baseCurrency,
                    )}
                  </uui-table-head-cell>
                  <uui-table-head-cell>
                    ${localizeTerm(
                      this,
                      "merchelloExchangeRates_colInvoiceLock",
                      "1 Target = (Invoice Lock)",
                    )}
                  </uui-table-head-cell>
                </uui-table-head>
                ${visibleEntries.map(
                  ([code, rate]) => html`
                    <uui-table-row>
                      <uui-table-cell><strong>${code}</strong></uui-table-cell>
                      <uui-table-cell>${formatNumber(rate, 6)} ${code}</uui-table-cell>
                      <uui-table-cell>${rate > 0 ? `${formatNumber(1 / rate, 6)} ${baseCurrency}` : "—"}</uui-table-cell>
                    </uui-table-row>
                  `
                )}
              </uui-table>
              ${!filter && entries.length > 12
                ? html`
                    <div class="rates-footer">
                      <uui-button
                        look="secondary"
                        compact
                        label=${toggleRatesLabel}
                        @click=${() => {
                          this._showAllRates = !this._showAllRates;
                        }}
                      >
                        ${toggleRatesLabel}
                      </uui-button>
                    </div>
                  `
                : nothing}
            `}
      </uui-box>
    `;
  }

  private _renderProvider(provider: ExchangeRateProviderDto): unknown {
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card ${provider.isActive ? 'active' : ''}">
        <div class="provider-main">
          <div class="provider-info">
            <div class="provider-icon">
              ${provider.icon
                ? html`<uui-icon name="${provider.icon}"></uui-icon>`
                : html`<uui-icon name="icon-globe"></uui-icon>`}
            </div>
            <div class="provider-details">
              <span class="provider-name">${provider.displayName}</span>
              <span class="provider-alias">${provider.alias}</span>
              ${provider.description
                ? html`<p class="provider-description">${provider.description}</p>`
                : nothing}
            </div>
          </div>

          <div class="provider-actions">
            ${provider.isActive
              ? html`<span class="active-badge">
                  <uui-icon name="icon-check"></uui-icon>
                  ${localizeTerm(this, "merchelloCommon_active", "Active")}
                </span>`
              : canManage
                ? html`
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloProviders_setActive", "Set Active")}
                      @click=${() => this._activateProvider(provider)}
                    >
                      ${localizeTerm(this, "merchelloProviders_setActive", "Set Active")}
                    </uui-button>
                  `
                : nothing}
            ${canManage
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(
                      this,
                      "merchelloProviders_testNamed",
                      "Test %0%",
                      provider.displayName,
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloProviders_testThisProvider",
                      "Test this provider",
                    )}
                    @click=${() => this._openTestModal(provider)}
                  >
                    <uui-icon name="icon-lab"></uui-icon>
                    ${localizeTerm(this, "merchelloCommon_test", "Test")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(
                      this,
                      "merchelloProviders_configureNamed",
                      "Configure %0%",
                      provider.displayName,
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloProviders_configureThisProvider",
                      "Configure this provider",
                    )}
                    @click=${() => this._openConfigModal(provider)}
                  >
                    <uui-icon name="icon-settings"></uui-icon>
                    ${localizeTerm(this, "merchelloCommon_configure", "Configure")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

      </div>
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="content layout-container">
            <div class="loading">
              <uui-loader></uui-loader>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloExchangeRates_loadingProviders",
                  "Loading exchange rate providers...",
                )}
              </span>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    if (this._errorMessage) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="content layout-container">
            <uui-box>
              <div class="error">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._errorMessage}</span>
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${this._loadData}
                >
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            </uui-box>
          </div>
        </umb-body-layout>
      `;
    }

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="content layout-container">
          ${this._renderStatusBox()}

          ${this._renderRatesSnapshotBox()}

          <uui-box
            headline=${localizeTerm(this, "merchelloProviders_availableProviders", "Available Providers")}
          >
            <p class="section-description">
              ${localizeTerm(
                this,
                "merchelloExchangeRates_availableProvidersDescription",
                "Select which exchange rate provider to use for currency conversions. Only one provider can be active at a time.",
              )}
            </p>
            ${this._providers.length === 0
              ? html`
                  <div class="empty-state">
                    <uui-icon name="icon-globe"></uui-icon>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloExchangeRates_noProvidersDiscovered",
                        "No exchange rate providers discovered.",
                      )}
                    </p>
                    <p class="empty-hint">
                      ${localizeTerm(
                        this,
                        "merchelloExchangeRates_noProvidersHint",
                        "Exchange rate providers are discovered automatically from installed packages.",
                      )}
                    </p>
                  </div>
                `
              : html`
                  <div class="providers-list">
                    ${this._providers.map((provider) => this._renderProvider(provider))}
                  </div>
                `}
          </uui-box>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    css`
    :host {
      display: block;
      height: 100%;
    }

    .loading {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-2);
      gap: var(--uui-size-space-4);
    }

    .error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    /* Status Box */
    uui-box uui-button[slot="header-actions"] uui-icon,
    uui-box uui-button[slot="header-actions"] uui-loader-circle {
      margin-inline-end: var(--uui-size-space-2);
    }

    .status-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .status-card {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    .status-card-icon {
      display: flex;
      align-items: center;
      justify-content: center;
      width: 40px;
      height: 40px;
      background: var(--uui-color-surface);
      border-radius: var(--uui-border-radius);
      flex-shrink: 0;
    }

    .status-card-icon uui-icon {
      font-size: 1.25rem;
      color: var(--uui-color-interactive);
    }

    .status-card-content {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .status-card-label {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
      text-transform: uppercase;
      letter-spacing: 0.025em;
    }

    .status-card-value {
      font-size: 1.125rem;
      font-weight: 700;
      color: var(--uui-color-text);
    }

    .status-card-value.small {
      font-size: 0.875rem;
      font-weight: 600;
    }

    .status-card-unit {
      font-size: 0.75rem;
      font-weight: 400;
      color: var(--uui-color-text-alt);
    }

    /* Provider Cards */
    .section-description {
      color: var(--uui-color-text-alt);
      margin: 0 0 var(--uui-size-space-4) 0;
    }

    .rates-description {
      margin: 0;
    }

    .rates-filter-input {
      min-width: 240px;
    }

    .empty-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-2);
      text-align: center;
      color: var(--uui-color-text-alt);
    }

    .empty-state uui-icon {
      font-size: 3rem;
      margin-bottom: var(--uui-size-space-4);
      opacity: 0.5;
    }

    .empty-state p {
      margin: 0;
    }

    .empty-hint {
      font-size: 0.875rem;
      margin-top: var(--uui-size-space-2) !important;
    }

    .providers-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .provider-card {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-5);
      transition: border-color 120ms ease, box-shadow 120ms ease;
    }

    .provider-card:hover {
      border-color: var(--uui-color-border-emphasis);
    }

    .provider-card.active {
      border-inline-start: 4px solid var(--uui-color-positive);
      background: var(--uui-color-surface);
    }

    .provider-main {
      display: flex;
      justify-content: space-between;
      align-items: flex-start;
      gap: var(--uui-size-space-4);
    }

    .provider-info {
      display: flex;
      gap: var(--uui-size-space-4);
      flex: 1;
      min-width: 0;
    }

    .provider-icon {
      display: flex;
      align-items: center;
      justify-content: center;
      width: 48px;
      height: 48px;
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      flex-shrink: 0;
    }

    .provider-icon uui-icon {
      font-size: 1.5rem;
      color: var(--uui-color-text-alt);
    }

    .provider-card.active .provider-icon {
      background: color-mix(in srgb, var(--uui-color-positive) 12%, var(--uui-color-surface));
    }

    .provider-card.active .provider-icon uui-icon {
      color: var(--uui-color-positive);
    }

    .provider-details {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      min-width: 0;
    }

    .provider-name {
      font-weight: 700;
      font-size: 1.1rem;
    }

    .provider-alias {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      font-family: monospace;
    }

    .provider-description {
      margin: var(--uui-size-space-2) 0 0 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      line-height: 1.4;
    }

    .provider-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
      flex-wrap: wrap;
      justify-content: flex-end;
    }

    .active-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-4);
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
      border-radius: var(--uui-border-radius);
      font-size: 0.875rem;
      font-weight: 600;
    }

    .active-badge uui-icon {
      font-size: 0.875rem;
    }

    .rates-toolbar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
    }

    .rates-table {
      width: 100%;
    }

    .rates-footer {
      margin-top: var(--uui-size-space-3);
      display: flex;
      justify-content: center;
    }

  `,
  ];
}

export default MerchelloExchangeRateProvidersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-exchange-rate-providers-list": MerchelloExchangeRateProvidersListElement;
  }
}
