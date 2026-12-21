import { LitElement, css, html, customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { ManifestWorkspaceView } from "@umbraco-cms/backoffice/workspace";
import type { SettingsTabKey } from "@settings/types/store-configuration.types.js";
import "@settings/components/store-configuration-tabs.element.js";

function resolveSectionFromPathname(pathname: string | undefined): SettingsTabKey {
  switch (pathname?.trim().toLowerCase()) {
    case "policies":
      return "policies";
    case "appearance":
      return "checkout-appearance";
    case "flow":
      return "checkout-flow";
    case "returns":
      return "returns";
    case "reviews":
      return "reviews";
    case "email":
      return "email";
    case "ucp":
      return "ucp";
    case "mcp":
      return "mcp";
    case "store":
    default:
      return "store";
  }
}

@customElement("merchello-settings-section-view")
export class MerchelloSettingsSectionViewElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false })
  manifest?: ManifestWorkspaceView;

  override render() {
    const section = resolveSectionFromPathname(this.manifest?.meta?.pathname);
    return html`
      <div class="content">
        <merchello-store-configuration-tabs .section=${section}></merchello-store-configuration-tabs>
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

export default MerchelloSettingsSectionViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-settings-section-view": MerchelloSettingsSectionViewElement;
  }
}
