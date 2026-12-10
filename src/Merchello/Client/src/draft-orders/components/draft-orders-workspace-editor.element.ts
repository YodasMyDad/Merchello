import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-draft-orders-workspace-editor")
export class MerchelloDraftOrdersWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor headline=${localizeTerm(this, "merchelloDraftOrders_headline", "Draft Orders & Quotes")} .enforceNoFooter=${true}></umb-workspace-editor>`;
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

export default MerchelloDraftOrdersWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-draft-orders-workspace-editor": MerchelloDraftOrdersWorkspaceEditorElement;
  }
}
