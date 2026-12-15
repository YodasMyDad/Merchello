import { LitElement, html, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-reviews-workspace-editor")
export class MerchelloReviewsWorkspaceEditorElement extends UmbElementMixin(LitElement) {
  override render(): unknown {
    return html`
      <umb-workspace-editor
        headline=${localizeTerm(this, "merchello_reviews", "Reviews")}
        .enforceNoFooter=${true}>
      </umb-workspace-editor>
    `;
  }
}

export default MerchelloReviewsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-reviews-workspace-editor": MerchelloReviewsWorkspaceEditorElement;
  }
}
