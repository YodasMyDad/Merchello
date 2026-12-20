import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  query,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloApi } from "@api/merchello-api.js";
import { refreshStoreSettings, requestMerchelloTreeReload } from "@api/store-settings.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import "@seed-data/components/seed-data-workspace.element.js";
import "@settings/components/store-configuration-tabs.element.js";
import type { MerchelloStoreConfigurationTabsElement } from "@settings/components/store-configuration-tabs.element.js";

@customElement("merchello-settings-workspace")
export class MerchelloSettingsWorkspaceElement extends UmbElementMixin(LitElement) {
  @query("merchello-store-configuration-tabs")
  private _configurationTabs?: MerchelloStoreConfigurationTabsElement;

  @state()
  private _isLoading = true;

  @state()
  private _showSeedData = false;

  #isConnected = false;
  #loadRequestId = 0;

  #handleStoreChanged = (): void => {
    void this._loadStatus();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadStatus();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    super.disconnectedCallback();
  }

  private async _loadStatus(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    const { data } = await MerchelloApi.getSeedDataStatus();
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;
    this._showSeedData = data?.isEnabled === true && data?.isInstalled === false;
    this._isLoading = false;
  }

  private async _onSeedDataInstalled(): Promise<void> {
    this._showSeedData = false;
    await refreshStoreSettings();
    if (!this.#isConnected) return;
    requestMerchelloTreeReload(this);
    await this._configurationTabs?.reloadConfiguration();
  }

  override render() {
    if (this._isLoading) {
      return html`<uui-loader-bar></uui-loader-bar>`;
    }

    return html`
      <div class="content">
        ${this._showSeedData
          ? html`
              <merchello-seed-data-workspace
                @seed-data-installed=${this._onSeedDataInstalled}
              ></merchello-seed-data-workspace>
            `
          : nothing}

        <merchello-store-configuration-tabs></merchello-store-configuration-tabs>
      </div>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
        height: 100%;
      }

      .content {
        padding: var(--uui-size-layout-1);
        width: 100%;
        box-sizing: border-box;
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }
    `,
  ];
}

export default MerchelloSettingsWorkspaceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-settings-workspace": MerchelloSettingsWorkspaceElement;
  }
}
