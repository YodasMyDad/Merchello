import { html, css, customElement, state, nothing } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT } from "@settings/contexts/store-settings-area-workspace.context-token.js";
import type { SettingsAreaDefinition } from "@settings/types/settings-area.types.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN } from "@stores/services/active-store.store.js";
import { formatStoreModeLabel } from "@stores/types/store.types.js";
import { getStoreSettingsHref, getStoresListHref } from "@shared/utils/navigation.js";
import { overviewHubStyles } from "@shared/styles/overview-hub.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-settings-workspace-editor")
export class MerchelloSettingsWorkspaceEditorElement extends UmbLitElement {
  @state()
  private _area?: SettingsAreaDefinition;

  @state()
  private _isSaving = false;

  @state()
  private _canSave = false;

  @state()
  private _showFooter = true;

  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);

  constructor() {
    super();
    this.consumeContext(MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT, (context) => {
      this._area = context?.area;
      this._showFooter = context?.area.hasSaveFooter ?? false;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:settings-save-state", this.#onSaveStateChange as EventListener);
    window.addEventListener("merchello:store-changed", this.#onStoreChanged);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:settings-save-state", this.#onSaveStateChange as EventListener);
    window.removeEventListener("merchello:store-changed", this.#onStoreChanged);
  }

  #onSaveStateChange = (e: CustomEvent<{ isSaving: boolean; canSave: boolean; showFooter?: boolean }>): void => {
    this._isSaving = e.detail.isSaving;
    this._canSave = e.detail.canSave;
    if (this._area?.hasSaveFooter) {
      this._showFooter = e.detail.showFooter ?? true;
    }
  };

  #onStoreChanged = (): void => {
    this._canSave = false;
    this._isSaving = false;
  };

  #handleSaveClick(): void {
    if (this._isSaving || !this._canSave) {
      return;
    }
    window.dispatchEvent(new CustomEvent("merchello:trigger-settings-save"));
  }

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
                "merchelloSettings_allStoresIntro",
                "Store settings — including base currency, store identity, checkout branding, policies, email theme, order statuses, and document templates — are configured individually per store. Choose a store below to edit its settings.",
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
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores = (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const activeStore = this.#storeController.activeStore;
    const area = this._area;

    const baseTitle = area
      ? localizeTerm(this, area.labelKey, area.fallbackLabel)
      : localizeTerm(this, "merchello_storeSettings", "Store Settings");

    const headline =
      isMultiStore && !isAllStores && activeStore
        ? area
          ? localizeTerm(
              this,
              "merchelloSettings_areaHeadlineForStore",
              "%0% — %1%",
              baseTitle,
              activeStore.displayName,
            )
          : localizeTerm(
              this,
              "merchelloSettings_storeSettingsForStore",
              "Store Settings — %0%",
              activeStore.displayName,
            )
        : baseTitle;

    if (isMultiStore && isAllStores) {
      return this._renderAllStoresPicker(baseTitle);
    }

    const isSaveableArea = Boolean(area?.hasSaveFooter);
    const showSaveFooter = isSaveableArea && this._showFooter && canWriteSettings;
    const showFooterBar = isSaveableArea && (showSaveFooter || !canWriteSettings);
    const showBackButton = Boolean(area && !isSaveableArea);

    const saveButtonText = this._isSaving
      ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
      : isMultiStore && activeStore
        ? localizeTerm(
            this,
            "merchelloSettings_saveStoreSettingsNamed",
            "Save %0% settings",
            activeStore.displayName,
          )
        : localizeTerm(this, "merchelloSettings_saveSettings", "Save settings");

    return html`
      <umb-workspace-editor
        headline=${showBackButton ? nothing : headline}
        back-path=${showBackButton ? getStoreSettingsHref() : nothing}
        .enforceNoFooter=${!showFooterBar}>
        ${showBackButton
          ? html`<h3 slot="header" class="workspace-header-headline" title=${headline}>${headline}</h3>`
          : nothing}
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
        ${showSaveFooter
          ? html`
              <uui-button
                slot="actions"
                look="primary"
                color="positive"
                label=${saveButtonText}
                .state=${this._isSaving ? "waiting" : undefined}
                ?disabled=${this._isSaving || !this._canSave}
                @click=${this.#handleSaveClick}>
                ${saveButtonText}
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

export default MerchelloSettingsWorkspaceEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-settings-workspace-editor": MerchelloSettingsWorkspaceEditorElement;
  }
}
