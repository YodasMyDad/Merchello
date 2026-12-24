import { css, customElement, html, LitElement, nothing, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { shortenText } from "@mcp/utils/long-text.js";
import { renderVisibleText, splitInvisibleCharacters } from "@mcp/utils/visible-text.js";
import { visibleTextStyles } from "@mcp/utils/visible-text.styles.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";

const MAX_NAME_LENGTH = 80;

/**
 * Text from an assistant or from the store. A long one is shortened, says how much is not shown, and opens in full.
 */
@customElement("merchello-mcp-long-text")
export class MerchelloMcpLongTextElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false }) value = "";

  /** What the text belongs to, for the name of the button. The start of the text when there is none. */
  @property({ attribute: false }) name = "";

  @state() private _isOpen = false;

  private _toggle(): void {
    this._isOpen = !this._isOpen;
  }

  private _describe(): string {
    const name = splitInvisibleCharacters(this.name || this.value)
      .map((part) => (part.isInvisible ? "" : part.text))
      .join("")
      .replace(/\s+/g, " ")
      .trim();
    const characters = Array.from(name);
    return characters.length > MAX_NAME_LENGTH ? `${characters.slice(0, MAX_NAME_LENGTH).join("")}…` : name;
  }

  override render(): unknown {
    const short = shortenText(this.value);
    if (!short) {
      return renderVisibleText(this, this.value);
    }

    const action = this._isOpen
      ? localizeTerm(this, "merchelloMcp_showShortText", "Show less")
      : localizeTerm(this, "merchelloMcp_showFullText", "Show all");

    // One template for both states, so the button stays the same element and keeps the focus.
    return html`${renderVisibleText(this, this._isOpen ? this.value : short.start)}
      <div class="more">
        ${this._isOpen
          ? nothing
          : html`<strong>${localizeTerm(
              this,
              "merchelloMcp_hiddenText",
              "Not shown here: %0% characters, %1% line breaks",
              formatNumber(short.hiddenCharacters, 0),
              formatNumber(short.hiddenLines, 0),
            )}</strong>`}
        <uui-button compact look="outline" label=${`${action}: ${this._describe()}`} @click=${this._toggle}>${action}</uui-button>
      </div>
      ${this._isOpen ? nothing : renderVisibleText(this, short.end)}`;
  }

  static override readonly styles = [
    visibleTextStyles,
    css`
      :host {
        display: block;
        overflow-wrap: anywhere;
      }

      bdi {
        display: block;
        white-space: pre-wrap;
      }

      .more {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-2);
        margin: var(--uui-size-space-1) 0;
        padding: var(--uui-size-space-1) var(--uui-size-space-2);
        border-inline-start: 3px solid var(--merchello-color-warning-status-background, #8a6500);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloMcpLongTextElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-long-text": MerchelloMcpLongTextElement;
  }
}
