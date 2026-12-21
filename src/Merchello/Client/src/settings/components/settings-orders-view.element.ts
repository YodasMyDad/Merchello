import { LitElement, css, html, customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { ManifestWorkspaceView } from "@umbraco-cms/backoffice/workspace";
import "@settings/components/custom-order-statuses-tab.element.js";
import "@settings/components/document-templates-tab.element.js";

@customElement("merchello-settings-orders-view")
export class MerchelloSettingsOrdersViewElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false })
  manifest?: ManifestWorkspaceView;

  override render() {
    const pathname = this.manifest?.meta?.pathname?.trim().toLowerCase();
    return html`
      <div class="content">
        ${pathname === "document-templates"
          ? html`<merchello-document-templates-tab></merchello-document-templates-tab>`
          : html`<merchello-custom-order-statuses-tab></merchello-custom-order-statuses-tab>`}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }

    .content {
      padding: var(--uui-size-layout-1);
      width: 100%;
      box-sizing: border-box;
    }
  `;
}

export default MerchelloSettingsOrdersViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-settings-orders-view": MerchelloSettingsOrdersViewElement;
  }
}
