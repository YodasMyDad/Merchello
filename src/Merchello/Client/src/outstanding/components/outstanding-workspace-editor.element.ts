import { LitElement, html, css } from "@umbraco-cms/backoffice/external/lit";
import { customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-outstanding-workspace-editor")
export class MerchelloOutstandingWorkspaceEditorElement extends UmbElementMixin(LitElement) {
  override render() {
    return html`
      <umb-workspace-editor
        headline=${localizeTerm(this, "merchello_outstanding", "Outstanding")}
        .enforceNoFooter=${true}
      ></umb-workspace-editor>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }
  `;
}

export default MerchelloOutstandingWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-outstanding-workspace-editor": MerchelloOutstandingWorkspaceEditorElement;
  }
}
