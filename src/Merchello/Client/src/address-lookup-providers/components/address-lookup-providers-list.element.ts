import { LitElement, html, css, nothing, unsafeHTML } from "@umbraco-cms/backoffice/external/lit";
import { sanitizeSvg } from "@shared/utils/sanitize-svg.js";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { AddressLookupProviderDto } from '@address-lookup-providers/types/address-lookup-providers.types.js';
import { MERCHELLO_ADDRESS_LOOKUP_PROVIDER_CONFIG_MODAL } from "@address-lookup-providers/modals/address-lookup-provider-config-modal.token.js";
import { MERCHELLO_TEST_ADDRESS_LOOKUP_PROVIDER_MODAL } from "@address-lookup-providers/modals/test-provider-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-address-lookup-providers-list")
export class MerchelloAddressLookupProvidersListElement extends UmbElementMixin(LitElement) {
  @state() private _providers: AddressLookupProviderDto[] = [];
  @state() private _isLoading = true;
  @state() private _isDeactivating = false;
  @state() private _errorMessage: string | null = null;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;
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
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const { data, error } = await MerchelloApi.getAddressLookupProviders();

      if (!this.#isConnected || requestId !== this.#loadRequestId) return;

      if (error) {
        this._errorMessage = error.message;
        this._isLoading = false;
        return;
      }

      this._providers = data ?? [];
    } catch (err) {
      if (!this.#isConnected || requestId !== this.#loadRequestId) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloProviders_failedToLoadProviders", "Failed to load providers");
    }

    this._isLoading = false;
  }

