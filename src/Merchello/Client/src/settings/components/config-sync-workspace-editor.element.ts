import { html, css, customElement, nothing } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN } from "@stores/services/active-store.store.js";
import { formatStoreModeLabel } from "@stores/types/store.types.js";
import { getDeveloperHref, getStoresListHref } from "@shared/utils/navigation.js";
import { overviewHubStyles } from "@shared/styles/overview-hub.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-config-sync-workspace-editor")
export class MerchelloConfigSyncWorkspaceEditorElement extends UmbLitElement {
  #storeController = new MerchelloActiveStoreController(this);

  private _renderAllStoresPicker(headline: string) {
    const stores = this.#storeController.stores;
    const manageStoresLabel = localizeTerm(
      this,
      "merchelloSettings_manageStores",
      "Manage Stores",
    );

    return html`
      <umb-body-layout headline=${headline}>
        <div class="hub-container">
          <uui-box
            headline=${localizeTerm(
              this,
              "merchelloSettings_selectStoreToConfigureHeadline",
              "Select a Store to Configure",
            )}>
            <div slot="header-actions">
              <uui-button look="secondary" compact label=${manageStoresLabel} href=${getStoresListHref()}>
                ${manageStoresLabel}
              </uui-button>
            </div>

            <p class="hub-intro">
              ${localizeTerm(
                this,
                "merchelloSettings_configSyncAllStoresIntro",
                "Configuration snapshots are exported and imported per store. Choose a store below to export or preview a configuration diff.",
              )}
            </p>

            <div class="hub-store-picker-grid">
              ${stores.map(
                (store) => html`
                  <div class="hub-store-picker-card">
                    <div class="hub-store-picker-meta">
                      <div class="hub-store-picker-title">
                        <strong>${store.displayName}</strong>
                        ${store.isDefault
                          ? html`<uui-tag color="positive" look="primary">${localizeTerm(
                              this,
                              "merchelloCommon_default",
                              "Default",
                            )}</uui-tag>`
                          : nothing}
                      </div>
                      <div class="hub-store-picker-sub">
                        <code class="hub-store-key">${store.storeKey}</code>
                        <span>·</span>
                        <span>${store.storeCurrencyCode} (${store.storeCurrencySymbol})</span>
                        <span>·</span>
                        <span>${formatStoreModeLabel(store.storeMode)}</span>
                      </div>
                    </div>
                    <uui-button
                      look="primary"
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_configureNamedStore",
                        "Configure %0%",
                        store.displayName,
                      )}
                      @click=${() => void this.#storeController.switchStore(store.id)}>
                      ${localizeTerm(this, "merchelloCommon_configure", "Configure")}
                    </uui-button>
                  </div>
                `,
              )}
            </div>
          </uui-box>
        </div>
      </umb-body-layout>
    `;
  }

  override render() {
    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores = (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const activeStore = this.#storeController.activeStore;
    const baseTitle = localizeTerm(this, "merchelloSettings_tabConfigSync", "Config Sync");

    if (isMultiStore && isAllStores) {
      return this._renderAllStoresPicker(baseTitle);
    }

    const headline =
      isMultiStore && activeStore
        ? localizeTerm(
            this,
            "merchelloSettings_areaHeadlineForStore",
            "%0% — %1%",
            baseTitle,
            activeStore.displayName,
          )
        : baseTitle;

    return html`
      <umb-workspace-editor back-path=${getDeveloperHref()} .enforceNoFooter=${true}>
        <h3 slot="header" class="workspace-header-headline" title=${headline}>${headline}</h3>
        ${isMultiStore
          ? html`
              <uui-button
                slot="action-menu"
                look="outline"
                compact
                label=${localizeTerm(this, "merchelloSettings_manageStores", "Manage Stores")}
                href=${getStoresListHref()}>
                <uui-icon name="icon-globe-alt"></uui-icon>
                ${localizeTerm(this, "merchello_stores", "Stores")}
              </uui-button>
            `
          : nothing}
      </umb-workspace-editor>
    `;
  }

  static override styles = [
    overviewHubStyles,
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

export default MerchelloConfigSyncWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-config-sync-workspace-editor": MerchelloConfigSyncWorkspaceEditorElement;
  }
}
