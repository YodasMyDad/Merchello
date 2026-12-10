import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { ConfiguredLanguageDto } from "@localization/types/localization.types.js";
import {
  getConfiguredLanguages,
  subscribeLanguages,
} from "@localization/services/languages.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Reusable Backoffice culture switcher bar for translating products, collections,
 * filters, shipping options, and emails. Automatically hides itself on single-language sites.
 */
@customElement("merchello-culture-switcher")
export class MerchelloCultureSwitcherElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  public activeCulture = "";

  @property({ attribute: false })
  public translatedCultures: string[] = [];

  @state()
  private _languages: ConfiguredLanguageDto[] = [];

  @state()
  private _isMultiLanguage = false;

  #unsubscribe?: () => void;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribe = subscribeLanguages((overview) => {
      this._languages = overview.languages;
      this._isMultiLanguage = overview.isMultiLanguage;
      if (!this.activeCulture && overview.defaultCulture) {
        this.activeCulture = overview.defaultCulture;
      }
    });
    void getConfiguredLanguages();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
  }

  private _isTranslated(isoCode: string, isDefault: boolean): boolean {
    if (isDefault) return true;
    const normalized = isoCode.toLowerCase();
    return this.translatedCultures.some((c) => c.toLowerCase() === normalized);
  }

  private _selectCulture(lang: ConfiguredLanguageDto): void {
    if (lang.isoCode.toLowerCase() === this.activeCulture.toLowerCase()) {
      return;
    }

    this.activeCulture = lang.isoCode;
    this.dispatchEvent(
      new CustomEvent("culture-change", {
        detail: { culture: lang.isoCode, isDefault: lang.isDefault },
        bubbles: true,
        composed: true,
      }),
    );
  }

  override render() {
    if (!this._isMultiLanguage || this._languages.length <= 1) {
      return nothing;
    }

    const defaultBadge = localizeTerm(this, "merchelloCommon_defaultBadge", "(Default)");

    return html`
      <div
        class="culture-switcher"
        role="tablist"
        aria-label=${localizeTerm(this, "merchelloCommon_translationLanguage", "Translation language")}
      >
        <span class="label">
          <uui-icon name="icon-globe"></uui-icon>
          ${localizeTerm(this, "merchelloCommon_language", "Language")}:
        </span>
        <div class="pills">
          ${this._languages.map((lang) => {
            const isSelected = lang.isoCode.toLowerCase() === this.activeCulture.toLowerCase();
            const isTranslated = this._isTranslated(lang.isoCode, lang.isDefault);
            return html`
              <uui-button
                compact
                role="tab"
                aria-selected=${isSelected ? "true" : "false"}
                look=${isSelected ? "primary" : "secondary"}
                label=${`${lang.cultureName} (${lang.isoCode})`}
                @click=${() => this._selectCulture(lang)}>
                <span class="dot ${isTranslated ? "translated" : "untranslated"}" aria-hidden="true"></span>
                ${lang.isoCode}${lang.isDefault ? ` ${defaultBadge}` : ""}
              </uui-button>
            `;
          })}
        </div>
      </div>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
      }
      .culture-switcher {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }
      .label {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        font-weight: 600;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }
      .pills {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }
      .dot {
        display: inline-block;
        width: 8px;
        height: 8px;
        border-radius: 50%;
        margin-inline-end: 6px;
      }
      .dot.translated {
        background: var(--uui-color-positive);
      }
      .dot.untranslated {
        background: var(--uui-color-border-emphasis);
      }
    `,
  ];
}

export default MerchelloCultureSwitcherElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-culture-switcher": MerchelloCultureSwitcherElement;
  }
}
