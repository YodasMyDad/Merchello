import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ProductRootTranslationDto } from "@localization/types/localization.types.js";
import type { ProductOptionDto } from "@products/types/product.types.js";
import "@localization/components/culture-switcher.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Multi-language product translation panel powered by `<merchello-culture-switcher>`.
 * Automatically hides itself on single-language Umbraco sites.
 */
@customElement("merchello-product-translations-panel")
export class MerchelloProductTranslationsPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  productRootId = "";

  @property({ type: Boolean })
  canWrite = false;

  @property({ attribute: false })
  productOptions: ProductOptionDto[] = [];

  @state() private _activeCulture = "";
  @state() private _isDefaultCulture = true;
  @state() private _isLoading = false;
  @state() private _isSaving = false;
  @state() private _translation: ProductRootTranslationDto | null = null;
  @state() private _translatedCultures: string[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("productRootId")) {
      this._translatedCultures = [];
      this._translation = null;
      if (this.productRootId) {
        void this._loadTranslatedCultures();
      }
    }
  }

  private async _loadTranslatedCultures(): Promise<void> {
    if (!this.productRootId) return;
    const requestedRootId = this.productRootId;
    const { data } = await MerchelloApi.getProductTranslatedCultures(requestedRootId);
    if (!this.isConnected || this.productRootId !== requestedRootId) return;
    this._translatedCultures = data ?? [];
  }

  private async _handleCultureChange(e: CustomEvent<{ culture: string; isDefault: boolean }>): Promise<void> {
    this._activeCulture = e.detail.culture;
    this._isDefaultCulture = e.detail.isDefault;
    if (this._isDefaultCulture || !this.productRootId) {
      this._translation = null;
      return;
    }

    this._isLoading = true;
    const { data, error } = await MerchelloApi.getProductTranslation(this.productRootId, this._activeCulture);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (error) {
      this._translation = {
        productRootId: this.productRootId,
        culture: this._activeCulture,
        rootName: "",
        rootUrl: "",
        pageTitle: "",
        metaDescription: "",
        description: "",
        optionTranslations: [],
        optionValueTranslations: [],
      };
      return;
    }

    this._translation = data ?? {
      productRootId: this.productRootId,
      culture: this._activeCulture,
      rootName: "",
      rootUrl: "",
      pageTitle: "",
      metaDescription: "",
      description: "",
      optionTranslations: [],
      optionValueTranslations: [],
    };
  }

  private async _saveTranslation(): Promise<void> {
    if (!this.productRootId || !this._translation || !this._activeCulture || !this.canWrite || this._isSaving) {
      return;
    }

    this._isSaving = true;
    const { data, error } = await MerchelloApi.saveProductTranslation(
      this.productRootId,
      this._activeCulture,
      this._translation,
    );
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToSaveTranslation", "Failed to save translation"),
          message: error.message,
        },
      });
      return;
    }

    if (data) {
      this._translation = data;
    }
    if (!this._translatedCultures.includes(this._activeCulture)) {
      this._translatedCultures = [...this._translatedCultures, this._activeCulture];
    }
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCommon_translationSaved", "Translation saved"),
        message: localizeTerm(
          this,
          "merchelloProducts_savedProductTranslation",
          "Saved %0% product translation.",
          this._activeCulture,
        ),
      },
    });
    this.dispatchEvent(
      new CustomEvent("translation-saved", {
        detail: { culture: this._activeCulture, rootUrl: this._translation?.rootUrl ?? null },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _patchField(field: keyof ProductRootTranslationDto, value: string): void {
    if (!this._translation) return;
    this._translation = { ...this._translation, [field]: value };
  }

  private _getOptionTranslation(optionId: string): string {
    return (
      this._translation?.optionTranslations?.find((o) => o.productOptionId === optionId)?.name ?? ""
    );
  }

  private _patchOptionTranslation(optionId: string, name: string): void {
    if (!this._translation) return;
    const existing = [...(this._translation.optionTranslations ?? [])];
    const idx = existing.findIndex((o) => o.productOptionId === optionId);
    if (idx >= 0) {
      existing[idx] = { ...existing[idx], name };
    } else {
      existing.push({ productOptionId: optionId, name });
    }
    this._translation = { ...this._translation, optionTranslations: existing };
  }

  private _getOptionValueTranslation(valueId: string): string {
    return (
      this._translation?.optionValueTranslations?.find((v) => v.productOptionValueId === valueId)
        ?.name ?? ""
    );
  }

  private _patchOptionValueTranslation(valueId: string, name: string): void {
    if (!this._translation) return;
    const existing = [...(this._translation.optionValueTranslations ?? [])];
    const idx = existing.findIndex((v) => v.productOptionValueId === valueId);
    if (idx >= 0) {
      existing[idx] = { ...existing[idx], name };
    } else {
      existing.push({ productOptionValueId: valueId, name, fullName: null });
    }
    this._translation = { ...this._translation, optionValueTranslations: existing };
  }

  override render() {
    if (!this.productRootId) return nothing;

    return html`
      <merchello-culture-switcher
        .activeCulture=${this._activeCulture}
        .translatedCultures=${this._translatedCultures}
        @culture-change=${(e: CustomEvent<{ culture: string; isDefault: boolean }>) =>
          void this._handleCultureChange(e)}
      ></merchello-culture-switcher>

      ${!this._isDefaultCulture && this._activeCulture
        ? html`
            <uui-box
              headline=${localizeTerm(
                this,
                "merchelloCommon_translationForCulture",
                "Translation (%0%)",
                this._activeCulture,
              )}>
              ${this._isLoading
                ? html`<uui-loader></uui-loader>`
                : html`
                    <div class="grid">
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloProducts_translatedProductName", "Translated Product Name")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloProducts_translatedProductName", "Translated Product Name")}
                          .value=${this._translation?.rootName ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) => this._patchField("rootName", (e.target as HTMLInputElement).value)}
                        ></uui-input>
                      </uui-form-layout-item>
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloProducts_translatedUrlSlug", "Translated URL Slug")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloProducts_translatedUrlSlug", "Translated URL Slug")}
                          .value=${this._translation?.rootUrl ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) => this._patchField("rootUrl", (e.target as HTMLInputElement).value)}
                        ></uui-input>
                      </uui-form-layout-item>
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloProducts_translatedSeoPageTitle", "Translated SEO Page Title")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloProducts_translatedSeoPageTitle", "Translated SEO Page Title")}
                          .value=${this._translation?.pageTitle ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) => this._patchField("pageTitle", (e.target as HTMLInputElement).value)}
                        ></uui-input>
                      </uui-form-layout-item>
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloProducts_translatedMetaDescription", "Translated Meta Description")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloProducts_translatedMetaDescription", "Translated Meta Description")}
                          .value=${this._translation?.metaDescription ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) =>
                            this._patchField("metaDescription", (e.target as HTMLInputElement).value)}
                        ></uui-input>
                      </uui-form-layout-item>
                    </div>
                    <uui-form-layout-item>
                      <uui-label slot="label">
                        ${localizeTerm(this, "merchelloProducts_translatedDescription", "Translated Description")}
                      </uui-label>
                      <uui-textarea
                        label=${localizeTerm(this, "merchelloProducts_translatedDescription", "Translated Description")}
                        rows="4"
                        .value=${this._translation?.description ?? ""}
                        ?disabled=${!this.canWrite}
                        @input=${(e: Event) => this._patchField("description", (e.target as HTMLTextAreaElement).value)}
                      ></uui-textarea>
                    </uui-form-layout-item>
                    ${this.productOptions.length > 0
                      ? html`
                          <div class="options-section">
                            <h4>
                              ${localizeTerm(this, "merchelloCommon_optionTranslationsHeading", "Options & values")}
                            </h4>
                            ${this.productOptions.map(
                              (opt) => html`
                                <div class="option-group">
                                  <uui-form-layout-item>
                                    <uui-label slot="label">
                                      ${localizeTerm(
                                        this,
                                        "merchelloCommon_translatedOptionName",
                                        "Translated option name (%0%)",
                                        opt.name,
                                      )}
                                    </uui-label>
                                    <uui-input
                                      label=${localizeTerm(
                                        this,
                                        "merchelloCommon_translatedOptionName",
                                        "Translated option name (%0%)",
                                        opt.name,
                                      )}
                                      placeholder=${opt.name}
                                      .value=${this._getOptionTranslation(opt.id)}
                                      ?disabled=${!this.canWrite}
                                      @input=${(e: Event) =>
                                        this._patchOptionTranslation(opt.id, (e.target as HTMLInputElement).value)}
                                    ></uui-input>
                                  </uui-form-layout-item>
                                  ${opt.values && opt.values.length > 0
                                    ? html`
                                        <div class="grid">
                                          ${opt.values.map(
                                            (val) => html`
                                              <uui-form-layout-item>
                                                <uui-label slot="label">
                                                  ${localizeTerm(
                                                    this,
                                                    "merchelloCommon_translatedValueName",
                                                    "Translated value (%0%)",
                                                    val.name,
                                                  )}
                                                </uui-label>
                                                <uui-input
                                                  label=${localizeTerm(
                                                    this,
                                                    "merchelloCommon_translatedValueName",
                                                    "Translated value (%0%)",
                                                    val.name,
                                                  )}
                                                  placeholder=${val.name}
                                                  .value=${this._getOptionValueTranslation(val.id)}
                                                  ?disabled=${!this.canWrite}
                                                  @input=${(e: Event) =>
                                                    this._patchOptionValueTranslation(
                                                      val.id,
                                                      (e.target as HTMLInputElement).value,
                                                    )}
                                                ></uui-input>
                                              </uui-form-layout-item>
                                            `,
                                          )}
                                        </div>
                                      `
                                    : nothing}
                                </div>
                              `,
                            )}
                          </div>
                        `
                      : nothing}
                    ${this.canWrite
                      ? html`
                          <div class="actions">
                            <uui-button
                              look="primary"
                              color="positive"
                              label=${localizeTerm(this, "merchelloCommon_saveTranslation", "Save translation")}
                              ?disabled=${this._isSaving}
                              @click=${() => void this._saveTranslation()}
                            >
                              ${this._isSaving
                                ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                                : localizeTerm(
                                    this,
                                    "merchelloCommon_saveCultureTranslation",
                                    "Save %0% translation",
                                    this._activeCulture,
                                  )}
                            </uui-button>
                          </div>
                        `
                      : nothing}
                  `}
            </uui-box>
          `
        : nothing}
    `;
  }

  static override readonly styles = css`
    :host { display: block; }
    .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: var(--uui-size-space-3); }
    .options-section { margin-top: var(--uui-size-space-5); padding-top: var(--uui-size-space-4); border-top: 1px solid var(--uui-color-border); }
    .options-section h4 { margin: 0 0 var(--uui-size-space-3); font-size: var(--uui-type-default-size); font-weight: 600; }
    .option-group { margin-bottom: var(--uui-size-space-4); }
    .actions { margin-top: var(--uui-size-space-4); }
    uui-textarea, uui-input { width: 100%; }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-translations-panel": MerchelloProductTranslationsPanelElement;
  }
}
