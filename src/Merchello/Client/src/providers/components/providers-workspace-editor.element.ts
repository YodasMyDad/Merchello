import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";

const handledProviderHandoffIds = new Set<string>();

@customElement("merchello-providers-workspace-editor")
export class MerchelloProvidersWorkspaceEditorElement extends UmbLitElement {
  #modalManager?: UmbModalManagerContext;
  #pendingHandoffProposalId: string | null = null;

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
    return html`<umb-workspace-editor headline="Providers" .enforceNoFooter=${true}></umb-workspace-editor>`;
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
