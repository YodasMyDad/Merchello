import { html, css, customElement, nothing, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import { MERCHELLO_PROVIDER_CATEGORY_WORKSPACE_CONTEXT } from "@providers/contexts/provider-category-workspace.context-token.js";
import type { ProviderCategoryDefinition } from "@providers/types/provider-category.types.js";
import { subscribeStoreSettings } from "@api/store-settings.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import {
  ALL_STORES_TOKEN,
  getAccessibleStores,
  setActiveStore,
} from "@stores/services/active-store.store.js";
import {
  getProvidersListHref,
  getStoreSettingsTabHref,
  getStoresListHref,
} from "@shared/utils/navigation.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeTerm } from "@localization/utils/localize.js";

const handledProviderHandoffIds = new Set<string>();

@customElement("merchello-providers-workspace-editor")
export class MerchelloProvidersWorkspaceEditorElement extends UmbLitElement {
  @state()
  private _category?: ProviderCategoryDefinition;

  @state()
  private _isSimpleMode = false;

  #modalManager?: UmbModalManagerContext;
  #pendingHandoffProposalId: string | null = null;
  #pendingHandoffStoreId: string | null = null;
  #storeController = new MerchelloActiveStoreController(this);
  #permissions = new MerchelloPermissionsController(this);
  #unsubscribeStoreSettings?: () => void;

  constructor() {
    super();
    this.consumeContext(MERCHELLO_PROVIDER_CATEGORY_WORKSPACE_CONTEXT, (context) => {
      this._category = context?.category;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
      if (this.#pendingHandoffProposalId && this.#modalManager) {
        const proposalId = this.#pendingHandoffProposalId;
        const storeId = this.#pendingHandoffStoreId;
        this.#pendingHandoffProposalId = null;
        this.#pendingHandoffStoreId = null;
        void this._openHandoffModal(proposalId, storeId);
      }
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._isSimpleMode = settings.isSimpleMode;
    });
    this._checkHandoffQueryParam();
  }

  override disconnectedCallback(): void {
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    super.disconnectedCallback();
  }

  private _checkHandoffQueryParam(): void {
    const params = new URLSearchParams(window.location.search);
    const proposalId = params.get("mcpHandoff")?.trim();
    const storeId = params.get("storeId")?.trim() || null;
    if (!proposalId || handledProviderHandoffIds.has(proposalId)) return;

    handledProviderHandoffIds.add(proposalId);

    if (this.#modalManager) {
      void this._openHandoffModal(proposalId, storeId);
    } else {
      this.#pendingHandoffProposalId = proposalId;
      this.#pendingHandoffStoreId = storeId;
    }
  }

