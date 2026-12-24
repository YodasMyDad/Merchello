import { LitElement, html, css, nothing, unsafeHTML } from "@umbraco-cms/backoffice/external/lit";
import { sanitizeSvg } from "@shared/utils/sanitize-svg.js";
import { customElement, state, query } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { PaymentProviderDto, PaymentProviderSettingDto } from '@payment-providers/types/payment-providers.types.js';
import { MERCHELLO_PAYMENT_PROVIDER_CONFIG_MODAL } from "@payment-providers/modals/payment-provider-config-modal.token.js";
import { MERCHELLO_PAYMENT_METHODS_CONFIG_MODAL } from "@payment-providers/modals/payment-methods-config-modal.token.js";
import { MERCHELLO_SETUP_INSTRUCTIONS_MODAL } from "@payment-providers/modals/setup-instructions-modal.token.js";
import { MERCHELLO_TEST_PAYMENT_PROVIDER_MODAL } from "@payment-providers/modals/test-provider-modal.token.js";
import type { MerchelloCheckoutPaymentPreviewElement } from "@payment-providers/components/checkout-payment-preview.element.js";
import "@payment-providers/components/checkout-payment-preview.element.js";
import { getProviderIconSvg } from "@payment-providers/utils/brand-icons.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-payment-providers-list")
export class MerchelloPaymentProvidersListElement extends UmbElementMixin(LitElement) {
  @state() private _availableProviders: PaymentProviderDto[] = [];
  @state() private _configuredProviders: PaymentProviderSettingDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  @query("merchello-checkout-payment-preview")
  private _previewElement?: MerchelloCheckoutPaymentPreviewElement;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #onStoreChanged = (): void => {
    if (this.#isConnected) void this._loadProviders();
  };
  #isReorderInFlight = false;
  #pendingReorderIds: string[] | null = null;
  #reorderDebounceHandle?: number;

