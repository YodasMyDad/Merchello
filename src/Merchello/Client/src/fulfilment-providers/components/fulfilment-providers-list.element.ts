import { LitElement, html, css, nothing, unsafeHTML } from "@umbraco-cms/backoffice/external/lit";
import { sanitizeSvg } from "@shared/utils/sanitize-svg.js";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  FulfilmentProviderDto,
  FulfilmentProviderListItemDto,
} from "@fulfilment-providers/types/fulfilment-providers.types.js";
import { MERCHELLO_FULFILMENT_PROVIDER_CONFIG_MODAL } from "@fulfilment-providers/modals/fulfilment-provider-config-modal.token.js";
import { MERCHELLO_TEST_FULFILMENT_PROVIDER_MODAL } from "@fulfilment-providers/modals/test-provider-modal.token.js";
import { getFulfilmentProviderIconSvg } from "@fulfilment-providers/utils/brand-icons.js";
import "@fulfilment-providers/components/sync-logs-list.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const SUPPLIER_DIRECT_PROVIDER_KEY = "supplier-direct";

@customElement("merchello-fulfilment-providers-list")
export class MerchelloFulfilmentProvidersListElement extends UmbElementMixin(LitElement) {
  @state() private _availableProviders: FulfilmentProviderDto[] = [];
  @state() private _configuredProviders: FulfilmentProviderListItemDto[] = [];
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
      const [availableResult, configuredResult] = await Promise.all([
        MerchelloApi.getAvailableFulfilmentProviders(),
        MerchelloApi.getFulfilmentProviderConfigurations(),
      ]);

      if (!this.#isConnected) return;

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
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloFulfilment_failedToLoadProviders", "Failed to load providers");
    }

