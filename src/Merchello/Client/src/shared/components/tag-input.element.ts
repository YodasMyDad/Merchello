import { html, css, nothing, LitElement } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state, query } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Tag input component with chip display and autocomplete
 *
 * @fires tags-changed - Fired when tags are added or removed
 */
@customElement("merchello-tag-input")
export class MerchelloTagInputElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) tags: string[] = [];
  @property({ type: Array }) suggestions: string[] = [];
  @property({ type: String }) placeholder = "";
  @property({ type: String }) label = "";
  @property({ type: Boolean, reflect: true }) readonly = false;
  @property({ type: Boolean, reflect: true }) disabled = false;

  @state() private _inputValue = "";
  @state() private _filteredSuggestions: string[] = [];
  @state() private _showSuggestions = false;
  @state() private _selectedSuggestionIndex = -1;

  @query("#tag-input") private _inputElement?: HTMLInputElement;

  #blurTimer?: ReturnType<typeof setTimeout>;
  readonly #listboxId = `merchello-tag-listbox-${Math.random().toString(36).slice(2, 10)}`;

  private get _isInteractive(): boolean {
    return !this.readonly && !this.disabled;
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
      this.#blurTimer = undefined;
    }
  }

  private _handleInputChange(e: Event): void {
    const target = e.target as HTMLInputElement;
    this._inputValue = target.value;
    this._filterSuggestions();
  }

  private _filterSuggestions(showAllWhenEmpty = false): void {
    if (!this._isInteractive) {
      this._filteredSuggestions = [];
      this._showSuggestions = false;
      return;
    }

    const searchTerm = this._inputValue.toLowerCase().trim();
    if (!searchTerm && !showAllWhenEmpty) {
      this._filteredSuggestions = [];
      this._showSuggestions = false;
      return;
    }

    const existingTagsLower = new Set(this.tags.map((t) => t.toLowerCase()));

    this._filteredSuggestions = this.suggestions
      .filter((s) =>
        (!searchTerm || s.toLowerCase().includes(searchTerm)) &&
        !existingTagsLower.has(s.toLowerCase())
      )
      .slice(0, 8);

    this._showSuggestions = this._filteredSuggestions.length > 0;
    this._selectedSuggestionIndex = -1;
  }

  /**
   * Commits any pending text currently typed into the input (supporting comma-separated entries)
   * and returns the updated tag array. Useful before submitting a form or bulk action.
   */
  public commitPendingInput(): string[] {
    const raw = this._inputValue.trim();
    if (!raw) return this.tags;

    const existingLower = new Set(this.tags.map((t) => t.toLowerCase()));
    const nextTags = [...this.tags];
    let changed = false;

    for (const part of raw.split(",")) {
      const candidate = part.trim();
      if (!candidate) continue;
      const lower = candidate.toLowerCase();
      if (!existingLower.has(lower)) {
        existingLower.add(lower);
        nextTags.push(candidate);
        changed = true;
      }
    }

    this._inputValue = "";
    this._showSuggestions = false;
    this._filteredSuggestions = [];
    this._selectedSuggestionIndex = -1;

    if (changed) {
      this._dispatchTagsChanged(nextTags);
    }
    return nextTags;
  }

  private _addTag(tag: string): void {
    if (!this._isInteractive) return;
    const trimmedTag = tag.trim();
    if (!trimmedTag) return;

    // Check for duplicates (case-insensitive)
    const existingTagsLower = this.tags.map(t => t.toLowerCase());
    if (existingTagsLower.includes(trimmedTag.toLowerCase())) return;

    const newTags = [...this.tags, trimmedTag];
    this._dispatchTagsChanged(newTags);

    this._inputValue = "";
    this._showSuggestions = false;
    this._filteredSuggestions = [];
    this._selectedSuggestionIndex = -1;
  }

  private _removeTag(tag: string): void {
    if (!this._isInteractive) return;
    const newTags = this.tags.filter(t => t !== tag);
    this._dispatchTagsChanged(newTags);
  }

  private _dispatchTagsChanged(tags: string[]): void {
    this.dispatchEvent(new CustomEvent("tags-changed", {
      detail: { tags },
      bubbles: true,
      composed: true,
    }));
  }

  private _handleKeyDown(e: KeyboardEvent): void {
    if (!this._isInteractive) return;
    if (e.key === "Enter") {
      e.preventDefault();
      if (this._selectedSuggestionIndex >= 0 && this._filteredSuggestions.length > 0) {
        this._addTag(this._filteredSuggestions[this._selectedSuggestionIndex]);
      } else if (this._inputValue.trim()) {
        this._addTag(this._inputValue);
      }
    } else if (e.key === ",") {
      e.preventDefault();
      if (this._inputValue.trim()) {
        this._addTag(this._inputValue);
      }
    } else if (e.key === "Backspace" && !this._inputValue && this.tags.length > 0) {
      this._removeTag(this.tags[this.tags.length - 1]);
    } else if (e.key === "ArrowDown") {
      if (!this._showSuggestions) {
        this._filterSuggestions(true);
      }
      if (this._showSuggestions && this._filteredSuggestions.length > 0) {
        e.preventDefault();
        this._selectedSuggestionIndex = Math.min(
          this._selectedSuggestionIndex + 1,
          this._filteredSuggestions.length - 1
        );
      }
    } else if (e.key === "ArrowUp" && this._showSuggestions) {
      e.preventDefault();
      this._selectedSuggestionIndex = Math.max(this._selectedSuggestionIndex - 1, -1);
    } else if (e.key === "Escape") {
      this._showSuggestions = false;
      this._selectedSuggestionIndex = -1;
    }
  }

  private _handleInputFocus(): void {
    this._filterSuggestions(true);
  }

  private _handleInputBlur(): void {
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
    }
    // Delay hiding to allow click on suggestion
    this.#blurTimer = setTimeout(() => {
      this.#blurTimer = undefined;
      if (this.isConnected) {
        this._showSuggestions = false;
        this._selectedSuggestionIndex = -1;
      }
    }, 200);
  }

  private _handleSuggestionClick(suggestion: string): void {
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
      this.#blurTimer = undefined;
    }
    this._addTag(suggestion);
    this._inputElement?.focus();
  }

  override render() {
    const effectivePlaceholder =
      this.placeholder || localizeTerm(this, "merchelloShared_addTagPlaceholder", "Add tag...");
    const effectiveLabel =
      this.label || effectivePlaceholder;
    const isInteractive = this._isInteractive;
    const activeDescendant =
      this._showSuggestions && this._selectedSuggestionIndex >= 0
        ? `${this.#listboxId}-option-${this._selectedSuggestionIndex}`
        : undefined;

    return html`
      <div
        class="tag-input-container ${!isInteractive ? "is-readonly" : ""}"
        @click=${() => {
          if (isInteractive) {
            this._inputElement?.focus();
          }
        }}>
        <div class="tags-wrapper">
          ${this.tags.map(tag => html`
            <span class="tag-chip">
              <span class="tag-text">${tag}</span>
              ${isInteractive
                ? html`
                    <button
                      type="button"
                      class="tag-remove"
                      @click=${(e: Event) => { e.stopPropagation(); this._removeTag(tag); }}
                      aria-label=${localizeTerm(this, "merchelloShared_removeNamedItem", "Remove %0%", tag)}>
                      <uui-icon name="icon-remove"></uui-icon>
                    </button>
                  `
                : nothing}
            </span>
          `)}
          ${isInteractive
            ? html`
                <input
                  id="tag-input"
                  type="text"
                  role="combobox"
                  aria-label=${effectiveLabel}
                  aria-autocomplete="list"
                  aria-expanded=${this._showSuggestions ? "true" : "false"}
                  aria-controls=${this.#listboxId}
                  aria-activedescendant=${activeDescendant ?? nothing}
                  .value=${this._inputValue}
                  placeholder=${this.tags.length === 0 ? effectivePlaceholder : ""}
                  @input=${this._handleInputChange}
                  @keydown=${this._handleKeyDown}
                  @focus=${this._handleInputFocus}
                  @blur=${this._handleInputBlur}
                  autocomplete="off"
                />
              `
            : this.tags.length === 0
              ? html`<span class="empty-readonly-text">${effectivePlaceholder}</span>`
              : nothing}
        </div>
        ${isInteractive && this._showSuggestions ? html`
          <div
            id=${this.#listboxId}
            class="suggestions-dropdown"
            role="listbox"
            aria-label=${effectiveLabel}>
            ${this._filteredSuggestions.map((suggestion, index) => html`
              <button
                id="${this.#listboxId}-option-${index}"
                type="button"
                role="option"
                aria-selected=${index === this._selectedSuggestionIndex ? "true" : "false"}
                class="suggestion-item ${index === this._selectedSuggestionIndex ? "selected" : ""}"
                @mousedown=${(e: Event) => { e.preventDefault(); this._handleSuggestionClick(suggestion); }}>
                ${suggestion}
              </button>
            `)}
          </div>
        ` : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      width: 100%;
    }

    .tag-input-container {
      position: relative;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      min-height: 40px;
      cursor: text;
    }

    .tag-input-container:focus-within {
      outline: calc(2px * var(--uui-show-focus-outline, 1)) solid var(--uui-color-focus);
    }

    .tags-wrapper {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2);
    }

    .tag-chip {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: var(--uui-size-space-1) var(--uui-size-space-2);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
      line-height: 1.2;
    }

    .tag-text {
      color: var(--uui-color-text);
    }

    .tag-remove {
      display: flex;
      align-items: center;
      justify-content: center;
      background: none;
      border: none;
      padding: 0;
      cursor: pointer;
      color: var(--uui-color-text-alt);
      transition: color 0.1s ease;
    }

    .tag-remove:hover {
      color: var(--uui-color-danger);
    }

    .tag-remove uui-icon {
      font-size: 12px;
    }

    input {
      flex: 1;
      min-width: 120px;
      border: none;
      outline: none;
      background: transparent;
      font-family: inherit;
      font-size: 0.875rem;
      padding: var(--uui-size-space-1);
      color: var(--uui-color-text);
    }

    input::placeholder {
      color: var(--uui-color-text-alt);
    }

    .tag-input-container.is-readonly {
      background: var(--uui-color-surface-alt);
      cursor: default;
    }

    .empty-readonly-text {
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      padding: var(--uui-size-space-1);
    }

    .suggestions-dropdown {
      position: absolute;
      top: 100%;
      inset-inline: 0;
      z-index: 1000;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-top: none;
      border-radius: 0 0 var(--uui-border-radius) var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-1);
      max-height: 200px;
      overflow-y: auto;
    }

    .suggestion-item {
      display: block;
      width: 100%;
      text-align: start;
      background: transparent;
      border: none;
      font-family: inherit;
      padding: var(--uui-size-space-3);
      cursor: pointer;
      font-size: 0.875rem;
      color: var(--uui-color-text);
    }

    .suggestion-item:hover,
    .suggestion-item.selected {
      background: var(--uui-color-surface-emphasis);
    }

    .tag-remove:focus-visible,
    .suggestion-item:focus-visible {
      outline: calc(2px * var(--uui-show-focus-outline, 1)) solid var(--uui-color-focus);
      outline-offset: -2px;
    }
  `;
}

export default MerchelloTagInputElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-tag-input": MerchelloTagInputElement;
  }
}