  // Sorter for configured payment providers
  #providerSorter = new UmbSorterController<PaymentProviderSettingDto>(this, {
    getUniqueOfElement: (element) => element.getAttribute("data-provider-id") ?? "",
    getUniqueOfModel: (model) => model.id,
    identifier: "Merchello.PaymentProviders.Sorter",
    itemSelector: ".provider-card.configured",
    containerSelector: ".providers-list.configured",
    onChange: ({ model }) => {
      if (!this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage)) return;
      this._configuredProviders = model;
      this._queueProviderReorder(model.map((p) => p.id));
    },
  });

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
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
      this.#reorderDebounceHandle = undefined;
    }
  }

  private async _loadProviders(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const [availableResult, configuredResult] = await Promise.all([
        MerchelloApi.getAvailablePaymentProviders(),
        MerchelloApi.getPaymentProviders(),
      ]);

      // Prevent state updates if component was disconnected during async operation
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
      this.#providerSorter.setModel(this._configuredProviders);
    } catch (err) {
      // Prevent state updates if component was disconnected during async operation
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloProviders_failedToLoadProviders", "Failed to load providers");
    }

    this._isLoading = false;

    // Refresh the checkout preview after providers are loaded/reloaded
    await this._previewElement?.loadPreview();
  }

  private _queueProviderReorder(orderedIds: string[]): void {
    this.#pendingReorderIds = [...new Set(orderedIds)];

    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
    }

    this.#reorderDebounceHandle = window.setTimeout(() => {
      this.#reorderDebounceHandle = undefined;
      void this._flushProviderReorderQueue();
    }, 200);
  }

  private async _flushProviderReorderQueue(): Promise<void> {
    if (this.#isReorderInFlight) return;

    this.#isReorderInFlight = true;
    try {
      while (this.#pendingReorderIds && this.#isConnected) {
        const orderedIds = this.#pendingReorderIds;
        this.#pendingReorderIds = null;

        const { error } = await MerchelloApi.reorderPaymentProviders(orderedIds);

        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloPayments_reorderFailed", "Reorder failed"),
              message: error.message,
            },
          });
          // Reload to restore persisted order and stop processing queued updates.
          this.#pendingReorderIds = null;
          await this._loadProviders();
          break;
        }

        // The first change in a store gives it rows of its own, with new ids. Loading also refreshes the preview.
        if (!this.#pendingReorderIds && this._configuredProviders.some((p) => p.inheritsGlobal)) {
          await this._loadProviders();
          continue;
        }

        // Refresh checkout preview to reflect new order.
        await this._previewElement?.loadPreview();
      }
    } finally {
      this.#isReorderInFlight = false;
    }
  }

  private _getUnconfiguredProviders(): PaymentProviderDto[] {
    const configuredAliases = new Set(this._configuredProviders.map((p) => p.providerAlias));
    return this._availableProviders.filter((p) => !configuredAliases.has(p.alias));
  }

  private async _openConfigModal(provider: PaymentProviderDto, setting?: PaymentProviderSettingDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PAYMENT_PROVIDER_CONFIG_MODAL, {
      data: { provider, setting },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved) {
      await this._loadProviders();
    }
  }

  private async _openMethodsModal(setting: PaymentProviderSettingDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PAYMENT_METHODS_CONFIG_MODAL, {
      data: { setting },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isChanged) {
      // Refresh the checkout preview when methods are changed
      await this._previewElement?.loadPreview();
    }
  }

  private async _toggleProvider(setting: PaymentProviderSettingDto): Promise<void> {
    const { error } = await MerchelloApi.togglePaymentProvider(setting.id, !setting.isEnabled);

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
        message: setting.isEnabled
          ? localizeTerm(
              this,
              "merchelloPayments_providerHiddenFromCheckout",
              "%0% hidden from checkout",
              setting.displayName,
            )
          : localizeTerm(
              this,
              "merchelloPayments_providerShownInCheckout",
              "%0% now showing in checkout",
              setting.displayName,
            ),
      },
    });

    await this._loadProviders();
  }

  private async _deleteProvider(setting: PaymentProviderSettingDto): Promise<void> {
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloPayments_removeProviderHeadline",
          "Remove Payment Provider",
        ),
        content: localizeTerm(
          this,
          "merchelloPayments_removeProviderConfirm",
          "Remove %0% from payment providers. This action cannot be undone.",
          setting.displayName,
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

    const { error } = await MerchelloApi.deletePaymentProvider(setting.id);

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
        message: localizeTerm(
          this,
          "merchelloPayments_providerRemoved",
          "%0% removed",
          setting.displayName,
        ),
      },
    });

    await this._loadProviders();
  }

  private _openSetupInstructions(provider: PaymentProviderDto): void {
    if (!this.#modalManager || !provider.setupInstructions) return;

    this.#modalManager.open(this, MERCHELLO_SETUP_INSTRUCTIONS_MODAL, {
      data: {
        providerName: provider.displayName,
        instructions: provider.setupInstructions,
      },
    });
  }

  private _openTestModal(setting: PaymentProviderSettingDto): void {
    if (!this.#modalManager) return;

    this.#modalManager.open(this, MERCHELLO_TEST_PAYMENT_PROVIDER_MODAL, {
      data: { setting },
    });
  }

  private _renderProviderIcon(alias: string, iconHtml?: string, fallbackIcon?: string): unknown {
    // Prefer provider-defined iconHtml, fall back to hardcoded brand icons
    const svg = iconHtml ?? getProviderIconSvg(alias);
    if (svg) {
      return html`<span class="provider-icon-svg">${unsafeHTML(sanitizeSvg(svg))}</span>`;
    }
    return html`<uui-icon name="${fallbackIcon ?? 'icon-credit-card'}"></uui-icon>`;
  }

  private _renderConfiguredProvider(setting: PaymentProviderSettingDto): unknown {
    const provider = setting.provider;
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card configured ${setting.isEnabled ? "enabled" : "disabled"}" data-provider-id=${setting.id}>
        <div class="provider-header">
          <div class="provider-left">
            ${canManage
              ? html`
                  <div class="provider-drag-handle">
                    <uui-icon name="icon-navigation"></uui-icon>
                  </div>
                `
              : nothing}
            <div class="provider-info">
              ${this._renderProviderIcon(setting.providerAlias, provider?.iconHtml, provider?.icon)}
              <div class="provider-details">
                <span class="provider-name">${setting.displayName}</span>
                <span class="provider-alias">${setting.providerAlias}</span>
              </div>
            </div>
          </div>
          <div class="provider-actions">
            ${canManage
              ? html`
                  <uui-toggle
                    .checked=${setting.isEnabled}
                    @change=${() => this._toggleProvider(setting)}
                    label=${setting.isEnabled
                      ? localizeTerm(this, "merchelloPayments_inCheckout", "In Checkout")
                      : localizeTerm(this, "merchelloPayments_hidden", "Hidden")}
                  ></uui-toggle>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloPayments_methods", "Methods")}
                    title=${localizeTerm(
                      this,
                      "merchelloPayments_configurePaymentMethods",
                      "Configure payment methods",
                    )}
                    @click=${() => this._openMethodsModal(setting)}
                  >
                    <uui-icon name="icon-list"></uui-icon>
                    ${localizeTerm(this, "merchelloPayments_methods", "Methods")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    ?disabled=${!setting.isTestMode}
                    label=${localizeTerm(this, "merchelloCommon_test", "Test")}
                    title=${setting.isTestMode
                      ? localizeTerm(
                          this,
                          "merchelloPayments_testProviderConfigTitle",
                          "Test this provider configuration",
                        )
                      : localizeTerm(
                          this,
                          "merchelloPayments_testDisabledLiveMode",
                          "Switch provider to Test mode to run test actions",
                        )}
                    @click=${() => setting.isTestMode && this._openTestModal(setting)}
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
                      setting.displayName,
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloProviders_configureThisProvider",
                      "Configure this provider",
                    )}
                    @click=${() => provider && this._openConfigModal(provider, setting)}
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
                    label=${localizeTerm(
                      this,
                      "merchelloProviders_setupInstructions",
                      "Setup Instructions",
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloProviders_setupInstructions",
                      "Setup Instructions",
                    )}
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
                    label=${localizeTerm(
                      this,
                      "merchelloPayments_removeNamed",
                      "Remove %0%",
                      setting.displayName,
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloPayments_removeThisProvider",
                      "Remove this provider",
                    )}
                    @click=${() => this._deleteProvider(setting)}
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

  private _renderAvailableProvider(provider: PaymentProviderDto): unknown {
    const canManage = this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);

    return html`
      <div class="provider-card available">
        <div class="provider-header">
          <div class="provider-info">
            ${this._renderProviderIcon(provider.alias, provider.iconHtml, provider.icon)}
            <div class="provider-details">
              <span class="provider-name">${provider.displayName}</span>
              <span class="provider-alias">${provider.alias}</span>
            </div>
          </div>
          <div class="provider-actions">
            ${provider.setupInstructions
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(
                      this,
                      "merchelloProviders_setupInstructions",
                      "Setup Instructions",
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloProviders_setupInstructions",
                      "Setup Instructions",
                    )}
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
                    label=${localizeTerm(
                      this,
                      "merchelloPayments_installNamed",
                      "Install %0%",
                      provider.displayName,
                    )}
                    @click=${() => this._openConfigModal(provider)}
                  >
                    ${localizeTerm(this, "merchelloPayments_install", "Install")}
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
    const isReady = !this._isLoading && !this._errorMessage;
    const unconfiguredProviders = this._getUnconfiguredProviders();

    return html`
      <umb-body-layout header-fit-height main-no-padding>
      <div class="content layout-container">
        ${this._isLoading
          ? html`<div class="loading">
              <uui-loader></uui-loader>
              <span>${localizeTerm(this, "merchelloPayments_loadingProviders", "Loading payment providers...")}</span>
            </div>`
          : this._errorMessage
            ? html`<uui-box>
                <div class="error">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${this._loadProviders}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              </uui-box>`
            : nothing}

        ${isReady
          ? html`<merchello-checkout-payment-preview></merchello-checkout-payment-preview>`
          : nothing}

        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloPayments_configuredProviders",
            "Configured Payment Providers",
          )}
          ?hidden=${!isReady}
        >
          <p class="section-description">
            ${localizeTerm(
              this,
              "merchelloPayments_configuredProvidersDescription",
              "These payment providers are installed and configured. Toggle the switch to show or hide a provider from checkout. Drag to reorder how providers appear.",
            )}
          </p>
          <!-- Always render container for sorter -->
          <div class="providers-list configured">
            ${isReady
              ? this._configuredProviders.length === 0
                ? html`<p class="no-items">
                    ${localizeTerm(
                      this,
                      "merchelloPayments_noConfiguredProviders",
                      "No payment providers configured yet.",
                    )}
                  </p>`
                : this._configuredProviders.map((setting) =>
                    this._renderConfiguredProvider(setting))
              : nothing}
          </div>
        </uui-box>

        ${isReady
          ? html`<uui-box
              headline=${localizeTerm(
                this,
                "merchelloPayments_availableProviders",
                "Available Payment Providers",
              )}
            >
              <p class="section-description">
                ${localizeTerm(
                  this,
                  "merchelloPayments_availableProvidersDescription",
                  'These payment providers are available but not yet configured. Click "Install" to configure and add a provider.',
                )}
              </p>
              ${unconfiguredProviders.length === 0
                ? html`<p class="no-items">
                    ${localizeTerm(
                      this,
                      "merchelloPayments_allProvidersConfigured",
                      "All available providers have been configured.",
                    )}
                  </p>`
                : html`
                    <div class="providers-list">
                      ${unconfiguredProviders.map((provider) =>
                        this._renderAvailableProvider(provider)
                      )}
                    </div>
                  `}
            </uui-box>`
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

    .provider-drag-handle {
      cursor: grab;
      color: var(--uui-color-text-alt);
      display: flex;
      align-items: center;
      padding-inline-end: var(--uui-size-space-2);
    }

    .provider-drag-handle:active {
      cursor: grabbing;
    }

    .provider-card.--umb-sorter-placeholder {
      visibility: hidden;
      position: relative;
    }

    .provider-card.--umb-sorter-placeholder::after {
      content: "";
      position: absolute;
      inset: 0;
      border: 2px dashed var(--uui-color-divider-emphasis);
      border-radius: var(--uui-border-radius);
      visibility: visible;
      background: var(--uui-color-surface-alt);
    }

    .provider-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .provider-left {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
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

    .provider-alias {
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

export default MerchelloPaymentProvidersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-providers-list": MerchelloPaymentProvidersListElement;
  }
}

