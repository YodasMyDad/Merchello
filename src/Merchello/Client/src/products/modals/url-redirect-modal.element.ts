import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencySymbol } from "@api/store-settings.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import type { ConfiguredLanguageDto } from "@localization/types/localization.types.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  UrlRedirectModalData,
  UrlRedirectModalValue,
} from "@products/modals/url-redirect-modal.token.js";

@customElement("merchello-url-redirect-modal")
export class MerchelloUrlRedirectModalElement extends UmbModalBaseElement<
  UrlRedirectModalData,
  UrlRedirectModalValue
> {
  @state() private _sourcePath = "";
  @state() private _targetPath = "";
  @state() private _statusCode = 301;
  @state() private _culture = "";
  @state() private _productRootId: string | null = null;
  @state() private _productName: string | null = null;
  @state() private _languages: ConfiguredLanguageDto[] = [];
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  #modalManager?: UmbModalManagerContext;
  #isConnected = false;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;

    const existing = this.data?.redirect;
    if (existing) {
      this._sourcePath = existing.sourcePath;
      this._targetPath = existing.targetPath;
      this._statusCode = existing.statusCode === 302 ? 302 : 301;
      this._culture = existing.culture ?? "";
      this._productRootId = existing.productRootId ?? null;
      this._productName = existing.productName ?? null;
    } else {
      this._sourcePath = "";
      this._targetPath = this.data?.defaultTargetPath ?? "";
      this._statusCode = 301;
      this._culture = "";
      this._productRootId = this.data?.defaultProductRootId ?? null;
      this._productName = this.data?.defaultProductName ?? null;
    }

    void this._loadLanguages();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    super.disconnectedCallback();
  }

  protected override firstUpdated(): void {
    const input = this.shadowRoot?.querySelector<HTMLElement>("#redirect-source-path");
    input?.focus();
  }

  private async _loadLanguages(): Promise<void> {
    const { data } = await MerchelloApi.getConfiguredLanguages();
    if (!this.#isConnected || !data) return;
    this._languages = data.languages ?? [];
  }

  private _handleFormSubmit(e: Event): void {
    e.preventDefault();
    void this._handleSave();
  }

  private _handleFormKeydown(e: KeyboardEvent): void {
    if (e.key === "Enter" && !e.defaultPrevented) {
      const target = e.target as HTMLElement | null;
      if (target && (target.tagName === "UUI-INPUT" || target.tagName === "INPUT")) {
        e.preventDefault();
        void this._handleSave();
      }
    }
  }

  private async _openProductPicker(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: getCurrencySymbol(),
          propertyEditorMode: true,
          selectRoots: true,
          maxItems: 1,
          showAddons: false,
          currentSelections: this._productRootId ? [this._productRootId] : [],
        },
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.selections?.length) return;

    const picked = result.selections[0];
    this._productRootId = picked.productRootId || picked.productId;
    this._productName = picked.name;
  }

  private _clearLinkedProduct(): void {
    this._productRootId = null;
    this._productName = null;
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;

    const sourcePath = this._sourcePath.trim();
    const targetPath = this._targetPath.trim();

    if (!sourcePath) {
      this._errorMessage = localizeTerm(this, "merchelloSeo_sourcePathRequired", "Enter a source path.");
      return;
    }

    if (!targetPath) {
      this._errorMessage = localizeTerm(this, "merchelloSeo_targetPathRequired", "Enter a target path.");
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const payload = {
      sourcePath,
      targetPath,
      statusCode: this._statusCode === 302 ? 302 : 301,
      culture: this._culture.trim() || null,
      productRootId: this._productRootId || null,
    };

    const existing = this.data?.redirect;
    const response = existing
      ? await MerchelloApi.updateUrlRedirect(existing.id, payload)
      : await MerchelloApi.createUrlRedirect(payload);

    if (!this.#isConnected) return;
    this._isSaving = false;

    if (response.error || !response.data) {
      this._errorMessage =
        response.error?.message ||
        localizeTerm(this, "merchelloSeo_failedToLoadSeo", "Failed to save redirect.");
      return;
    }

    this.value = { redirect: response.data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const isEdit = Boolean(this.data?.redirect);
    const headline = isEdit
      ? localizeTerm(this, "merchelloSeo_editRedirectHeadline", "Edit URL Redirect")
      : localizeTerm(this, "merchelloSeo_createRedirectHeadline", "Create URL Redirect");
    const showCultureSelect = this._languages.length > 1 || Boolean(this._culture);

    const statusOptions = [
      {
        name: localizeTerm(this, "merchelloSeo_status301Permanent", "301 — Permanent Redirect"),
        value: "301",
        selected: this._statusCode !== 302,
      },
      {
        name: localizeTerm(this, "merchelloSeo_status302Temporary", "302 — Temporary Redirect"),
        value: "302",
        selected: this._statusCode === 302,
      },
    ];

    const cultureOptions = [
      {
        name: localizeTerm(this, "merchelloSeo_allLanguages", "All languages"),
        value: "",
        selected: !this._culture,
      },
      ...this._languages.map((lang) => ({
        name: `${lang.cultureName} (${lang.isoCode})`,
        value: lang.isoCode,
        selected: this._culture.toLowerCase() === lang.isoCode.toLowerCase(),
      })),
    ];

    if (
      this._culture &&
      !this._languages.some((l) => l.isoCode.toLowerCase() === this._culture.toLowerCase())
    ) {
      cultureOptions.push({
        name: this._culture,
        value: this._culture,
        selected: true,
      });
    }

    return html`
      <umb-body-layout headline=${headline}>
        <uui-form>
          <form
            id="url-redirect-form"
            class="modal-body"
            @submit=${this._handleFormSubmit}
            @keydown=${this._handleFormKeydown}>
            <p class="intro">
              ${localizeTerm(
                this,
                "merchelloSeo_redirectModalIntro",
                "Redirects only run when no live Umbraco page or published product matches the incoming URL.",
              )}
            </p>

            ${this._errorMessage
              ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
              : nothing}

            <uui-form-layout-item>
              <uui-label slot="label" for="redirect-source-path" required>
                ${localizeTerm(this, "merchelloSeo_sourcePath", "Source Path")}
              </uui-label>
              <span slot="description">
                ${localizeTerm(
                  this,
                  "merchelloSeo_sourcePathDesc",
                  "Old relative path to redirect from (for example, /old-product-slug).",
                )}
              </span>
              <uui-input
                id="redirect-source-path"
                label=${localizeTerm(this, "merchelloSeo_sourcePath", "Source Path")}
                type="text"
                required
                placeholder=${localizeTerm(this, "merchelloSeo_sourcePathPlaceholder", "/old-product-slug")}
                .value=${this._sourcePath}
                @input=${(e: Event) => {
                  this._sourcePath = (e.target as HTMLInputElement).value;
                }}>
              </uui-input>
            </uui-form-layout-item>

            <uui-form-layout-item>
              <uui-label slot="label" for="redirect-target-path" required>
                ${localizeTerm(this, "merchelloSeo_targetPath", "Target Path")}
              </uui-label>
              <span slot="description">
                ${localizeTerm(
                  this,
                  "merchelloSeo_targetPathDesc",
                  "Destination relative path on this store (for example, /new-product-slug).",
                )}
              </span>
              <uui-input
                id="redirect-target-path"
                label=${localizeTerm(this, "merchelloSeo_targetPath", "Target Path")}
                type="text"
                required
                placeholder=${localizeTerm(this, "merchelloSeo_targetPathPlaceholder", "/new-product-slug")}
                .value=${this._targetPath}
                @input=${(e: Event) => {
                  this._targetPath = (e.target as HTMLInputElement).value;
                }}>
              </uui-input>
            </uui-form-layout-item>

            <uui-form-layout-item>
              <uui-label slot="label" for="redirect-status-code">
                ${localizeTerm(this, "merchelloSeo_statusCode", "Redirect Type")}
              </uui-label>
              <uui-select
                id="redirect-status-code"
                label=${localizeTerm(this, "merchelloSeo_statusCode", "Redirect Type")}
                .options=${statusOptions}
                @change=${(e: Event) => {
                  const val = Number.parseInt((e.target as HTMLSelectElement).value, 10);
                  this._statusCode = val === 302 ? 302 : 301;
                }}>
              </uui-select>
            </uui-form-layout-item>

            ${showCultureSelect
              ? html`
                  <uui-form-layout-item>
                    <uui-label slot="label" for="redirect-culture">
                      ${localizeTerm(this, "merchelloSeo_culture", "Language")}
                    </uui-label>
                    <span slot="description">
                      ${localizeTerm(
                        this,
                        "merchelloSeo_cultureDesc",
                        "Optional: limit this redirect to a single language, or leave blank to match all languages.",
                      )}
                    </span>
                    <uui-select
                      id="redirect-culture"
                      label=${localizeTerm(this, "merchelloSeo_culture", "Language")}
                      .options=${cultureOptions}
                      @change=${(e: Event) => {
                        this._culture = (e.target as HTMLSelectElement).value;
                      }}>
                    </uui-select>
                  </uui-form-layout-item>
                `
              : nothing}

            <uui-form-layout-item>
              <uui-label slot="label">
                ${localizeTerm(this, "merchelloSeo_linkedProduct", "Linked Product (optional)")}
              </uui-label>
              <span slot="description">
                ${localizeTerm(
                  this,
                  "merchelloSeo_linkedProductDesc",
                  "Optional: associate this redirect with a product so it also appears on that product's SEO tab.",
                )}
              </span>
              <div class="linked-product-row">
                <span class="linked-product-name">
                  ${this._productRootId
                    ? this._productName || localizeTerm(this, "merchelloProducts_columnProduct", "Product")
                    : localizeTerm(this, "merchelloSeo_noProductLinked", "No product linked")}
                </span>
                <div class="linked-product-actions">
                  <uui-button
                    compact
                    look="secondary"
                    label=${this._productRootId
                      ? localizeTerm(this, "merchelloSeo_changeProduct", "Change product")
                      : localizeTerm(this, "merchelloSeo_selectProduct", "Select product")}
                    @click=${() => void this._openProductPicker()}>
                    ${this._productRootId
                      ? localizeTerm(this, "merchelloSeo_changeProduct", "Change product")
                      : localizeTerm(this, "merchelloSeo_selectProduct", "Select product")}
                  </uui-button>
                  ${this._productRootId
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          color="danger"
                          label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                          @click=${this._clearLinkedProduct}>
                          ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                        </uui-button>
                      `
                    : nothing}
                </div>
              </div>
            </uui-form-layout-item>
          </form>
        </uui-form>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._handleCancel}
          ?disabled=${this._isSaving}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${this._isSaving
            ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
            : localizeTerm(this, "merchelloCommon_save", "Save")}
          @click=${() => void this._handleSave()}
          ?disabled=${this._isSaving}>
          ${this._isSaving
            ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
            : localizeTerm(this, "merchelloCommon_save", "Save")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        --merchello-modal-min-width: 0;
        width: 100%;
      }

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

      uui-input,
      uui-select {
        width: 100%;
      }

      .linked-product-row {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .linked-product-name {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .linked-product-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-shrink: 0;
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

export default MerchelloUrlRedirectModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-url-redirect-modal": MerchelloUrlRedirectModalElement;
  }
}
