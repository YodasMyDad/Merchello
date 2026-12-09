import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { SimpleEntityTranslationDto } from "@localization/types/localization.types.js";
import "@localization/components/culture-switcher.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

export type SimpleTranslationEntityType = "collection" | "filter" | "shipping-option";

/**
 * Reusable multi-language translation panel for simple named entities
 * (Collections, Filters, Shipping Options). Automatically hidden on single-language Umbraco sites.
 */
@customElement("merchello-simple-translation-panel")
export class MerchelloSimpleTranslationPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  entityType: SimpleTranslationEntityType = "collection";

  @property({ type: String })
  entityId = "";

  @property({ type: String })
  defaultName = "";

  @property({ type: Boolean })
  canWrite = true;

  @state() private _activeCulture = "";
  @state() private _isDefaultCulture = true;
  @state() private _isLoading = false;
  @state() private _isSaving = false;
  @state() private _translatedName = "";
  @state() private _translatedCultures: string[] = [];

  #notificationContext?: UmbNotificationContext;
  #loadSeq = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("entityId") || changedProperties.has("entityType")) {
      this._translatedCultures = [];
      this._translatedName = "";
      this._activeCulture = "";
      this._isDefaultCulture = true;
    }
  }

  private async _loadTranslation(culture: string): Promise<void> {
    if (!this.entityId) return;
    const seq = ++this.#loadSeq;
    this._isLoading = true;

    let res: { data?: SimpleEntityTranslationDto; error?: Error };
    switch (this.entityType) {
      case "collection":
        res = await MerchelloApi.getCollectionTranslation(this.entityId, culture);
        break;
      case "filter":
        res = await MerchelloApi.getFilterTranslation(this.entityId, culture);
        break;
      case "shipping-option":
        res = await MerchelloApi.getShippingOptionTranslation(this.entityId, culture);
        break;
    }

    if (!this.isConnected || seq !== this.#loadSeq) return;
    this._isLoading = false;
    this._translatedName = res.data?.name ?? "";

    if (res.data?.name && !this._translatedCultures.includes(culture)) {
      this._translatedCultures = [...this._translatedCultures, culture];
    }
  }

  private async _handleCultureChange(e: CustomEvent<{ culture: string; isDefault: boolean }>): Promise<void> {
    this._activeCulture = e.detail.culture;
    this._isDefaultCulture = e.detail.isDefault;
    if (this._isDefaultCulture || !this.entityId) {
      this._translatedName = "";
      return;
    }

    await this._loadTranslation(this._activeCulture);
  }

  private async _saveTranslation(): Promise<void> {
    if (!this.entityId || !this._activeCulture || !this.canWrite || this._isSaving) return;

    this._isSaving = true;
    const payload: SimpleEntityTranslationDto = {
      entityId: this.entityId,
      culture: this._activeCulture,
      name: this._translatedName.trim() || null,
    };

    let res: { data?: SimpleEntityTranslationDto; error?: Error };
    switch (this.entityType) {
      case "collection":
        res = await MerchelloApi.saveCollectionTranslation(this.entityId, this._activeCulture, payload);
        break;
      case "filter":
        res = await MerchelloApi.saveFilterTranslation(this.entityId, this._activeCulture, payload);
        break;
      case "shipping-option":
        res = await MerchelloApi.saveShippingOptionTranslation(this.entityId, this._activeCulture, payload);
        break;
    }

    if (!this.isConnected) return;
    this._isSaving = false;

    if (res.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToSaveTranslation", "Failed to save translation"),
          message: res.error.message,
        },
      });
      return;
    }

    const savedName = res.data?.name ?? "";
    this._translatedName = savedName;
    if (savedName && !this._translatedCultures.includes(this._activeCulture)) {
      this._translatedCultures = [...this._translatedCultures, this._activeCulture];
    } else if (!savedName) {
      this._translatedCultures = this._translatedCultures.filter((c) => c !== this._activeCulture);
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCommon_translationSaved", "Translation saved"),
        message: localizeTerm(
          this,
          "merchelloCommon_savedEntityTranslation",
          "Saved %0% translation.",
          this._activeCulture,
        ),
      },
    });
  }

  override render() {
    if (!this.entityId) return nothing;

    return html`
      <div class="translation-wrapper">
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
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloCommon_translatedName", "Translated name")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloCommon_translatedName", "Translated name")}
                          placeholder=${this.defaultName}
                          .value=${this._translatedName}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) => {
                            this._translatedName = (e.target as HTMLInputElement).value;
                          }}
                        ></uui-input>
                        <span class="hint">
                          ${localizeTerm(
                            this,
                            "merchelloCommon_inheritDefaultHint",
                            "Leave blank to inherit the default language value.",
                          )}
                        </span>
                      </uui-form-layout-item>
                      ${this.canWrite
                        ? html`
                            <div class="actions">
                              <uui-button
                                type="button"
                                look="primary"
                                color="positive"
                                label=${localizeTerm(this, "merchelloCommon_saveTranslation", "Save translation")}
                                ?disabled=${this._isSaving}
                                @click=${() => void this._saveTranslation()}>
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
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }
    .translation-wrapper {
      margin-top: var(--uui-size-layout-1);
    }
    uui-input {
      width: 100%;
    }
    .hint {
      display: block;
      margin-top: var(--uui-size-space-1);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }
    .actions {
      margin-top: var(--uui-size-space-4);
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-simple-translation-panel": MerchelloSimpleTranslationPanelElement;
  }
}
