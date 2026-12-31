import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  CloneProductModalData,
  CloneProductModalValue,
} from "@products/modals/product-clone-modal.token.js";

@customElement("merchello-product-clone-modal")
export class MerchelloProductCloneModalElement extends UmbModalBaseElement<
  CloneProductModalData,
  CloneProductModalValue
> {
  @state() private _newRootName = "";
  @state() private _skuSuffix = "-COPY";
  @state() private _zeroStock = true;
  @state() private _copyMedia = true;
  @state() private _copyCollections = true;
  @state() private _copyTags = true;
  @state() private _copyFilters = true;
  @state() private _copyPackages = true;
  @state() private _isCloning = false;
  @state() private _errorMessage: string | null = null;
  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    const sourceName = this.data?.productName?.trim() || "";
    this._newRootName = sourceName
      ? localizeTerm(this, "merchelloProducts_cloneDefaultName", "%0% (Copy)", sourceName)
      : "";
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    super.disconnectedCallback();
  }

  protected override firstUpdated(): void {
    const input = this.shadowRoot?.querySelector<HTMLElement>("#clone-name");
    input?.focus();
  }

  private _handleFormSubmit(e: Event): void {
    e.preventDefault();
    void this._handleClone();
  }

  private _handleFormKeydown(e: KeyboardEvent): void {
    if (e.key === "Enter" && !e.defaultPrevented) {
      const target = e.target as HTMLElement | null;
      if (target && (target.tagName === "UUI-INPUT" || target.tagName === "INPUT")) {
        e.preventDefault();
        void this._handleClone();
      }
    }
  }

  private async _handleClone(): Promise<void> {
    if (!this.data?.productRootId || this._isCloning) return;
    if (!this._newRootName.trim()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloProducts_cloneNameRequired",
        "Enter a name for the cloned product.",
      );
      return;
    }

    this._isCloning = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.cloneProduct(this.data.productRootId, {
      newRootName: this._newRootName.trim(),
      skuSuffix: this._skuSuffix.trim() || "-COPY",
      zeroStock: this._zeroStock,
      copyMedia: this._copyMedia,
      copyCollections: this._copyCollections,
      copyTags: this._copyTags,
      copyFilters: this._copyFilters,
      copyPackages: this._copyPackages,
    });

    if (!this.#isConnected) return;
    this._isCloning = false;

    if (error || !data) {
      this._errorMessage = error?.message || localizeTerm(this, "merchelloProducts_cloneFailed", "Failed to clone product.");
      return;
    }

    this.value = {
      isCloned: true,
      clonedProductId: data.id,
      clonedProductName: data.rootName,
    };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const isDigital = this.data?.isDigitalProduct ?? false;

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloProducts_cloneProductHeadline", "Clone Product")}>
        <uui-form>
          <form
            id="clone-product-form"
            class="modal-body"
            @submit=${this._handleFormSubmit}
            @keydown=${this._handleFormKeydown}>
            <p class="intro">
              ${localizeTerm(
                this,
                "merchelloProducts_cloneProductIntro",
                "Create a new Draft copy of this product with all options and variants using unique SKUs and URLs.",
              )}
            </p>

            ${this._errorMessage
              ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
              : nothing}

            <uui-form-layout-item>
              <uui-label slot="label" for="clone-name" required>
                ${localizeTerm(this, "merchelloProducts_cloneNewName", "New Product Name")}
              </uui-label>
              <uui-input
                ${umbFocus()}
                id="clone-name"
                label=${localizeTerm(this, "merchelloProducts_cloneNewName", "New Product Name")}
                type="text"
                required
                .value=${this._newRootName}
                @input=${(e: Event) => {
                  this._newRootName = (e.target as HTMLInputElement).value;
                }}>
              </uui-input>
            </uui-form-layout-item>

            <uui-form-layout-item>
              <uui-label slot="label" for="clone-sku-suffix">
                ${localizeTerm(this, "merchelloProducts_cloneSkuSuffix", "SKU Suffix")}
              </uui-label>
              <span slot="description">
                ${localizeTerm(
                  this,
                  "merchelloProducts_cloneSkuSuffixDesc",
                  "Appended to every cloned variant SKU to guarantee uniqueness.",
                )}
              </span>
              <uui-input
                id="clone-sku-suffix"
                label=${localizeTerm(this, "merchelloProducts_cloneSkuSuffix", "SKU Suffix")}
                type="text"
                .value=${this._skuSuffix}
                placeholder="-COPY"
                @input=${(e: Event) => {
                  this._skuSuffix = (e.target as HTMLInputElement).value;
                }}>
              </uui-input>
            </uui-form-layout-item>

            ${!isDigital
              ? html`
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloProducts_cloneResetStock", "Reset Stock to Zero")}
                    </uui-label>
                    <span slot="description">
                      ${localizeTerm(
                        this,
                        "merchelloProducts_cloneResetStockDesc",
                        "Start cloned variants with 0 stock (recommended) instead of copying current on-hand counts.",
                      )}
                    </span>
                    <uui-toggle
                      label=${localizeTerm(this, "merchelloProducts_cloneResetStock", "Reset Stock to Zero")}
                      .checked=${this._zeroStock}
                      @change=${(e: Event) => {
                        this._zeroStock = (e.target as HTMLInputElement).checked;
                      }}>
                      ${localizeTerm(this, "merchelloProducts_cloneResetStock", "Reset Stock to Zero")}
                    </uui-toggle>
                  </uui-form-layout-item>
                `
              : nothing}

            <div class="copy-options">
              <span class="options-heading">
                ${localizeTerm(this, "merchelloProducts_cloneIncludeHeading", "Include in Clone")}
              </span>
              <uui-checkbox
                ?checked=${this._copyMedia}
                label=${localizeTerm(this, "merchelloProducts_cloneCopyMedia", "Images & media")}
                @change=${(e: Event) => {
                  this._copyMedia = (e.target as HTMLInputElement).checked;
                }}>
                ${localizeTerm(this, "merchelloProducts_cloneCopyMedia", "Images & media")}
              </uui-checkbox>
              <uui-checkbox
                ?checked=${this._copyCollections}
                label=${localizeTerm(this, "merchelloProducts_cloneCopyCollections", "Collections")}
                @change=${(e: Event) => {
                  this._copyCollections = (e.target as HTMLInputElement).checked;
                }}>
                ${localizeTerm(this, "merchelloProducts_cloneCopyCollections", "Collections")}
              </uui-checkbox>
              <uui-checkbox
                ?checked=${this._copyTags}
                label=${localizeTerm(this, "merchelloProducts_cloneCopyTags", "Product tags")}
                @change=${(e: Event) => {
                  this._copyTags = (e.target as HTMLInputElement).checked;
                }}>
                ${localizeTerm(this, "merchelloProducts_cloneCopyTags", "Product tags")}
              </uui-checkbox>
              <uui-checkbox
                ?checked=${this._copyFilters}
                label=${localizeTerm(this, "merchelloProducts_cloneCopyFilters", "Product filters")}
                @change=${(e: Event) => {
                  this._copyFilters = (e.target as HTMLInputElement).checked;
                }}>
                ${localizeTerm(this, "merchelloProducts_cloneCopyFilters", "Product filters")}
              </uui-checkbox>
              ${!isDigital
                ? html`
                    <uui-checkbox
                      ?checked=${this._copyPackages}
                      label=${localizeTerm(this, "merchelloProducts_cloneCopyPackages", "Shipping package dimensions")}
                      @change=${(e: Event) => {
                        this._copyPackages = (e.target as HTMLInputElement).checked;
                      }}>
                      ${localizeTerm(this, "merchelloProducts_cloneCopyPackages", "Shipping package dimensions")}
                    </uui-checkbox>
                  `
                : nothing}
            </div>

            <div class="clone-info-note">
              <uui-icon name="icon-info"></uui-icon>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloProducts_cloneBehaviorNote",
                  "Cloned products are always created as Draft with unique SKUs and URLs. Vendor, bundle components, backorder settings, and shipping restrictions are copied automatically; translations are not copied.",
                )}
              </span>
            </div>
          </form>
        </uui-form>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._handleCancel}
          ?disabled=${this._isCloning}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloProducts_cloneProductAction", "Clone Product")}
          @click=${this._handleClone}
          ?disabled=${this._isCloning}>
          ${this._isCloning
            ? localizeTerm(this, "merchelloProducts_cloning", "Cloning...")
            : localizeTerm(this, "merchelloProducts_cloneProductAction", "Clone Product")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .modal-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .intro {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      uui-input {
        width: 100%;
      }

      .copy-options {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .options-heading {
        font-weight: 600;
        font-size: var(--uui-type-small-size);
        margin-bottom: var(--uui-size-space-1);
      }

      .clone-info-note {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-inline-start: 3px solid var(--uui-color-interactive);
        border-radius: var(--uui-border-radius);
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .clone-info-note uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-interactive);
        margin-top: 2px;
      }

      .error-banner {
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloProductCloneModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-clone-modal": MerchelloProductCloneModalElement;
  }
}
