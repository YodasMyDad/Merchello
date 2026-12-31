import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { getIdChanges } from "@stores/utils/store-changes.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Multi-store product catalog assignment panel.
 * Automatically hidden on single-store installations.
 */
@customElement("merchello-product-stores-panel")
export class MerchelloProductStoresPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  productRootId = "";

  @property({ type: Boolean })
  canWrite = false;

  @state() private _assignedStoreIds: string[] = [];
  @state() private _isLoading = false;
  @state() private _isSaving = false;

  #storeController = new MerchelloActiveStoreController(this);
  #notificationContext?: UmbNotificationContext;
  #loadedForProductRootId = "";
  #loadedStoreIds: string[] = [];

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("productRootId")) {
      this.#loadedForProductRootId = "";
    }
    if (
      this.productRootId &&
      this.#storeController.isMultiStore &&
      this.#loadedForProductRootId !== this.productRootId
    ) {
      this.#loadedForProductRootId = this.productRootId;
      void this._loadAssignedStores();
    }
  }

  private async _loadAssignedStores(): Promise<void> {
    if (!this.productRootId) return;
    this._isLoading = true;
    const { data } = await MerchelloApi.getProductStores(this.productRootId);
    if (!this.isConnected) return;
    this._isLoading = false;
    this._assignedStoreIds = data ?? [];
    this.#loadedStoreIds = this._assignedStoreIds;
  }

  private _toggleStore(storeId: string, checked: boolean): void {
    const normalized = storeId.toLowerCase();
    if (checked) {
      if (!this._assignedStoreIds.some((id) => id.toLowerCase() === normalized)) {
        this._assignedStoreIds = [...this._assignedStoreIds, storeId];
      }
    } else {
      this._assignedStoreIds = this._assignedStoreIds.filter((id) => id.toLowerCase() !== normalized);
    }
  }

  private async _save(): Promise<void> {
    if (!this.productRootId || !this.canWrite || this._isSaving) return;
    this._isSaving = true;
    // Only the stores the user changed: a colleague may assign this product to another store at the same time
    const productRootId = this.productRootId;
    const savedStoreIds = this._assignedStoreIds;
    const { added, removed } = getIdChanges(this.#loadedStoreIds, savedStoreIds);
    const { error } = await MerchelloApi.changeProductStores(productRootId, {
      addStoreIds: added,
      removeStoreIds: removed,
    });
    if (!this.isConnected) return;
    this._isSaving = false;
    if (!error && productRootId === this.productRootId) {
      this.#loadedStoreIds = savedStoreIds;
    }

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloProducts_failedToSaveStoreAvailability",
            "Failed to save store availability",
          ),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_storeAvailabilityUpdated", "Store availability updated"),
        message: localizeTerm(this, "merchelloProducts_storeAssignmentsSaved", "Product store assignments saved."),
      },
    });
  }

  override render() {
    if (!this.#storeController.isMultiStore || this.#storeController.stores.length <= 1 || !this.productRootId) {
      return nothing;
    }

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloProducts_storeAvailability", "Store Availability")}>
        <p class="hint">
          ${localizeTerm(
            this,
            "merchelloProducts_storeAvailabilityHint",
            "Select which stores include this product when catalogue restriction is enabled on a store.",
          )}
        </p>
        ${this._isLoading
          ? html`<uui-loader></uui-loader>`
          : html`
              <div class="store-list">
                ${this.#storeController.stores.map((store) => {
                  const isAssigned = this._assignedStoreIds.some(
                    (id) => id.toLowerCase() === store.id.toLowerCase(),
                  );
                  return html`
                    <uui-checkbox
                      label="${store.displayName} (${store.storeCurrencyCode})"
                      .checked=${isAssigned}
                      ?disabled=${!this.canWrite}
                      @change=${(e: Event) =>
                        this._toggleStore(store.id, (e.target as HTMLInputElement).checked)}
                    ></uui-checkbox>
                  `;
                })}
              </div>
              ${this.canWrite
                ? html`
                    <div class="actions">
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloProducts_saveStoreAvailability", "Save Store Availability")}
                        ?disabled=${this._isSaving}
                        @click=${() => void this._save()}
                      >
                        ${this._isSaving
                          ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                          : localizeTerm(this, "merchelloProducts_saveStoreAvailability", "Save Store Availability")}
                      </uui-button>
                    </div>
                  `
                : nothing}
            `}
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host { display: block; }
    .hint { color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); margin: 0 0 var(--uui-size-space-3); }
    .store-list { display: flex; flex-direction: column; gap: var(--uui-size-space-2); }
    .actions { margin-top: var(--uui-size-space-4); }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-stores-panel": MerchelloProductStoresPanelElement;
  }
}
