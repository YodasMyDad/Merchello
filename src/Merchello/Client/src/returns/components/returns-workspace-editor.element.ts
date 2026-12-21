import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-returns-workspace-editor")
export class MerchelloReturnsWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor
      headline=${localizeTerm(this, "merchello_returns", "Returns")}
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

export default MerchelloReturnsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-returns-workspace-editor": MerchelloReturnsWorkspaceEditorElement;
  }
}
