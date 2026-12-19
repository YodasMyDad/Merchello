import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-audit-trail-workspace-editor")
export class MerchelloAuditTrailWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor
      headline=${localizeTerm(this, "merchello_auditTrail", "Audit Trail")}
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

export default MerchelloAuditTrailWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-audit-trail-workspace-editor": MerchelloAuditTrailWorkspaceEditorElement;
  }
}
