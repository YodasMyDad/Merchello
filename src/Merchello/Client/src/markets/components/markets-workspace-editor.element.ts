import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-markets-workspace-editor")
export class MerchelloMarketsWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor
      headline=${localizeTerm(this, "merchello_markets", "Markets & Price Lists")}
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

export default MerchelloMarketsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-markets-workspace-editor": MerchelloMarketsWorkspaceEditorElement;
  }
}
