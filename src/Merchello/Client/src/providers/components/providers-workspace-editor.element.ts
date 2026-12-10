import { html, css, customElement, nothing } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN } from "@stores/services/active-store.store.js";
import { getStoresListHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";

const handledProviderHandoffIds = new Set<string>();

@customElement("merchello-providers-workspace-editor")
export class MerchelloProvidersWorkspaceEditorElement extends UmbLitElement {
  #modalManager?: UmbModalManagerContext;
  #pendingHandoffProposalId: string | null = null;
  #storeController = new MerchelloActiveStoreController(this);

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
      if (this.#pendingHandoffProposalId && this.#modalManager) {
        const proposalId = this.#pendingHandoffProposalId;
        this.#pendingHandoffProposalId = null;
        void this._openHandoffModal(proposalId);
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
    if (!proposalId || handledProviderHandoffIds.has(proposalId)) return;

    handledProviderHandoffIds.add(proposalId);

    if (this.#modalManager) {
      void this._openHandoffModal(proposalId);
    } else {
      this.#pendingHandoffProposalId = proposalId;
    }
  }

  private async _openHandoffModal(proposalId: string): Promise<void> {
    if (!this.#modalManager) return;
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
        const hadParam = params.has("mcpHandoff");
        if (hadParam) {
          params.delete("mcpHandoff");
        }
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
    const activeStore = this.#storeController.activeStore;
    const isStoreOverrideScope = isMultiStore && !isAllStores && activeStore && !activeStore.isDefault;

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
        ${isMultiStore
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

  static override styles = [
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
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
