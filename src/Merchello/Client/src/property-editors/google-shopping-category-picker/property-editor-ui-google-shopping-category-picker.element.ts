import {
  html,
  css,
  nothing,
  repeat,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UmbFormControlMixin } from "@umbraco-cms/backoffice/validation";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import type { UmbPropertyEditorUiElement } from "@umbraco-cms/backoffice/property-editor";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-property-editor-ui-google-shopping-category-picker")
export class MerchelloPropertyEditorUiGoogleShoppingCategoryPickerElement
  extends UmbFormControlMixin<string | undefined, typeof UmbLitElement, undefined>(
    UmbLitElement,
    undefined
  )
  implements UmbPropertyEditorUiElement
{
  @property({ type: Boolean, reflect: true })
  readonly = false;

  @state()
  private _isLoading = false;

  @state()
  private _countryCode = "US";

  @state()
  private _suggestions: string[] = [];

  @state()
  private _showSuggestions = false;

  @state()
  private _activeIndex = -1;

  #isConnected = false;
  #searchDebounceTimer?: ReturnType<typeof setTimeout>;
  #blurTimer?: ReturnType<typeof setTimeout>;
  #requestId = 0;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this.#hydrateMetadata();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = undefined;
    }
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
      this.#blurTimer = undefined;
    }
  }

  #onInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value ?? "";
    super.value = value.length > 0 ? value : undefined;
    this.dispatchEvent(new UmbChangeEvent());
    this.#queueSearch(value);
  }

  #onFocus(): void {
    const value = this.value ?? "";
    if (this._suggestions.length > 0) {
      this._showSuggestions = true;
      return;
    }

    if (value.trim().length >= 2) {
      this.#queueSearch(value);
    }
  }

  #onBlur(): void {
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
    }
    // Let click handlers on suggestions run before hiding.
    this.#blurTimer = setTimeout(() => {
      this.#blurTimer = undefined;
      if (this.#isConnected) {
        this._showSuggestions = false;
      }
    }, 150);
  }

  #queueSearch(query: string): void {
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = undefined;
    }

    const normalizedQuery = query.trim();
    if (normalizedQuery.length < 2) {
      this.#requestId++;
      this._suggestions = [];
      this._showSuggestions = false;
      this._isLoading = false;
      return;
    }

    this.#searchDebounceTimer = setTimeout(() => {
      this.#searchDebounceTimer = undefined;
      void this.#search(normalizedQuery);
    }, 200);
  }

  async #search(query: string): Promise<void> {
    const requestId = ++this.#requestId;
    this._isLoading = true;

    const { data } = await MerchelloApi.getGoogleShoppingCategories({
      query,
      limit: 20,
    });

    if (!this.#isConnected || requestId !== this.#requestId) {
      return;
    }

    this._isLoading = false;
    this._countryCode = data?.countryCode ?? this._countryCode;
    this._suggestions = data?.categories ?? [];
    this._activeIndex = -1;
    this._showSuggestions = this._suggestions.length > 0;
  }

  async #hydrateMetadata(): Promise<void> {
    const { data } = await MerchelloApi.getGoogleShoppingCategories({ limit: 1 });
    if (!this.#isConnected) {
      return;
    }

    this._countryCode = data?.countryCode ?? this._countryCode;
  }

  #selectSuggestion(category: string): void {
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
      this.#blurTimer = undefined;
    }
    super.value = category;
    this.dispatchEvent(new UmbChangeEvent());
    this._showSuggestions = false;
    this._activeIndex = -1;
    this._suggestions = [];
  }

  #onKeydown(e: KeyboardEvent): void {
    if (!this._showSuggestions || this._suggestions.length === 0) {
      if (e.key === "ArrowDown" && this._suggestions.length > 0) {
        e.preventDefault();
        this._showSuggestions = true;
        this._activeIndex = 0;
      }
      return;
    }

    switch (e.key) {
      case "ArrowDown":
        e.preventDefault();
        this._activeIndex = (this._activeIndex + 1) % this._suggestions.length;
        break;
      case "ArrowUp":
        e.preventDefault();
        this._activeIndex =
          this._activeIndex <= 0 ? this._suggestions.length - 1 : this._activeIndex - 1;
        break;
      case "Enter":
        if (this._activeIndex >= 0 && this._activeIndex < this._suggestions.length) {
          e.preventDefault();
          this.#selectSuggestion(this._suggestions[this._activeIndex]);
        }
        break;
      case "Escape":
        e.preventDefault();
        this._showSuggestions = false;
        this._activeIndex = -1;
        break;
    }
  }

  override render() {
    const value = this.value ?? "";
    return html`
      <div class="wrapper">
        <uui-input
          label=${localizeTerm(this, "merchelloSettings_pickerShoppingCategoryLabel", "Shopping Category")}
          placeholder=${localizeTerm(
            this,
            "merchelloSettings_pickerShoppingCategoryPlaceholder",
            "Start typing to search shopping taxonomy...",
          )}
          role="combobox"
          aria-expanded=${this._showSuggestions ? "true" : "false"}
          aria-autocomplete="list"
          aria-activedescendant=${this._activeIndex >= 0 ? `gsc-option-${this._activeIndex}` : nothing}
          .value=${value}
          ?disabled=${this.readonly}
          @input=${this.#onInput}
          @keydown=${this.#onKeydown}
          @focus=${this.#onFocus}
          @blur=${this.#onBlur}>
        </uui-input>

        ${this._showSuggestions
          ? html`
              <div class="suggestions" role="listbox">
                ${repeat(
                  this._suggestions,
                  (category) => category,
                  (category, index) => html`
                    <button
                      id=${`gsc-option-${index}`}
                      type="button"
                      role="option"
                      aria-selected=${index === this._activeIndex ? "true" : "false"}
                      class="suggestion-item ${index === this._activeIndex ? "active" : ""}"
                      @mousedown=${(e: Event) => e.preventDefault()}
                      @mouseenter=${() => { this._activeIndex = index; }}
                      @click=${() => this.#selectSuggestion(category)}>
                      ${category}
                    </button>
                  `,
                )}
              </div>
            `
          : nothing}

        <div class="metadata">
          ${this._isLoading
            ? html`${localizeTerm(
                this,
                "merchelloSettings_pickerLoadingCategoriesForCountry",
                "Loading categories for %0%...",
                this._countryCode,
              )}`
            : this._countryCode
              ? html`${localizeTerm(
                  this,
                  "merchelloSettings_pickerUsingCountryTaxonomy",
                  "Using %0% taxonomy",
                  this._countryCode,
                )}`
              : nothing}
        </div>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .wrapper {
      position: relative;
      width: 100%;
    }

    uui-input {
      width: 100%;
    }

    .suggestions {
      position: absolute;
      z-index: 10;
      top: calc(100% + 4px);
      left: 0;
      right: 0;
      max-height: 260px;
      overflow-y: auto;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      box-shadow: var(--uui-shadow-depth-2);
    }

    .suggestion-item {
      width: 100%;
      text-align: start;
      padding: var(--uui-size-space-3);
      border: 0;
      background: transparent;
      cursor: pointer;
      font: inherit;
      color: var(--uui-color-text);
    }

    .suggestion-item:hover,
    .suggestion-item:focus-visible,
    .suggestion-item.active {
      background: var(--uui-color-surface-emphasis);
      outline: none;
    }

    .metadata {
      margin-top: var(--uui-size-space-2);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
      min-height: 18px;
    }
  `;
}

export default MerchelloPropertyEditorUiGoogleShoppingCategoryPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-property-editor-ui-google-shopping-category-picker": MerchelloPropertyEditorUiGoogleShoppingCategoryPickerElement;
  }
}