    this._isLoading = false;
  }

  private _getUnconfiguredProviders(): FulfilmentProviderDto[] {
    const configuredKeys = new Set(this._configuredProviders.map((p) => p.key));
    return this._availableProviders.filter((p) => !configuredKeys.has(p.key));
  }

  private async _openConfigModal(provider: FulfilmentProviderDto, configured?: FulfilmentProviderListItemDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_FULFILMENT_PROVIDER_CONFIG_MODAL, {
      data: { provider, configured },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved) {
      await this._loadProviders();
    }
  }

  private async _toggleProvider(provider: FulfilmentProviderListItemDto): Promise<void> {
    if (!provider.configurationId) return;

    const { error } = await MerchelloApi.toggleFulfilmentProvider(provider.configurationId, !provider.isEnabled);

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
        message: provider.isEnabled
          ? localizeTerm(this, "merchelloFulfilment_providerDisabled", "%0% disabled", provider.displayName)
          : localizeTerm(this, "merchelloFulfilment_providerEnabled", "%0% enabled", provider.displayName),
      },
    });

    await this._loadProviders();
  }

  private async _deleteProvider(provider: FulfilmentProviderListItemDto): Promise<void> {
    if (!provider.configurationId) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloFulfilment_removeProviderHeadline", "Remove Fulfilment Provider"),
        content: localizeTerm(
          this,
          "merchelloFulfilment_removeProviderConfirm",
          "Remove %0% from fulfilment providers. This action cannot be undone.",
          provider.displayName,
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
    if (!this.#isConnected) return;

    const { error } = await MerchelloApi.deleteFulfilmentProvider(provider.configurationId);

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
        message: localizeTerm(this, "merchelloFulfilment_providerRemoved", "%0% removed", provider.displayName),
      },
    });

    await this._loadProviders();
  }

  private _openTestModal(provider: FulfilmentProviderListItemDto): void {
    if (!this.#modalManager) return;

    this.#modalManager.open(this, MERCHELLO_TEST_FULFILMENT_PROVIDER_MODAL, {
      data: { provider },
    });
  }

  private async _copyToClipboard(value: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(value);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloFulfilment_webhookUrlCopied", "Webhook URL copied to clipboard."),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloFulfilment_copyFailedHeadline", "Copy Failed"),
          message: localizeTerm(this, "merchelloFulfilment_copyWebhookUrlFailed", "Unable to copy webhook URL."),
        },
      });
    }
  }

  private _renderProviderIcon(key: string, iconSvg?: string, fallbackIcon?: string): unknown {
    const svg = iconSvg ?? getFulfilmentProviderIconSvg(key);
    if (svg) {
      return html`<span class="provider-icon-svg">${unsafeHTML(sanitizeSvg(svg))}</span>`;
    }
    return html`<uui-icon name="${fallbackIcon ?? 'icon-box'}"></uui-icon>`;
  }


  private _renderConfiguredProvider(provider: FulfilmentProviderListItemDto): unknown {
    const availableProvider = this._availableProviders.find(p => p.key === provider.key);
    const showGenericTestButton = provider.key !== SUPPLIER_DIRECT_PROVIDER_KEY;
    const supportsWebhooks = availableProvider?.supportsWebhooks ?? provider.supportsWebhooks;
    const webhookUrl = `${window.location.origin}/umbraco/merchello/webhooks/fulfilment/${provider.key}`;
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card configured ${provider.isEnabled ? "enabled" : "disabled"}">
        <div class="provider-header">
          <div class="provider-info">
            ${this._renderProviderIcon(provider.key, provider.iconSvg, provider.icon)}
            <div class="provider-details">
              <span class="provider-name">${provider.displayName}</span>
              <span class="provider-key">${provider.key}</span>
            </div>
          </div>
          ${canManage
            ? html`
                <div class="provider-actions">
                  <uui-toggle
                    .checked=${provider.isEnabled}
                    @change=${() => this._toggleProvider(provider)}
                    label=${provider.isEnabled
                      ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
                      : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
                  ></uui-toggle>
                  ${showGenericTestButton
                    ? html`
                        <uui-button
                          look="secondary"
                          label=${localizeTerm(this, "merchelloFulfilment_testNamedProvider", "Test %0%", provider.displayName)}
                          title=${localizeTerm(this, "merchelloFulfilment_testProviderTooltip", "Test this provider connection")}
                          @click=${() => this._openTestModal(provider)}
                        >
                          <uui-icon name="icon-lab"></uui-icon>
                          ${localizeTerm(this, "merchelloCommon_test", "Test")}
                        </uui-button>
                      `
                    : nothing}
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloFulfilment_configureNamedProvider", "Configure %0%", provider.displayName)}
                    title=${localizeTerm(this, "merchelloFulfilment_configureProviderTooltip", "Configure this provider")}
                    @click=${() => availableProvider && this._openConfigModal(availableProvider, provider)}
                  >
                    <uui-icon name="icon-settings"></uui-icon>
                    ${localizeTerm(this, "merchelloCommon_configure", "Configure")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    color="danger"
                    label=${localizeTerm(this, "merchelloFulfilment_removeNamedProvider", "Remove %0%", provider.displayName)}
                    title=${localizeTerm(this, "merchelloFulfilment_removeProviderTooltip", "Remove this provider")}
                    @click=${() => this._deleteProvider(provider)}
                  >
                    <uui-icon name="icon-trash"></uui-icon>
                  </uui-button>
                </div>
              `
            : nothing}
        </div>
        ${provider.description
          ? html`<p class="provider-description">${provider.description}</p>`
          : nothing}
        ${supportsWebhooks
          ? html`
              <div class="webhook-url-section">
                <span class="webhook-url-label">${localizeTerm(this, "merchelloFulfilment_webhookUrl", "Webhook URL")}</span>
                <div class="webhook-url-row">
                  <uui-input readonly .value=${webhookUrl} label=${localizeTerm(this, "merchelloFulfilment_webhookUrl", "Webhook URL")}></uui-input>
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloFulfilment_copyWebhookUrl", "Copy webhook URL")}
                    @click=${() => this._copyToClipboard(webhookUrl)}
                  >
                    ${localizeTerm(this, "merchelloCommon_copy", "Copy")}
                  </uui-button>
                </div>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderAvailableProvider(provider: FulfilmentProviderDto): unknown {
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
          ${canManage
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloFulfilment_installNamedProvider", "Install %0%", provider.displayName)}
                  @click=${() => this._openConfigModal(provider)}
                >
                  ${localizeTerm(this, "merchelloFulfilment_install", "Install")}
                </uui-button>
              `
            : nothing}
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
              <span>${localizeTerm(this, "merchelloFulfilment_loadingProviders", "Loading fulfilment providers...")}</span>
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

    return html`
      <umb-body-layout header-fit-height main-no-padding>
      <div class="content layout-container">
      <uui-box headline=${localizeTerm(this, "merchelloFulfilment_configuredProviders", "Configured Fulfilment Providers")}>
        <p class="section-description">
          ${localizeTerm(
            this,
            "merchelloFulfilment_configuredProvidersDescription",
            "These fulfilment providers are installed and configured. Toggle the switch to enable or disable a provider.",
          )}
        </p>
        <div class="providers-list">
          ${this._configuredProviders.length === 0
            ? html`<p class="no-items">${localizeTerm(this, "merchelloFulfilment_noConfiguredProviders", "No fulfilment providers configured yet.")}</p>`
            : this._configuredProviders.map((provider) =>
                this._renderConfiguredProvider(provider)
              )}
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloFulfilment_availableProviders", "Available Fulfilment Providers")}>
        <p class="section-description">
          ${localizeTerm(
            this,
            "merchelloFulfilment_availableProvidersDescription",
            'These fulfilment providers are available but not yet configured. Click "Install" to configure and add a provider.',
          )}
        </p>
        ${unconfiguredProviders.length === 0
          ? html`<p class="no-items">${localizeTerm(this, "merchelloFulfilment_allProvidersConfigured", "All available providers have been configured.")}</p>`
          : html`
              <div class="providers-list">
                ${unconfiguredProviders.map((provider) =>
                  this._renderAvailableProvider(provider)
                )}
              </div>
            `}
      </uui-box>

      <merchello-sync-logs-list></merchello-sync-logs-list>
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
      flex: 1;
    }

    .webhook-url-section {
      margin-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
      padding-top: var(--uui-size-space-3);
    }

    .webhook-url-label {
      display: block;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
      text-transform: uppercase;
      letter-spacing: 0.05em;
    }

    .webhook-url-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .webhook-url-row uui-input {
      flex: 1;
      width: 100%;
    }

  `,
  ];
}

export default MerchelloFulfilmentProvidersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-fulfilment-providers-list": MerchelloFulfilmentProvidersListElement;
  }
}
