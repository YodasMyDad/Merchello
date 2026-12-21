import { LitElement, css, html, customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { refreshStoreSettings, requestMerchelloTreeReload } from "@api/store-settings.js";
import "@settings/components/config-sync-tab.element.js";

@customElement("merchello-config-sync-view")
export class MerchelloConfigSyncViewElement extends UmbElementMixin(LitElement) {
  private async _handleConfigImported(): Promise<void> {
    await refreshStoreSettings();
    if (!this.isConnected) return;
    requestMerchelloTreeReload(this);
  }

  override render() {
    return html`
      <div class="content">
        <merchello-config-sync-tab
          @config-imported=${() => void this._handleConfigImported()}>
        </merchello-config-sync-tab>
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

export default MerchelloConfigSyncViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-config-sync-view": MerchelloConfigSyncViewElement;
  }
}
