import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-api-keys-workspace-editor")
export class MerchelloApiKeysWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor
      headline=${localizeTerm(this, "merchello_apiKeys", "API Keys")}
      .enforceNoFooter=${true}></umb-workspace-editor>`;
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

export default MerchelloApiKeysWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-api-keys-workspace-editor": MerchelloApiKeysWorkspaceEditorElement;
  }
}