  private async _activateProvider(provider: AddressLookupProviderDto): Promise<void> {
    if (provider.isActive) return;

    if (provider.requiresApiCredentials && !provider.isConfigured) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloAddressLookup_configureBeforeActivatingHeadline",
            "Configuration required",
          ),
          message: localizeTerm(
            this,
            "merchelloAddressLookup_configureBeforeActivatingMessage",
            "Configure credentials for %0% before activating it for checkout.",
            provider.displayName,
          ),
        },
      });
      this._openConfigModal(provider);
      return;
    }

    const { error } = await MerchelloApi.activateAddressLookupProvider(provider.alias);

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
          "merchelloAddressLookup_providerNowActive",
          "%0% is now the active address lookup provider",
          provider.displayName,
        ),
      },
    });

    await this._loadData();
  }

  private async _deactivateProviders(): Promise<void> {
    if (this._isDeactivating) return;

    this._isDeactivating = true;
    const { error } = await MerchelloApi.deactivateAddressLookupProviders();

    if (!this.#isConnected) return;

    this._isDeactivating = false;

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
        headline: localizeTerm(this, "merchelloCommon_disabled", "Disabled"),
        message: localizeTerm(
          this,
          "merchelloAddressLookup_disabledForCheckout",
          "Address lookup has been disabled for checkout.",
        ),
      },
    });

    await this._loadData();
  }

  private _openConfigModal(provider: AddressLookupProviderDto): void {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_ADDRESS_LOOKUP_PROVIDER_CONFIG_MODAL, {
      data: { provider },
    });

    modal.onSubmit().then((result) => {
      if (result?.isSaved) {
        this._loadData();
      }
    }).catch(() => {
      // Modal closed without saving
    });
  }

  private _openTestModal(provider: AddressLookupProviderDto): void {
    if (!this.#modalManager) return;

    this.#modalManager.open(this, MERCHELLO_TEST_ADDRESS_LOOKUP_PROVIDER_MODAL, {
      data: { provider },
    });
  }

  private _getActiveProvider(): AddressLookupProviderDto | undefined {
    return this._providers.find(p => p.isActive);
  }

  private _formatSupportedCountries(provider?: AddressLookupProviderDto): string {
    if (!provider) return "-";
    const countries = provider.supportedCountries;
    if (!countries || countries.length === 0) {
      return localizeTerm(this, "merchelloAddressLookup_allCountries", "All countries");
    }
    if (countries.some((c) => c === "*")) {
      return localizeTerm(this, "merchelloAddressLookup_allCountries", "All countries");
    }
    return countries.join(", ");
  }

  private _renderProviderIcon(provider: AddressLookupProviderDto): unknown {
    if (provider.iconSvg) {
      return html`<span class="provider-icon-svg">${unsafeHTML(sanitizeSvg(provider.iconSvg))}</span>`;
    }
    return html`<uui-icon name="${provider.icon ?? "icon-map-location"}"></uui-icon>`;
  }

  private _renderStatusBox(): unknown {
    const activeProvider = this._getActiveProvider();

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloAddressLookup_statusHeadline",
          "Address Lookup Status",
        )}
      >
        ${this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage)
          ? html`
              <uui-button
                slot="header-actions"
                look="secondary"
                label=${localizeTerm(this, "merchelloCommon_disable", "Disable")}
                ?disabled=${!activeProvider || this._isDeactivating}
                @click=${this._deactivateProviders}
              >
                ${this._isDeactivating ? html`<uui-loader-circle></uui-loader-circle>` : html`<uui-icon name="icon-remove"></uui-icon>`}
                <span>
                  ${this._isDeactivating
                    ? localizeTerm(this, "merchelloAddressLookup_disabling", "Disabling...")
                    : localizeTerm(this, "merchelloCommon_disable", "Disable")}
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
              <uui-icon name="icon-globe"></uui-icon>
            </div>
            <div class="status-card-content">
              <span class="status-card-label">
                ${localizeTerm(this, "merchelloAddressLookup_coverage", "Coverage")}
              </span>
              <span class="status-card-value small">${this._formatSupportedCountries(activeProvider)}</span>
            </div>
          </div>

          <div class="status-card">
            <div class="status-card-icon">
              <uui-icon name="icon-check"></uui-icon>
            </div>
            <div class="status-card-content">
              <span class="status-card-label">
                ${localizeTerm(this, "merchelloAddressLookup_checkoutStatus", "Checkout Status")}
              </span>
              <span class="status-card-value">
                ${activeProvider
                  ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
                  : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
              </span>
            </div>
          </div>
        </div>

        <p class="status-hint">
          ${localizeTerm(
            this,
            "merchelloAddressLookup_statusHint",
            "Only one provider can be active at a time. Disable to fall back to manual address entry only.",
          )}
        </p>
      </uui-box>
    `;
  }

  private _renderProvider(provider: AddressLookupProviderDto): unknown {
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card ${provider.isActive ? "active" : ""}">
        <div class="provider-main">
          <div class="provider-info">
            <div class="provider-icon">
              ${this._renderProviderIcon(provider)}
            </div>
            <div class="provider-details">
              <div class="provider-title-row">
                <span class="provider-name">${provider.displayName}</span>
                ${provider.requiresApiCredentials && !provider.isConfigured
                  ? html`
                      <span class="setup-required-badge">
                        ${localizeTerm(
                          this,
                          "merchelloAddressLookup_setupRequired",
                          "Setup required",
                        )}
                      </span>
                    `
                  : nothing}
              </div>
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
            ${provider.isActive && canManage
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(
                      this,
                      "merchelloAddressLookup_disableNamed",
                      "Disable %0%",
                      provider.displayName,
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloAddressLookup_disableThisProvider",
                      "Disable this provider",
                    )}
                    @click=${this._deactivateProviders}
                    ?disabled=${this._isDeactivating}
                  >
                    <uui-icon name="icon-remove"></uui-icon>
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

        ${provider.setupInstructions
          ? html`<p class="provider-setup">${provider.setupInstructions}</p>`
          : nothing}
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
                  "merchelloAddressLookup_loadingProviders",
                  "Loading address lookup providers...",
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

          <uui-box
            headline=${localizeTerm(this, "merchelloProviders_availableProviders", "Available Providers")}
          >
            <p class="section-description">
              ${localizeTerm(
                this,
                "merchelloAddressLookup_availableProvidersDescription",
                "Select which address lookup provider to use in checkout. If none are active, customers will enter addresses manually.",
              )}
            </p>
            ${this._providers.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-map-location"
                    headline=${localizeTerm(
                      this,
                      "merchelloAddressLookup_noProvidersDiscovered",
                      "No address lookup providers discovered.",
                    )}
                    message=${localizeTerm(
                      this,
                      "merchelloProviders_providersDiscoveredHint",
                      "Providers are discovered automatically from installed packages.",
                    )}
                  ></merchello-empty-state>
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

    .status-hint {
      margin-top: var(--uui-size-space-4);
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    /* Provider Cards */
    .section-description {
      color: var(--uui-color-text-alt);
      margin: 0 0 var(--uui-size-space-4) 0;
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

    .provider-icon uui-icon,
    .provider-icon-svg {
      display: flex;
      align-items: center;
      justify-content: center;
      font-size: 1.5rem;
      color: var(--uui-color-text-alt);
      width: 24px;
      height: 24px;
    }

    .provider-icon-svg svg {
      width: 100%;
      height: 100%;
    }

    .provider-card.active .provider-icon {
      background: color-mix(in srgb, var(--uui-color-positive) 12%, var(--uui-color-surface));
    }

    .provider-card.active .provider-icon uui-icon,
    .provider-card.active .provider-icon-svg {
      color: var(--uui-color-positive);
    }

    .provider-details {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      min-width: 0;
    }

    .provider-title-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .setup-required-badge {
      display: inline-flex;
      align-items: center;
      padding: 2px 8px;
      border-radius: var(--uui-border-radius);
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
      font-size: 0.72rem;
      font-weight: 600;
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

    .provider-setup {
      margin: var(--uui-size-space-4) 0 0 0;
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }
  `,
  ];
}

export default MerchelloAddressLookupProvidersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-address-lookup-providers-list": MerchelloAddressLookupProvidersListElement;
  }
}
