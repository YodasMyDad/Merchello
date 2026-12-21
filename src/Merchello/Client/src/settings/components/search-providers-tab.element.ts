import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { SearchIndexStatsDto, SearchProviderInfoDto } from "@subscriptions/types/subscription.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import { isMaskedProviderSecret } from "@shared/utils/provider-secret.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-search-providers-tab")
export class MerchelloSearchProvidersTabElement extends UmbElementMixin(LitElement) {
  @state() private _providers: SearchProviderInfoDto[] = [];
  @state() private _stats: SearchIndexStatsDto | null = null;
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _statsError: string | null = null;
  @state() private _isBusy = false;
  @state() private _isRebuilding = false;
  @state() private _draftConfigs: Record<string, Record<string, string>> = {};
  @state() private _savedSecretKeys: Record<string, Set<string>> = {};

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);
  #loadRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  #onStoreChanged = (): void => {
    void this._loadAll();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:store-changed", this.#onStoreChanged);
    void this._loadAll();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this.#onStoreChanged);
  }

  private get _hasGlobalSearchAccess(): boolean {
    const isMultiStore =
      this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    return !isMultiStore || this.#storeController.stores.some((store) => store.isDefault);
  }

  private get _canManageProviders(): boolean {
    return (
      this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage) &&
      this._hasGlobalSearchAccess
    );
  }

  private async _loadAll(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._loadError = null;
    this._statsError = null;

    const [providersRes, statsRes] = await Promise.all([
      MerchelloApi.getSearchProviders(),
      MerchelloApi.getSearchIndexStats(),
    ]);
    if (!this.isConnected || requestId !== this.#loadRequestId) return;
    this._isLoading = false;

    if (providersRes.error) {
      this._loadError = providersRes.error.message;
      this._providers = [];
      this._stats = null;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_failedToLoadSearchProviders",
            "Failed to load search providers",
          ),
          message: providersRes.error.message,
        },
      });
      return;
    }

    const providers = providersRes.data ?? [];
    this._providers = providers;
    if (statsRes.error) {
      this._stats = null;
      this._statsError = statsRes.error.message;
    } else {
      this._stats = statsRes.data ?? null;
    }

    const drafts: Record<string, Record<string, string>> = {};
    const savedSecrets: Record<string, Set<string>> = {};
    for (const p of providers) {
      const cfg: Record<string, string> = {};
      const secretKeys = new Set<string>();
      for (const field of p.configurationFields ?? []) {
        const rawValue = p.configuration?.[field.key];
        if (field.isSensitive && isMaskedProviderSecret(rawValue)) {
          secretKeys.add(field.key);
          cfg[field.key] = "";
        } else {
          cfg[field.key] = rawValue ?? field.defaultValue ?? "";
        }
      }
      drafts[p.key] = cfg;
      savedSecrets[p.key] = secretKeys;
    }
    this._draftConfigs = drafts;
    this._savedSecretKeys = savedSecrets;
  }

  private async _activateProvider(provider: SearchProviderInfoDto): Promise<void> {
    if (!this._canManageProviders || this._isBusy) return;
    this._isBusy = true;
    const { error } = await MerchelloApi.activateSearchProvider(provider.key);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_activationFailedHeadline",
            "Activation failed",
          ),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_searchProviderActivatedHeadline",
          "Search provider activated",
        ),
        message: localizeTerm(
          this,
          "merchelloSettings_searchProviderActivatedMessage",
          "%0% is now active.",
          provider.displayName,
        ),
      },
    });
    await this._loadAll();
  }

  private async _saveProviderSettings(provider: SearchProviderInfoDto): Promise<void> {
    if (!this._canManageProviders || this._isBusy) return;
    this._isBusy = true;
    const config = this._draftConfigs[provider.key] ?? {};
    const { error } = await MerchelloApi.saveSearchProviderSettings(provider.key, config);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_saveFailedHeadline", "Save failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_settingsSavedHeadline", "Settings saved"),
        message: localizeTerm(
          this,
          "merchelloSettings_searchProviderConfigSaved",
          "Saved configuration for %0%.",
          provider.displayName,
        ),
      },
    });
    await this._loadAll();
  }

  private async _rebuildIndex(): Promise<void> {
    if (!this._canManageProviders || this._isRebuilding) return;
    this._isRebuilding = true;
    const { data, error } = await MerchelloApi.rebuildSearchIndex();
    if (!this.isConnected) return;
    this._isRebuilding = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_indexRebuildFailedHeadline",
            "Index rebuild failed",
          ),
          message: error.message,
        },
      });
      return;
    }

    if (data) {
      this._stats = data;
    }
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_indexRebuiltHeadline",
          "Search index rebuilt",
        ),
        message: localizeTerm(
          this,
          "merchelloSettings_indexRebuiltMessage",
          "Indexed %0% product document(s).",
          data?.indexedDocumentCount ?? 0,
        ),
      },
    });
  }

  private _updateField(providerKey: string, fieldKey: string, value: string): void {
    this._draftConfigs = {
      ...this._draftConfigs,
      [providerKey]: {
        ...(this._draftConfigs[providerKey] ?? {}),
        [fieldKey]: value,
      },
    };
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="layout-container">
            <div class="loading"><uui-loader></uui-loader></div>
          </div>
        </umb-body-layout>
      `;
    }

    if (this._loadError) {
      const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="layout-container">
            <uui-box>
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._loadError}</span>
                <uui-button
                  look="secondary"
                  compact
                  label=${retryLabel}
                  @click=${() => void this._loadAll()}
                >
                  ${retryLabel}
                </uui-button>
              </div>
            </uui-box>
          </div>
        </umb-body-layout>
      `;
    }

    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const hasGlobalAccess = this._hasGlobalSearchAccess;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="layout-container stack">
          ${isMultiStore
            ? html`
                <div class="scope-notice" role="status">
                  <uui-icon name="icon-info"></uui-icon>
                  <span>
                    <strong>${localizeTerm(
                      this,
                      "merchelloSettings_systemWideSettingLabel",
                      "System-wide setting:",
                    )}</strong>
                    ${localizeTerm(
                      this,
                      "merchelloSettings_searchSystemWideNotice",
                      "The active search provider and product index are shared across all stores. Storefront search queries automatically filter results to each store's assigned catalogue.",
                    )}
                    ${!hasGlobalAccess
                      ? html`
                          ${" "}
                          ${localizeTerm(
                            this,
                            "merchelloSettings_searchGlobalAccessRequired",
                            "Modifying global search providers requires Default Store access.",
                          )}
                        `
                      : nothing}
                  </span>
                </div>
              `
            : nothing}
          <uui-box
            headline=${localizeTerm(
              this,
              "merchelloSettings_searchIndexStatusHeadline",
              "Search Index Status",
            )}>
            ${this._statsError
              ? html`
                  <div class="error-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${this._statsError}</span>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                      @click=${() => void this._loadAll()}
                    >
                      ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    </uui-button>
                  </div>
                `
              : html`
                  <div class="stats-row">
                    <div class="stat">
                      <span class="stat-label">
                        ${localizeTerm(this, "merchelloSettings_activeProviderLabel", "Active Provider")}
                      </span>
                      <strong>${this._stats?.providerKey || "—"}</strong>
                    </div>
                    <div class="stat">
                      <span class="stat-label">
                        ${localizeTerm(
                          this,
                          "merchelloSettings_indexedDocumentsLabel",
                          "Indexed Documents",
                        )}
                      </span>
                      <strong>${this._stats?.indexedDocumentCount ?? 0}</strong>
                    </div>
                    <div class="stat">
                      <span class="stat-label">
                        ${localizeTerm(this, "merchelloSettings_lastRebuiltLabel", "Last Rebuilt")}
                      </span>
                      <strong>
                        ${this._stats?.lastRebuiltUtc
                          ? formatDateTime(this._stats.lastRebuiltUtc)
                          : localizeTerm(this, "merchelloCommon_never", "Never")}
                      </strong>
                    </div>
                    <div class="stat">
                      <span class="stat-label">
                        ${localizeTerm(this, "merchelloSettings_healthLabel", "Health")}
                      </span>
                      ${this._stats
                        ? html`
                            <uui-tag color=${this._stats.isHealthy ? "positive" : "danger"} look="secondary">
                              ${this._stats.isHealthy
                                ? localizeTerm(this, "merchelloStatus_healthy", "Healthy")
                                : localizeTerm(this, "merchelloSettings_healthDegraded", "Degraded")}
                            </uui-tag>
                          `
                        : html`
                            <uui-tag color="default" look="secondary">
                              ${localizeTerm(this, "merchelloCommon_unknown", "Unknown")}
                            </uui-tag>
                          `}
                    </div>
                  </div>
                `}
          ${this._stats?.statusMessage ? html`<p class="hint">${this._stats.statusMessage}</p>` : nothing}
          ${this._canManageProviders
            ? html`
                <div class="actions">
                  <uui-button
                    look="primary"
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_rebuildSearchIndex",
                      "Rebuild Search Index",
                    )}
                    ?disabled=${this._isRebuilding}
                    @click=${() => void this._rebuildIndex()}
                  >
                    ${this._isRebuilding
                      ? localizeTerm(
                          this,
                          "merchelloSettings_rebuildingSearchIndex",
                          "Rebuilding...",
                        )
                      : localizeTerm(
                          this,
                          "merchelloSettings_rebuildSearchIndex",
                          "Rebuild Search Index",
                        )}
                  </uui-button>
                </div>
              `
            : nothing}
        </uui-box>

        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_discoveredSearchProvidersHeadline",
            "Discovered Search Providers",
          )}>
          <p class="hint">
            ${localizeTerm(
              this,
              "merchelloSettings_discoveredSearchProvidersHintPrefix",
              "Select the active storefront catalogue search backend. Third-party providers (Algolia, Elasticsearch, Meilisearch, Azure AI Search) register automatically via",
            )}
            <code>ISearchProvider</code>.
          </p>

          <div class="providers-list">
            ${this._providers.map(
              (provider) => html`
                <div class="provider-card ${provider.isActive ? "active" : ""}">
                  <div class="provider-header">
                    <div>
                      <strong>${provider.displayName}</strong> <code>${provider.key}</code>
                      ${provider.isActive
                        ? html`<uui-tag color="positive" look="primary">${localizeTerm(
                            this,
                            "merchelloCommon_active",
                            "Active",
                          )}</uui-tag>`
                        : nothing}
                      <p class="desc">${provider.description}</p>
                      <div class="caps">
                        ${provider.supportsFacets
                          ? html`<uui-tag look="secondary">${localizeTerm(
                              this,
                              "merchelloSettings_capFacets",
                              "Facets",
                            )}</uui-tag>`
                          : nothing}
                        ${provider.supportsSuggestions
                          ? html`<uui-tag look="secondary">${localizeTerm(
                              this,
                              "merchelloSettings_capAutocomplete",
                              "Autocomplete",
                            )}</uui-tag>`
                          : nothing}
                        ${provider.supportsIncrementalIndexing
                          ? html`<uui-tag look="secondary">${localizeTerm(
                              this,
                              "merchelloSettings_capIncrementalSync",
                              "Incremental Sync",
                            )}</uui-tag>`
                          : nothing}
                      </div>
                    </div>
                    ${this._canManageProviders && !provider.isActive
                      ? html`
                          <uui-button
                            look="primary"
                            color="positive"
                            label=${localizeTerm(
                              this,
                              "merchelloSettings_activateNamedProvider",
                              "Activate %0%",
                              provider.displayName,
                            )}
                            ?disabled=${this._isBusy}
                            @click=${() => void this._activateProvider(provider)}
                          >
                            ${localizeTerm(this, "merchelloCommon_activate", "Activate")}
                          </uui-button>
                        `
                      : nothing}
                  </div>

                  ${provider.configurationFields && provider.configurationFields.length > 0
                    ? html`
                        <div class="config-fields">
                          ${provider.configurationFields.map((field) => {
                            const hasSavedSecret =
                              Boolean(field.isSensitive) &&
                              Boolean(this._savedSecretKeys[provider.key]?.has(field.key));
                            const placeholder = hasSavedSecret
                              ? localizeTerm(
                                  this,
                                  "merchelloProviders_leaveBlankKeepSecret",
                                  "Leave blank to keep existing secret",
                                )
                              : "";
                            return html`
                              <uui-form-layout-item>
                                <uui-label slot="label" ?required=${field.isRequired && !hasSavedSecret}>${field.label}</uui-label>
                                <uui-input
                                  label=${field.label}
                                  type=${field.isSensitive ? "password" : "text"}
                                  placeholder=${placeholder}
                                  .value=${this._draftConfigs[provider.key]?.[field.key] ?? ""}
                                  ?disabled=${!this._canManageProviders}
                                  @input=${(e: Event) =>
                                    this._updateField(provider.key, field.key, (e.target as HTMLInputElement).value)}
                                ></uui-input>
                                ${field.description ? html`<div slot="description">${field.description}</div>` : nothing}
                              </uui-form-layout-item>
                            `;
                          })}
                          ${this._canManageProviders
                            ? html`
                                <div class="actions">
                                  <uui-button
                                    look="secondary"
                                    label=${localizeTerm(
                                      this,
                                      "merchelloSettings_saveNamedProviderSettings",
                                      "Save %0% settings",
                                      provider.displayName,
                                    )}
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._saveProviderSettings(provider)}
                                  >
                                    ${localizeTerm(
                                      this,
                                      "merchelloSettings_saveProviderSettings",
                                      "Save Provider Settings",
                                    )}
                                  </uui-button>
                                </div>
                              `
                            : nothing}
                        </div>
                      `
                    : nothing}
                </div>
              `,
            )}
          </div>
        </uui-box>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    css`
    :host { display: block; height: 100%; }
    .stack { display: flex; flex-direction: column; gap: var(--uui-size-space-5); }
    .error-banner { display: flex; align-items: center; flex-wrap: wrap; gap: var(--uui-size-space-3, 12px); padding: var(--uui-size-space-3, 12px) var(--uui-size-space-4, 16px); border-radius: var(--uui-border-radius, 4px); background: var(--uui-color-danger-standalone); color: var(--uui-color-danger-contrast); font-size: var(--uui-type-small-size, 0.875rem); }
    .error-banner span { flex: 1 1 200px; }
    .scope-notice { display: flex; align-items: center; gap: var(--uui-size-space-3, 10px); padding: var(--uui-size-space-3, 12px) var(--uui-size-space-4, 16px); border-radius: var(--uui-border-radius, 4px); border: 1px solid var(--uui-color-border, #e5e5e8); background: var(--uui-color-surface-alt, #fafafb); color: var(--uui-color-text, #1b264f); font-size: var(--uui-type-small-size, 0.875rem); line-height: 1.45; }
    .scope-notice uui-icon { flex-shrink: 0; color: var(--uui-color-interactive, #3544b1); }
    .loading { display: flex; justify-content: center; padding: var(--uui-size-space-6); }
    .stats-row { display: grid; grid-template-columns: repeat(auto-fit, minmax(160px, 1fr)); gap: var(--uui-size-space-4); }
    .stat { display: flex; flex-direction: column; align-items: flex-start; gap: 4px; }
    .stat-label { font-size: var(--uui-type-small-size); color: var(--uui-color-text-alt); }
    .hint { color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); margin: var(--uui-size-space-2) 0; }
    .actions { margin-top: var(--uui-size-space-4); }
    .providers-list { display: flex; flex-direction: column; gap: var(--uui-size-space-4); margin-top: var(--uui-size-space-3); }
    .provider-card { border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); padding: var(--uui-size-space-4); }
    .provider-card.active { border-color: var(--uui-color-positive); background: var(--uui-color-surface-alt); }
    .provider-header { display: flex; justify-content: space-between; align-items: flex-start; gap: var(--uui-size-space-4); flex-wrap: wrap; }
    .desc { margin: 6px 0; color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); }
    .caps { display: flex; gap: 6px; flex-wrap: wrap; }
    .config-fields { margin-top: var(--uui-size-space-4); padding-top: var(--uui-size-space-3); border-top: 1px solid var(--uui-color-border); }
  `,
  ];
}

export default MerchelloSearchProvidersTabElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-search-providers-tab": MerchelloSearchProvidersTabElement;
  }
}
