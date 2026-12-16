import { html, css, customElement, state, nothing } from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-settings-workspace-editor")
export class MerchelloSettingsWorkspaceEditorElement extends UmbLitElement {
  @state()
  private _isSaving = false;

  @state()
  private _canSave = false;

  @state()
  private _showFooter = true;

  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);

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
    this._showFooter = e.detail.showFooter ?? true;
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

  override render() {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores = (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const activeStore = this.#storeController.activeStore;

    const headline =
      isMultiStore && !isAllStores && activeStore
        ? localizeTerm(
            this,
            "merchelloSettings_storeSettingsForStore",
            "Store Settings — %0%",
            activeStore.displayName,
          )
        : localizeTerm(this, "merchello_storeSettings", "Store Settings");
    const showSaveFooter = this._showFooter && canWriteSettings && !(isMultiStore && isAllStores);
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
      <umb-workspace-editor headline=${headline} .enforceNoFooter=${!showSaveFooter}>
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
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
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
