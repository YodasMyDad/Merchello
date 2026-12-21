import { html, css, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { getDeveloperHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-notifications-workspace-editor")
export class MerchelloNotificationsWorkspaceEditorElement extends UmbLitElement {
  override render() {
    const headline = localizeTerm(this, "merchello_notificationHandlers", "Notification Handlers");
    return html`
      <umb-workspace-editor back-path=${getDeveloperHref()} .enforceNoFooter=${true}>
        <h3 slot="header" class="workspace-header-headline" title=${headline}>${headline}</h3>
      </umb-workspace-editor>
    `;
  }

  static override styles = [
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
      }

      .workspace-header-headline {
        display: block;
        margin: 0;
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
        min-width: 0;
      }
    `,
  ];
}

export default MerchelloNotificationsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-notifications-workspace-editor": MerchelloNotificationsWorkspaceEditorElement;
  }
}
