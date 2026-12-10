import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-gift-cards-workspace-editor")
export class MerchelloGiftCardsWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor headline=${localizeTerm(this, "merchello_giftCards", "Gift Cards")} .enforceNoFooter=${true}></umb-workspace-editor>`;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
      }
    `,
  ];
}

export default MerchelloGiftCardsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-gift-cards-workspace-editor": MerchelloGiftCardsWorkspaceEditorElement;
  }
}
