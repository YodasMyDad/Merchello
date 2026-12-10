import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { EmailConfigurationTranslationDto } from "@localization/types/localization.types.js";
import "@localization/components/culture-switcher.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Multi-language email configuration translation panel powered by `<merchello-culture-switcher>`.
 * Automatically hides itself on single-language Umbraco sites.
 */
@customElement("merchello-email-translation-panel")
export class MerchelloEmailTranslationPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  emailConfigurationId = "";

  @property({ type: String })
  defaultSubject = "";

  @property({ type: String })
  defaultTemplatePath = "";

  @property({ type: Boolean })
  canWrite = true;

  @state() private _activeCulture = "";
  @state() private _isDefaultCulture = true;
  @state() private _isLoading = false;
  @state() private _isSaving = false;
  @state() private _translation: EmailConfigurationTranslationDto | null = null;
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
    if (changedProperties.has("emailConfigurationId")) {
      this._translatedCultures = [];
      this._translation = null;
      this._activeCulture = "";
      this._isDefaultCulture = true;
    }
  }

  private async _handleCultureChange(e: CustomEvent<{ culture: string; isDefault: boolean }>): Promise<void> {
    this._activeCulture = e.detail.culture;
    this._isDefaultCulture = e.detail.isDefault;
    if (this._isDefaultCulture || !this.emailConfigurationId) {
      this._translation = null;
      return;
    }

    const seq = ++this.#loadSeq;
    this._isLoading = true;
    const { data } = await MerchelloApi.getEmailTranslation(this.emailConfigurationId, this._activeCulture);
    if (!this.isConnected || seq !== this.#loadSeq) return;
    this._isLoading = false;

    this._translation = data ?? {
      emailConfigurationId: this.emailConfigurationId,
      culture: this._activeCulture,
      subjectExpression: "",
      templatePath: "",
      bodyTemplate: "",
    };

    if (
      (data?.subjectExpression || data?.templatePath || data?.bodyTemplate) &&
      !this._translatedCultures.includes(this._activeCulture)
    ) {
      this._translatedCultures = [...this._translatedCultures, this._activeCulture];
    }
  }

  private _patchField(
    field: "subjectExpression" | "templatePath" | "bodyTemplate",
    value: string,
  ): void {
    if (!this._translation) return;
    this._translation = { ...this._translation, [field]: value };
  }

  private async _saveTranslation(): Promise<void> {
    if (!this.emailConfigurationId || !this._translation || !this._activeCulture || !this.canWrite || this._isSaving) {
      return;
    }

    this._isSaving = true;
    const { data, error } = await MerchelloApi.saveEmailTranslation(
      this.emailConfigurationId,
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
    const hasContent = Boolean(
      this._translation?.subjectExpression?.trim() ||
        this._translation?.templatePath?.trim() ||
        this._translation?.bodyTemplate?.trim(),
    );
    if (hasContent && !this._translatedCultures.includes(this._activeCulture)) {
      this._translatedCultures = [...this._translatedCultures, this._activeCulture];
    } else if (!hasContent) {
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
    if (!this.emailConfigurationId) return nothing;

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
                          ${localizeTerm(this, "merchelloCommon_translatedEmailSubject", "Translated subject expression")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloCommon_translatedEmailSubject", "Translated subject expression")}
                          placeholder=${this.defaultSubject}
                          .value=${this._translation?.subjectExpression ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) =>
                            this._patchField("subjectExpression", (e.target as HTMLInputElement).value)}
                        ></uui-input>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloCommon_translatedTemplatePath", "Translated template path (optional)")}
                        </uui-label>
                        <uui-input
                          label=${localizeTerm(this, "merchelloCommon_translatedTemplatePath", "Translated template path (optional)")}
                          placeholder=${this.defaultTemplatePath}
                          .value=${this._translation?.templatePath ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) =>
                            this._patchField("templatePath", (e.target as HTMLInputElement).value)}
                        ></uui-input>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloCommon_translatedEmailBody", "Translated body template (optional)")}
                        </uui-label>
                        <uui-textarea
                          label=${localizeTerm(this, "merchelloCommon_translatedEmailBody", "Translated body template (optional)")}
                          rows="6"
                          .value=${this._translation?.bodyTemplate ?? ""}
                          ?disabled=${!this.canWrite}
                          @input=${(e: Event) =>
                            this._patchField("bodyTemplate", (e.target as HTMLTextAreaElement).value)}
                        ></uui-textarea>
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
    uui-input,
    uui-textarea {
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
    "merchello-email-translation-panel": MerchelloEmailTranslationPanelElement;
  }
}
