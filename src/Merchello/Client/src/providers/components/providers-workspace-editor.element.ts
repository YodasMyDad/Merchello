import { html, css, customElement, nothing } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import {
  ALL_STORES_TOKEN,
  getAccessibleStores,
  setActiveStore,
} from "@stores/services/active-store.store.js";
import { getStoresListHref } from "@shared/utils/navigation.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeTerm } from "@localization/utils/localize.js";

const handledProviderHandoffIds = new Set<string>();

@customElement("merchello-providers-workspace-editor")
export class MerchelloProvidersWorkspaceEditorElement extends UmbLitElement {
  #modalManager?: UmbModalManagerContext;
  #pendingHandoffProposalId: string | null = null;
  #pendingHandoffStoreId: string | null = null;
  #storeController = new MerchelloActiveStoreController(this);
  #permissions = new MerchelloPermissionsController(this);

  constructor() {
    super();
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
    this._checkHandoffQueryParam();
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

    if (isRestrictedAllStores) {
      return this._renderRestrictedAllStoresNotice();
    }

    const headline = !isMultiStore
      ? localizeTerm(this, "merchello_providers", "Providers")
      : isStoreOverrideScope
        ? localizeTerm(
            this,
            "merchelloProviders_workspaceStoreOverridesHeadline",
            "Providers — %0% (Store Overrides)",
            activeStore.displayName,
          )
        : localizeTerm(
            this,
            "merchelloProviders_workspaceGlobalDefaultsHeadline",
            "Providers — Global Defaults",
          );

    return html`
      <umb-workspace-editor headline=${headline} .enforceNoFooter=${true}>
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

  private _renderRestrictedAllStoresNotice() {
    const stores = this.#storeController.stores;
    return html`
      <umb-body-layout
        headline=${localizeTerm(this, "merchello_providers", "Providers")}
      >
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

      .restricted-notice-text {
        margin: 0 0 var(--uui-size-space-4) 0;
        color: var(--uui-color-text-alt);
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
