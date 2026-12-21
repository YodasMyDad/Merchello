import { LitElement, html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { ReviewProviderDto } from "@reviews/types/review.types.js";
import { MERCHELLO_REVIEW_PROVIDER_CONFIG_MODAL } from "@reviews/modals/review-provider-config-modal.token.js";

@customElement("merchello-review-providers-list")
export class MerchelloReviewProvidersListElement extends UmbElementMixin(LitElement) {
  @state() private _providers: ReviewProviderDto[] = [];
  @state() private _isLoading = true;
  @state() private _busyAlias: string | null = null;
  @state() private _errorMessage: string | null = null;

  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    void this._loadProviders();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
  }

  private readonly _onStoreChanged = (): void => {
    void this._loadProviders();
  };

  private get _canManage(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);
  }

  private async _loadProviders(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;
    const { data, error } = await MerchelloApi.getReviewProviders();
    this._isLoading = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this._providers = data ?? [];
  }

  private async _activate(provider: ReviewProviderDto): Promise<void> {
    if (!this._canManage || this._busyAlias) return;
    this._busyAlias = provider.alias;
    const { error } = await MerchelloApi.activateReviewProvider(provider.alias);
    this._busyAlias = null;

    if (error) {
      this.#notificationContext?.peek("danger", { data: { message: error.message } });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        message: localizeTerm(
          this,
          "merchelloReviews_providerActivated",
          "%0% is now the active review provider.",
          provider.displayName,
        ),
      },
    });
    await this._loadProviders();
  }

  private async _configure(provider: ReviewProviderDto): Promise<void> {
    if (!this._canManage || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_REVIEW_PROVIDER_CONFIG_MODAL, {
      data: { provider },
    });
    try {
      const result = await modal.onSubmit();
      if (result?.saved) {
        await this._loadProviders();
      }
    } catch {
      // Cancelled
    }
  }

  private async _testConnection(provider: ReviewProviderDto): Promise<void> {
    if (!this._canManage || this._busyAlias) return;
    this._busyAlias = provider.alias;
    const { data, error } = await MerchelloApi.testReviewProvider(provider.alias);
    this._busyAlias = null;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { message: error?.message ?? localizeTerm(this, "merchelloReviews_testFailed", "Connection test failed.") },
      });
      return;
    }

    if (data.isSuccessful) {
      this.#notificationContext?.peek("positive", {
        data: {
          message: localizeTerm(
            this,
            "merchelloReviews_testSucceeded",
            "%0% connection verified successfully.",
            provider.displayName,
          ),
        },
      });
    } else {
      this.#notificationContext?.peek("danger", {
        data: {
          message: data.errorMessage ?? localizeTerm(this, "merchelloReviews_testFailed", "Connection test failed."),
        },
      });
    }
  }

  override render(): unknown {
    return html`
      <div class="providers-wrap">
        ${this._errorMessage
          ? html`<div class="error-banner">${this._errorMessage}</div>`
          : this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : html`
                <div class="providers-grid">
                  ${this._providers.map(
                    (provider) => html`
                      <uui-box>
                        <div class="provider-card">
                          <div class="provider-header">
                            <div class="provider-title">
                              <umb-icon name=${provider.icon || "icon-rate"}></umb-icon>
                              <h3>${provider.displayName}</h3>
                            </div>
                            ${provider.isActive
                              ? html`<span class="active-badge">${localizeTerm(this, "merchelloReviews_active", "Active")}</span>`
                              : nothing}
                          </div>

                          ${provider.description ? html`<p class="description">${provider.description}</p>` : nothing}

                          <div class="capabilities">
                            ${provider.supportsNativeReviews
                              ? html`<span class="cap-chip">${localizeTerm(this, "merchelloReviews_capNative", "Built-In")}</span>`
                              : nothing}
                            ${provider.supportsPhotoUploads
                              ? html`<span class="cap-chip">${localizeTerm(this, "merchelloReviews_capPhotos", "Photo Uploads")}</span>`
                              : nothing}
                            ${provider.supportsInvitations
                              ? html`<span class="cap-chip">${localizeTerm(this, "merchelloReviews_capInvitations", "Post-Purchase Invitations")}</span>`
                              : nothing}
                          </div>

                          <div class="card-actions">
                            ${!provider.isActive && this._canManage
                              ? html`
                                  <uui-button
                                    look="primary"
                                    color="positive"
                                    label=${localizeTerm(this, "merchelloReviews_activate", "Activate")}
                                    ?disabled=${this._busyAlias !== null}
                                    @click=${() => this._activate(provider)}>
                                    ${localizeTerm(this, "merchelloReviews_activate", "Activate")}
                                  </uui-button>
                                `
                              : nothing}
                            ${!provider.supportsNativeReviews && this._canManage
                              ? html`
                                  <uui-button
                                    look="outline"
                                    label=${localizeTerm(this, "merchelloReviews_configure", "Configure")}
                                    ?disabled=${this._busyAlias !== null}
                                    @click=${() => this._configure(provider)}>
                                    ${localizeTerm(this, "merchelloReviews_configure", "Configure")}
                                  </uui-button>
                                `
                              : nothing}
                            ${this._canManage
                              ? html`
                                  <uui-button
                                    look="secondary"
                                    label=${localizeTerm(this, "merchelloReviews_testConnection", "Test Connection")}
                                    ?disabled=${this._busyAlias !== null}
                                    @click=${() => this._testConnection(provider)}>
                                    ${localizeTerm(this, "merchelloReviews_testConnection", "Test Connection")}
                                  </uui-button>
                                `
                              : nothing}
                          </div>
                        </div>
                      </uui-box>
                    `,
                  )}
                </div>
              `}
      </div>
    `;
  }

  static override readonly styles = css`
    .providers-wrap {
      padding: var(--uui-size-layout-1);
    }

    .providers-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .provider-card {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .provider-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
    }

    .provider-title {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .provider-title h3 {
      margin: 0;
      font-size: 1rem;
    }

    .active-badge {
      padding: 2px 10px;
      border-radius: 999px;
      font-size: 0.78rem;
      font-weight: 600;
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast);
    }

    .description {
      margin: 0;
      font-size: 0.88rem;
      color: var(--uui-color-text-alt);
    }

    .capabilities {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .cap-chip {
      font-size: 0.76rem;
      padding: 2px 8px;
      border-radius: 4px;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
    }

    .card-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-2);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-banner {
      padding: var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-danger) 12%, transparent);
      color: var(--uui-color-danger);
      border-radius: var(--uui-border-radius);
    }
  `;
}

export default MerchelloReviewProvidersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-review-providers-list": MerchelloReviewProvidersListElement;
  }
}