  private async _openHandoffModal(proposalId: string, requestedStoreId: string | null): Promise<void> {
    if (!this.#modalManager) return;

    if (requestedStoreId) {
      const storeState = await getAccessibleStores();
      if (!this.isConnected || !this.#modalManager) return;
      if (storeState.isMultiStore) {
        await setActiveStore(requestedStoreId);
        if (!this.isConnected || !this.#modalManager) return;
      }
    }

    await this.updateComplete;
    await new Promise((resolve) => setTimeout(resolve, 150));
    if (!this.isConnected || !this.#modalManager) return;

    const modalContext = this.#modalManager.open(this, MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL, {
      data: { proposalId },
    });
    let completed = false;
    try {
      const value = await modalContext?.onSubmit();
      completed = Boolean(value?.completed);
    } catch {
      // Cancelled
    } finally {
      if (this.isConnected) {
        const params = new URLSearchParams(window.location.search);
        const hadParam = params.has("mcpHandoff") || params.has("storeId");
        params.delete("mcpHandoff");
        params.delete("storeId");
        const nextSearch = params.toString();
        const nextUrl = `${window.location.pathname}${nextSearch ? `?${nextSearch}` : ""}${window.location.hash}`;
        if (completed) {
          window.location.replace(nextUrl);
        } else if (hadParam) {
          window.history.replaceState({}, "", nextUrl);
        }
      }
    }
  }

  override render() {
    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores = (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const hasDefaultStoreAccess = this.#storeController.stores.some((store) => store.isDefault);
    const isRestrictedAllStores = isMultiStore && isAllStores && !hasDefaultStoreAccess;
    const activeStore = this.#storeController.activeStore;
    const isStoreOverrideScope = isMultiStore && !isAllStores && activeStore && !activeStore.isDefault;

    const category = this._category;
    const baseTitle = category
      ? localizeTerm(this, category.labelKey, category.fallbackLabel)
      : localizeTerm(this, "merchello_providers", "Providers");

    if (isRestrictedAllStores) {
      return this._renderRestrictedAllStoresNotice(baseTitle);
    }

    if (category?.requiresAdvancedMode && this._isSimpleMode) {
      return this._renderEnterpriseModeRequiredNotice(baseTitle);
    }

    const headline = !isMultiStore
      ? baseTitle
      : category?.isGlobalOnly
        ? localizeTerm(
            this,
            "merchelloProviders_categoryGlobalHeadline",
            "%0% — Global",
            baseTitle,
          )
        : isStoreOverrideScope
          ? category
            ? localizeTerm(
                this,
                "merchelloProviders_categoryStoreOverridesHeadline",
                "%0% — %1% (Store Overrides)",
                baseTitle,
                activeStore.displayName,
              )
            : localizeTerm(
                this,
                "merchelloProviders_workspaceStoreOverridesHeadline",
                "Providers — %0% (Store Overrides)",
                activeStore.displayName,
              )
          : category
            ? localizeTerm(
                this,
                "merchelloProviders_categoryGlobalDefaultsHeadline",
                "%0% — Global Defaults",
                baseTitle,
              )
            : localizeTerm(
                this,
                "merchelloProviders_workspaceGlobalDefaultsHeadline",
                "Providers — Global Defaults",
              );

    return html`
      <umb-workspace-editor
        headline=${category ? nothing : headline}
        back-path=${category ? getProvidersListHref() : nothing}
        .enforceNoFooter=${true}>
        ${category
          ? html`<h3 slot="header" class="workspace-header-headline" title=${headline}>${headline}</h3>`
          : nothing}
        ${isMultiStore && this.#permissions.has(MERCHELLO_PERMISSIONS.settingsRead)
          ? html`
              <uui-button
                slot="action-menu"
                look="outline"
                compact
                label=${localizeTerm(
                  this,
                  "merchelloProviders_manageStoreProviderOverrides",
                  "Manage Store Provider Overrides",
                )}
                href=${getStoresListHref()}
              >
                <uui-icon name="icon-globe-alt"></uui-icon>
                ${localizeTerm(this, "merchello_stores", "Stores")}
              </uui-button>
            `
          : nothing}
      </umb-workspace-editor>
    `;
  }

  private _renderEnterpriseModeRequiredNotice(headline: string) {
    return html`
      <umb-body-layout headline=${headline}>
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloProviders_enterpriseModeRequiredHeadline",
            "Enterprise Mode Required",
          )}
        >
          <p class="restricted-notice-text">
            ${localizeTerm(
              this,
              "merchelloProviders_enterpriseModeRequiredBody",
              "Fulfilment providers are available in Enterprise (Multi-Warehouse) store mode. Switch this store to Enterprise Mode in Store Settings or choose another provider category.",
            )}
          </p>
          <div class="notice-actions">
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloProviders_backToProviders", "All Providers")}
              href=${getProvidersListHref()}
            >
              ${localizeTerm(this, "merchelloProviders_backToProviders", "All Providers")}
            </uui-button>
            ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsRead)
              ? html`
                  <uui-button
                    look="primary"
                    label=${localizeTerm(this, "merchello_storeSettings", "Store Settings")}
                    href=${getStoreSettingsTabHref("store")}
                  >
                    ${localizeTerm(this, "merchello_storeSettings", "Store Settings")}
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-box>
      </umb-body-layout>
    `;
  }

  private _renderRestrictedAllStoresNotice(headline: string) {
    const stores = this.#storeController.stores;
    return html`
      <umb-body-layout headline=${headline}>
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSettings_selectStoreToConfigureHeadline",
            "Select a Store to Configure",
          )}
        >
          <p class="restricted-notice-text">
            ${localizeTerm(
              this,
              "merchelloProviders_restrictedAllStoresBody",
              "Your account does not have access to Global provider defaults. Select one of your assigned stores below to view or configure store-specific provider overrides.",
            )}
          </p>
          <div class="store-picker-grid">
            ${stores.map(
              (store) => html`
                <div class="store-picker-card">
                  <div class="store-picker-meta">
                    <strong>${store.displayName}</strong>
                    <span class="store-picker-key"><code>${store.storeKey}</code> · ${store.storeCurrencyCode}</span>
                  </div>
                  <uui-button
                    look="primary"
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_configureNamedStore",
                      "Configure %0%",
                      store.displayName,
                    )}
                    @click=${() => void this.#storeController.switchStore(store.id)}
                  >
                    ${localizeTerm(this, "merchelloCommon_configure", "Configure")}
                  </uui-button>
                </div>
              `,
            )}
          </div>
        </uui-box>
      </umb-body-layout>
    `;
  }

  static override styles = [
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
      }

      .workspace-header-headline {
        display: block;
        margin: 0;
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
        min-width: 0;
      }

      .restricted-notice-text {
        margin: 0 0 var(--uui-size-space-4) 0;
        color: var(--uui-color-text-alt);
      }

      .notice-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
      }

      .store-picker-grid {
        display: grid;
        gap: var(--uui-size-space-3);
      }

      .store-picker-card {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-4);
        padding: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .store-picker-meta {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .store-picker-key {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }
    `,
  ];
}

export default MerchelloProvidersWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-providers-workspace-editor": MerchelloProvidersWorkspaceEditorElement;
  }
}
