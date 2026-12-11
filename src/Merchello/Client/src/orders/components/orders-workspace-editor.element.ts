import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-orders-workspace-editor")
export class MerchelloOrdersWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor
      headline=${localizeTerm(this, "merchello_orders", "Orders")}
      .enforceNoFooter=${true}
    ></umb-workspace-editor>`;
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

export default MerchelloOrdersWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-orders-workspace-editor": MerchelloOrdersWorkspaceEditorElement;
  }
}
