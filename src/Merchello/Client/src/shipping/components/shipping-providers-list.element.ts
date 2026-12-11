import { LitElement, html, css, nothing, unsafeHTML } from "@umbraco-cms/backoffice/external/lit";
import { sanitizeSvg } from "@shared/utils/sanitize-svg.js";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { ShippingProviderDto, ShippingProviderConfigurationDto } from "@shipping/types/shipping.types.js";
import { MERCHELLO_SHIPPING_PROVIDER_CONFIG_MODAL } from "@shipping/modals/shipping-provider-config-modal.token.js";
import { MERCHELLO_TEST_SHIPPING_PROVIDER_MODAL } from "@shipping/modals/test-provider-modal.token.js";
import { MERCHELLO_SETUP_INSTRUCTIONS_MODAL } from "@payment-providers/modals/setup-instructions-modal.token.js";
import { getShippingProviderIconSvg } from "@shipping/utils/brand-icons.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-shipping-providers-list")
export class MerchelloShippingProvidersListElement extends UmbElementMixin(LitElement) {
  @state() private _availableProviders: ShippingProviderDto[] = [];
  @state() private _configuredProviders: ShippingProviderConfigurationDto[] = [];
  @state() private _isSimpleMode = true;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #onStoreChanged = (): void => {
    if (this.#isConnected) void this._loadProviders();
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
    this._loadProviders();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadProviders(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const [availableResult, configuredResult, storeSettings] = await Promise.all([
        MerchelloApi.getAvailableShippingProviders(),
        MerchelloApi.getShippingProviders(),
        getStoreSettings(),
      ]);

      // Prevent state updates if component was disconnected during async operation
      if (!this.#isConnected) return;

      this._isSimpleMode = storeSettings.isSimpleMode;

      if (availableResult.error) {
        this._errorMessage = availableResult.error.message;
        this._isLoading = false;
        return;
      }

      if (configuredResult.error) {
        this._errorMessage = configuredResult.error.message;
        this._isLoading = false;
        return;
      }

      this._availableProviders = availableResult.data ?? [];
      this._configuredProviders = configuredResult.data ?? [];
    } catch (err) {
      // Prevent state updates if component was disconnected during async operation
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloShipping_failedToLoadProviders", "Failed to load providers");
    }

    this._isLoading = false;
  }

  private _getUnconfiguredProviders(): ShippingProviderDto[] {
    const configuredKeys = new Set(this._configuredProviders.map((p) => p.providerKey));
    // Only show providers that require global config and haven't been configured yet
    return this._availableProviders.filter(
      (p) => !configuredKeys.has(p.key) && p.configCapabilities?.requiresGlobalConfig
    );
  }

  private _getBuiltInProviders(): ShippingProviderDto[] {
    // Providers that don't require global configuration (always available)
    return this._availableProviders.filter((p) => !p.configCapabilities?.requiresGlobalConfig);
  }

  private async _openConfigModal(provider: ShippingProviderDto, configuration?: ShippingProviderConfigurationDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SHIPPING_PROVIDER_CONFIG_MODAL, {
      data: { provider, configuration },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved) {
      await this._loadProviders();
    }
  }

  private _openTestModal(configuration: ShippingProviderConfigurationDto): void {
    if (!this.#modalManager) return;

    this.#modalManager.open(this, MERCHELLO_TEST_SHIPPING_PROVIDER_MODAL, {
      data: { configuration },
    });
  }

