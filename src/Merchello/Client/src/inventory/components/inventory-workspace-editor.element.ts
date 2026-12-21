import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-inventory-workspace-editor")
export class MerchelloInventoryWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor
      headline=${localizeTerm(this, "merchello_inventory", "Inventory")}
      .enforceNoFooter=${true}></umb-workspace-editor>`;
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

export default MerchelloInventoryWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-inventory-workspace-editor": MerchelloInventoryWorkspaceEditorElement;
  }
}
