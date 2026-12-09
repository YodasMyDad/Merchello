import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-subscriptions-workspace-editor")
export class MerchelloSubscriptionsWorkspaceEditorElement extends UmbLitElement {
  override render() {
    return html`<umb-workspace-editor headline=${localizeTerm(this, "merchello_subscriptions", "Subscriptions")} .enforceNoFooter=${true}></umb-workspace-editor>`;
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

export default MerchelloSubscriptionsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-subscriptions-workspace-editor": MerchelloSubscriptionsWorkspaceEditorElement;
  }
}
