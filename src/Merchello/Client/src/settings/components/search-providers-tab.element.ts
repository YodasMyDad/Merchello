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

@customElement("merchello-search-providers-tab")
export class MerchelloSearchProvidersTabElement extends UmbElementMixin(LitElement) {
  @state() private _providers: SearchProviderInfoDto[] = [];
  @state() private _stats: SearchIndexStatsDto | null = null;
  @state() private _isLoading = true;
  @state() private _isBusy = false;
  @state() private _isRebuilding = false;
  @state() private _draftConfigs: Record<string, Record<string, string>> = {};

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);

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

  private get _canManageProviders(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);
  }

  private async _loadAll(): Promise<void> {
    this._isLoading = true;
    const [providersRes, statsRes] = await Promise.all([
      MerchelloApi.getSearchProviders(),
      MerchelloApi.getSearchIndexStats(),
    ]);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (providersRes.error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to load search providers", message: providersRes.error.message },
      });
      return;
    }

    const providers = providersRes.data ?? [];
    this._providers = providers;
    this._stats = statsRes.data ?? null;

    const drafts: Record<string, Record<string, string>> = {};
    for (const p of providers) {
      const cfg: Record<string, string> = {};
      for (const field of p.configurationFields ?? []) {
        cfg[field.key] = p.configuration?.[field.key] ?? field.defaultValue ?? "";
      }
      drafts[p.key] = cfg;
    }
    this._draftConfigs = drafts;
  }

  private async _activateProvider(provider: SearchProviderInfoDto): Promise<void> {
    if (!this._canManageProviders || this._isBusy) return;
    this._isBusy = true;
    const { error } = await MerchelloApi.activateSearchProvider(provider.key);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Activation failed", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Search provider activated", message: `${provider.displayName} is now active.` },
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
        data: { headline: "Save failed", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Settings saved", message: `Saved configuration for ${provider.displayName}.` },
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
        data: { headline: "Index rebuild failed", message: error.message },
      });
      return;
    }

    if (data) {
      this._stats = data;
    }
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Search index rebuilt",
        message: `Indexed ${data?.indexedDocumentCount ?? 0} product document(s).`,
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
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;

    return html`
      <div class="stack">
        ${isMultiStore
          ? html`
              <div class="scope-notice" role="status">
                <uui-icon name="icon-info"></uui-icon>
                <span>
                  <strong>System-wide setting:</strong> The active search provider and product index are shared across all stores.
                  Storefront search queries automatically filter results to each store's assigned catalog.
                </span>
              </div>
            `
          : nothing}
        <uui-box headline="Search Index Status">
          <div class="stats-row">
            <div class="stat">
              <span class="stat-label">Active Provider</span>
              <strong>${this._stats?.providerKey || "database"}</strong>
            </div>
            <div class="stat">
              <span class="stat-label">Indexed Documents</span>
              <strong>${this._stats?.indexedDocumentCount ?? 0}</strong>
            </div>
            <div class="stat">
              <span class="stat-label">Last Rebuilt</span>
              <strong>${this._stats?.lastRebuiltUtc ? formatDateTime(this._stats.lastRebuiltUtc) : "Never"}</strong>
            </div>
            <div class="stat">
              <span class="stat-label">Health</span>
              <uui-tag color=${this._stats?.isHealthy !== false ? "positive" : "danger"} look="secondary">
                ${this._stats?.isHealthy !== false ? "Healthy" : "Degraded"}
              </uui-tag>
            </div>
          </div>
          ${this._stats?.statusMessage ? html`<p class="hint">${this._stats.statusMessage}</p>` : nothing}
          ${this._canManageProviders
            ? html`
                <div class="actions">
                  <uui-button
                    look="primary"
                    label="Rebuild Search Index"
                    ?disabled=${this._isRebuilding}
                    @click=${() => void this._rebuildIndex()}
                  >
                    ${this._isRebuilding ? "Rebuilding..." : "Rebuild Search Index"}
                  </uui-button>
                </div>
              `
            : nothing}
        </uui-box>

        <uui-box headline="Discovered Search Providers">
          <p class="hint">
            Select the active storefront catalog search backend. Third-party providers (Algolia, Elasticsearch, Meilisearch, Azure AI Search)
            register automatically via <code>ISearchProvider</code>.
          </p>

          <div class="providers-list">
            ${this._providers.map(
              (provider) => html`
                <div class="provider-card ${provider.isActive ? "active" : ""}">
                  <div class="provider-header">
                    <div>
                      <strong>${provider.displayName}</strong> <code>${provider.key}</code>
                      ${provider.isActive ? html`<uui-tag color="positive" look="primary">Active</uui-tag>` : nothing}
                      <p class="desc">${provider.description}</p>
                      <div class="caps">
                        ${provider.supportsFacets ? html`<uui-tag look="secondary">Facets</uui-tag>` : nothing}
                        ${provider.supportsSuggestions ? html`<uui-tag look="secondary">Autocomplete</uui-tag>` : nothing}
                        ${provider.supportsIncrementalIndexing ? html`<uui-tag look="secondary">Incremental Sync</uui-tag>` : nothing}
                      </div>
                    </div>
                    ${this._canManageProviders && !provider.isActive
                      ? html`
                          <uui-button
                            look="primary"
                            color="positive"
                            label="Activate ${provider.displayName}"
                            ?disabled=${this._isBusy}
                            @click=${() => void this._activateProvider(provider)}
                          >
                            Activate
                          </uui-button>
                        `
                      : nothing}
                  </div>

                  ${provider.configurationFields && provider.configurationFields.length > 0
                    ? html`
                        <div class="config-fields">
                          ${provider.configurationFields.map(
                            (field) => html`
                              <uui-form-layout-item>
                                <uui-label slot="label" ?required=${field.isRequired}>${field.label}</uui-label>
                                <uui-input
                                  label=${field.label}
                                  type=${field.isSensitive ? "password" : "text"}
                                  .value=${this._draftConfigs[provider.key]?.[field.key] ?? ""}
                                  ?disabled=${!this._canManageProviders}
                                  @input=${(e: Event) =>
                                    this._updateField(provider.key, field.key, (e.target as HTMLInputElement).value)}
                                ></uui-input>
                                ${field.description ? html`<div slot="description">${field.description}</div>` : nothing}
                              </uui-form-layout-item>
                            `,
                          )}
                          ${this._canManageProviders
                            ? html`
                                <div class="actions">
                                  <uui-button
                                    look="secondary"
                                    label="Save ${provider.displayName} settings"
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._saveProviderSettings(provider)}
                                  >
                                    Save Provider Settings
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
    `;
  }

  static override readonly styles = css`
    :host { display: block; }
    .stack { display: flex; flex-direction: column; gap: var(--uui-size-space-5); }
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
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-search-providers-tab": MerchelloSearchProvidersTabElement;
  }
}
