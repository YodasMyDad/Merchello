import { html, css } from "@umbraco-cms/backoffice/external/lit";
import { customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { renderSafeMarkdownFragment } from "@shared/utils/sanitize-markdown.js";
import { markdownContentStyles } from "@shared/styles/markdown-content.styles.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import type {
  SetupInstructionsModalData,
  SetupInstructionsModalValue,
} from "@payment-providers/modals/setup-instructions-modal.token.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-setup-instructions-modal")
export class MerchelloSetupInstructionsModalElement extends UmbModalBaseElement<
  SetupInstructionsModalData,
  SetupInstructionsModalValue
> {
  private _handleClose(): void {
    this.modalContext?.submit();
  }

  override render() {
    const providerName =
      this.data?.providerName ??
      localizeTerm(this, "merchelloProviders_providerFallback", "Provider");
    const instructions = this.data?.instructions ?? "";

    return html`
      <umb-body-layout
        headline=${localizeTerm(
          this,
          "merchelloProviders_setupInstructionsHeadline",
          "%0% - Setup Instructions",
          providerName,
        )}
      >
        <div id="main">
          <div class="markdown-content">
            ${renderSafeMarkdownFragment(instructions, { openLinksInNewTab: true })}
          </div>
        </div>

        <div slot="actions">
          <uui-button
            label=${localizeTerm(this, "merchelloCommon_close", "Close")}
            look="secondary"
            @click=${this._handleClose}
          >
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    markdownContentStyles,
    css`
    :host {
      display: block;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloSetupInstructionsModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-setup-instructions-modal": MerchelloSetupInstructionsModalElement;
  }
}