  private async _toggleProvider(configuration: ShippingProviderConfigurationDto): Promise<void> {
    const { error } = await MerchelloApi.toggleShippingProvider(configuration.id, !configuration.isEnabled);

    // Prevent state updates if component was disconnected during async operation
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
        message: configuration.isEnabled
          ? localizeTerm(this, "merchelloShipping_providerDisabled", "%0% disabled", configuration.displayName)
          : localizeTerm(this, "merchelloShipping_providerEnabled", "%0% enabled", configuration.displayName),
      },
    });

    await this._loadProviders();
  }

  private async _deleteProvider(configuration: ShippingProviderConfigurationDto): Promise<void> {
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloShipping_removeProviderHeadline", "Remove Shipping Provider"),
        content: localizeTerm(
          this,
          "merchelloShipping_removeProviderConfirm",
          "Remove %0% from shipping providers.",
          configuration.displayName,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_remove", "Remove"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    const { error } = await MerchelloApi.deleteShippingProvider(configuration.id);

    // Prevent state updates if component was disconnected during async operation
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
        message: localizeTerm(this, "merchelloShipping_providerRemoved", "%0% removed", configuration.displayName),
      },
    });

    await this._loadProviders();
  }

  private _openSetupInstructions(provider: ShippingProviderDto): void {
    if (!this.#modalManager || !provider.setupInstructions) return;

    this.#modalManager.open(this, MERCHELLO_SETUP_INSTRUCTIONS_MODAL, {
      data: {
        providerName: provider.displayName,
        instructions: provider.setupInstructions,
      },
    });
  }

  private _renderProviderIcon(key: string, iconSvg?: string, fallbackIcon?: string): unknown {
    const svg = iconSvg ?? getShippingProviderIconSvg(key);
    if (svg) {
      return html`<span class="provider-icon-svg">${unsafeHTML(sanitizeSvg(svg))}</span>`;
    }
    return html`<uui-icon name="${fallbackIcon ?? 'icon-truck'}"></uui-icon>`;
  }

  private _renderConfiguredProvider(configuration: ShippingProviderConfigurationDto): unknown {
    const provider = configuration.provider;
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card configured ${configuration.isEnabled ? "enabled" : "disabled"}">
        <div class="provider-header">
          <div class="provider-info">
            ${this._renderProviderIcon(configuration.providerKey, provider?.iconSvg, provider?.icon)}
            <div class="provider-details">
              <span class="provider-name">${configuration.displayName}</span>
              <span class="provider-key">${configuration.providerKey}</span>
            </div>
          </div>
          <div class="provider-actions">
            ${canManage
              ? html`
                  <uui-toggle
                    .checked=${configuration.isEnabled}
                    @change=${() => this._toggleProvider(configuration)}
                    label=${configuration.isEnabled
                      ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
                      : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
                  ></uui-toggle>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloShipping_testNamedProvider", "Test %0%", configuration.displayName)}
                    title=${localizeTerm(this, "merchelloShipping_testProviderTooltip", "Test this provider with sample data")}
                    @click=${() => this._openTestModal(configuration)}
                  >
                    <uui-icon name="icon-lab"></uui-icon>
                    ${localizeTerm(this, "merchelloCommon_test", "Test")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloShipping_configureNamedProvider", "Configure %0%", configuration.displayName)}
                    title=${localizeTerm(this, "merchelloShipping_configureProviderTooltip", "Configure this provider")}
                    @click=${() => provider && this._openConfigModal(provider, configuration)}
                  >
                    <uui-icon name="icon-settings"></uui-icon>
                    ${localizeTerm(this, "merchelloCommon_configure", "Configure")}
                  </uui-button>
                `
              : nothing}
            ${provider?.setupInstructions
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloShipping_setupInstructions", "Setup Instructions")}
                    title=${localizeTerm(this, "merchelloShipping_setupInstructions", "Setup Instructions")}
                    @click=${() => this._openSetupInstructions(provider)}
                  >
                    <uui-icon name="icon-help-alt"></uui-icon>
                  </uui-button>
                `
              : nothing}
            ${canManage
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    label=${localizeTerm(this, "merchelloShipping_removeNamedProvider", "Remove %0%", configuration.displayName)}
                    title=${localizeTerm(this, "merchelloShipping_removeProviderTooltip", "Remove this provider")}
                    @click=${() => this._deleteProvider(configuration)}
                  >
                    <uui-icon name="icon-trash"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
        ${provider?.description
          ? html`<p class="provider-description">${provider.description}</p>`
          : nothing}
      </div>
    `;
  }

  private _renderBuiltInProvider(provider: ShippingProviderDto): unknown {
    return html`
      <div class="provider-card built-in">
        <div class="provider-header">
          <div class="provider-info">
            ${this._renderProviderIcon(provider.key, provider.iconSvg, provider.icon)}
            <div class="provider-details">
              <span class="provider-name">${provider.displayName}</span>
              <span class="provider-key">${provider.key}</span>
            </div>
          </div>
        </div>
        ${provider.description
          ? html`<p class="provider-description">${provider.description}</p>`
          : nothing}
      </div>
    `;
  }

  private _renderAvailableProvider(provider: ShippingProviderDto): unknown {
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card available">
        <div class="provider-header">
          <div class="provider-info">
            ${this._renderProviderIcon(provider.key, provider.iconSvg, provider.icon)}
            <div class="provider-details">
              <span class="provider-name">${provider.displayName}</span>
              <span class="provider-key">${provider.key}</span>
            </div>
          </div>
          <div class="provider-actions">
            ${provider.setupInstructions
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloShipping_setupInstructions", "Setup Instructions")}
                    title=${localizeTerm(this, "merchelloShipping_setupInstructions", "Setup Instructions")}
                    @click=${() => this._openSetupInstructions(provider)}
                  >
                    <uui-icon name="icon-help-alt"></uui-icon>
                  </uui-button>
                `
              : nothing}
            ${canManage
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloShipping_installNamedProvider", "Install %0%", provider.displayName)}
                    @click=${() => this._openConfigModal(provider)}
                  >
                    ${localizeTerm(this, "merchelloShipping_install", "Install")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
        ${provider.description
          ? html`<p class="provider-description">${provider.description}</p>`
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
              <span>${localizeTerm(this, "merchelloShipping_loadingProviders", "Loading shipping providers...")}</span>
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
                  @click=${this._loadProviders}>
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            </uui-box>
          </div>
        </umb-body-layout>
      `;
    }

    const unconfiguredProviders = this._getUnconfiguredProviders();
    const builtInProviders = this._getBuiltInProviders();

    return html`
      <umb-body-layout header-fit-height main-no-padding>
      <div class="content layout-container">
      <!-- Built-in Providers (always available, no config needed) -->
      ${builtInProviders.length > 0
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloShipping_builtInProviders", "Built-in Providers")}>
              <p class="section-description">
                ${this._isSimpleMode
                  ? localizeTerm(
                      this,
                      "merchelloShipping_builtInProvidersSimpleDescription",
                      "These providers are built-in and always available. No configuration required. Add shipping methods using these providers under Shipping.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloShipping_builtInProvidersWarehousesDescription",
                      "These providers are built-in and always available. No configuration required. Add shipping methods using these providers in your Warehouses.",
                    )}
              </p>
              <div class="providers-list">
                ${builtInProviders.map((provider) => this._renderBuiltInProvider(provider))}
              </div>
            </uui-box>
          `
        : nothing}

      <!-- Configured Third-Party Providers -->
      <uui-box headline=${localizeTerm(this, "merchelloShipping_configuredProviders", "Configured Shipping Providers")}>
        <p class="section-description">
          ${localizeTerm(
            this,
            "merchelloShipping_configuredProvidersDescription",
            "These shipping providers are installed and configured. Toggle the switch to enable or disable a provider.",
          )}
        </p>
        ${this._configuredProviders.length === 0
          ? html`<p class="no-items">${localizeTerm(this, "merchelloShipping_noConfiguredProviders", "No third-party shipping providers configured yet.")}</p>`
          : html`
              <div class="providers-list">
                ${this._configuredProviders.map((config) =>
                  this._renderConfiguredProvider(config)
                )}
              </div>
            `}
      </uui-box>

      <!-- Available Third-Party Providers -->
      ${unconfiguredProviders.length > 0
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloShipping_availableProviders", "Available Shipping Providers")}>
              <p class="section-description">
                ${localizeTerm(
                  this,
                  "merchelloShipping_availableProvidersDescription",
                  'These shipping providers require API credentials. Click "Install" to configure.',
                )}
              </p>
              <div class="providers-list">
                ${unconfiguredProviders.map((provider) =>
                  this._renderAvailableProvider(provider)
                )}
              </div>
            </uui-box>
          `
        : nothing}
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

    .section-description {
      color: var(--uui-color-text-alt);
      margin: 0 0 var(--uui-size-space-4) 0;
    }

    .no-items {
      color: var(--uui-color-text-alt);
      font-style: italic;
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
      padding: var(--uui-size-space-4);
    }

    .provider-card.configured.enabled {
      border-inline-start: 3px solid var(--uui-color-positive);
    }

    .provider-card.configured.disabled,
    .provider-card.available {
      border-inline-start: 3px solid var(--uui-color-border-emphasis);
    }

    .provider-card.built-in {
      border-inline-start: 3px solid var(--uui-color-positive);
      background: var(--uui-color-surface-alt);
    }

    .provider-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .provider-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .provider-info > uui-icon {
      font-size: 1.5rem;
      color: var(--uui-color-text-alt);
    }

    .provider-icon-svg {
      display: flex;
      align-items: center;
      justify-content: center;
      width: 24px;
      height: 24px;
    }

    .provider-icon-svg svg {
      width: 100%;
      height: 100%;
    }

    .provider-details {
      display: flex;
      flex-direction: column;
    }

    .provider-name {
      font-weight: 600;
      font-size: 1rem;
    }

    .provider-key {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      font-family: monospace;
    }

    .provider-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .provider-description {
      margin: var(--uui-size-space-3) 0 0 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      line-height: 1.4;
    }
  `,
  ];
}

export default MerchelloShippingProvidersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-providers-list": MerchelloShippingProvidersListElement;
  }
}
