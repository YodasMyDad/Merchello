import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { WarningItem } from "@shared/types/index.js";
import { localizeTerm } from "@localization/utils/localize.js";

// Re-export for backwards compatibility
export type { WarningItem } from "@shared/types/index.js";

let warningPopoverCounter = 0;

/**
 * A warning indicator that shows a viewport-positioned popover with details on hover, focus, or click.
 * Uses fixed viewport coordinates so it is never clipped inside scrollable table containers.
 */
@customElement("merchello-warning-popover")
export class MerchelloWarningPopoverElement extends UmbElementMixin(LitElement) {
  /**
   * List of warnings/errors to display.
   * The severity is determined by the highest severity item (error > warning).
   */
  @property({ type: Array }) warnings: WarningItem[] = [];

  @state() private _isHovered = false;
  @state() private _isFocused = false;
  @state() private _isPinned = false;
  @state() private _popoverTop = 0;
  @state() private _popoverLeft = 0;
  @state() private _placement: "above" | "below" = "above";

  readonly #popoverId = `merchello-warning-popover-${++warningPopoverCounter}`;

  private get _isOpen(): boolean {
    return this._isHovered || this._isFocused || this._isPinned;
  }

  override connectedCallback(): void {
    super.connectedCallback();
    document.addEventListener("click", this._handleOutsideClick);
    document.addEventListener("keydown", this._handleDocumentKeyDown);
    window.addEventListener("scroll", this._handleViewportChange, true);
    window.addEventListener("resize", this._handleViewportChange);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    document.removeEventListener("click", this._handleOutsideClick);
    document.removeEventListener("keydown", this._handleDocumentKeyDown);
    window.removeEventListener("scroll", this._handleViewportChange, true);
    window.removeEventListener("resize", this._handleViewportChange);
  }

  private _handleViewportChange = (): void => {
    if (!this._isOpen) return;
    this._updatePopoverPosition();
  };

  private _updatePopoverPosition(): void {
    const trigger = this.shadowRoot?.querySelector<HTMLElement>(".warning-trigger");
    if (!trigger) return;
    const rect = trigger.getBoundingClientRect();
    const viewportWidth = window.innerWidth || 1024;
    const estimatedHalfWidth = 150;
    const margin = 12;

    const rawCenterX = rect.left + rect.width / 2;
    const clampedX = Math.min(
      Math.max(rawCenterX, estimatedHalfWidth + margin),
      Math.max(estimatedHalfWidth + margin, viewportWidth - estimatedHalfWidth - margin),
    );

    // Flip below trigger if close to the top of the viewport
    const placeBelow = rect.top < 140;
    this._placement = placeBelow ? "below" : "above";
    this._popoverLeft = Math.round(clampedX);
    this._popoverTop = Math.round(placeBelow ? rect.bottom + 8 : rect.top - 8);
  }

  private _handleOutsideClick = (e: MouseEvent): void => {
    if (!this._isPinned) return;
    if (!e.composedPath().includes(this)) {
      this._isPinned = false;
      this._isHovered = false;
      this._isFocused = false;
    }
  };

  private _handleDocumentKeyDown = (e: KeyboardEvent): void => {
    if (this._isOpen && e.key === "Escape") {
      this._isPinned = false;
      this._isHovered = false;
      this._isFocused = false;
    }
  };

  private _getSeverity(): "error" | "warning" | "none" {
    if (this.warnings.length === 0) return "none";
    if (this.warnings.some((w) => w.type === "error")) return "error";
    return "warning";
  }

  private _getIcon(): string {
    const severity = this._getSeverity();
    return severity === "error" ? "icon-delete" : "icon-alert";
  }

  private _handleMouseEnter(): void {
    this._updatePopoverPosition();
    this._isHovered = true;
  }

  private _handleMouseLeave(): void {
    this._isHovered = false;
  }

  private _handleFocus(): void {
    this._updatePopoverPosition();
    this._isFocused = true;
  }

  private _handleClick(e: Event): void {
    e.stopPropagation();
    this._updatePopoverPosition();
    this._isPinned = !this._isPinned;
    if (!this._isPinned) {
      this._isHovered = false;
      this._isFocused = false;
    }
  }

  private _handleKeyDown(e: KeyboardEvent): void {
    if (e.key === "Escape") {
      e.stopPropagation();
      this._isPinned = false;
      this._isHovered = false;
      this._isFocused = false;
    }
  }

  private _handleBlur(e: FocusEvent): void {
    const nextFocused = e.relatedTarget as Node | null;
    const stillInside =
      Boolean(nextFocused) &&
      (this.contains(nextFocused) || Boolean(this.shadowRoot?.contains(nextFocused)));
    if (!stillInside) {
      this._isFocused = false;
      this._isPinned = false;
    }
  }

  private _renderPopover(): unknown {
    if (!this._isOpen || this.warnings.length === 0) return nothing;

    const style = `top: ${this._popoverTop}px; left: ${this._popoverLeft}px;`;
    return html`
      <div
        id=${this.#popoverId}
        class="popover placement-${this._placement}"
        style=${style}
        role="tooltip"
        @click=${(e: Event) => e.stopPropagation()}>
        <div class="popover-arrow"></div>
        <div class="popover-content">
          <ul class="warning-list">
            ${this.warnings.map(
              (warning) => html`
                <li class="warning-item ${warning.type}">
                  <uui-icon name="${warning.type === "error" ? "icon-delete" : "icon-alert"}"></uui-icon>
                  <span>${warning.message}</span>
                </li>
              `
            )}
          </ul>
        </div>
      </div>
    `;
  }

  override render() {
    const severity = this._getSeverity();

    if (severity === "none") return nothing;

    const triggerAriaLabel =
      this.warnings.length === 1
        ? localizeTerm(this, "merchelloShared_issueCountSingular", "%0% issue", this.warnings.length)
        : localizeTerm(this, "merchelloShared_issueCountPlural", "%0% issues", this.warnings.length);

    return html`
      <div
        class="popover-wrapper"
        @mouseenter=${this._handleMouseEnter}
        @mouseleave=${this._handleMouseLeave}>
        <button
          type="button"
          class="warning-trigger ${severity}"
          aria-label=${triggerAriaLabel}
          aria-expanded="${this._isOpen ? "true" : "false"}"
          aria-describedby=${this._isOpen ? this.#popoverId : nothing}
          @click=${this._handleClick}
          @focus=${this._handleFocus}
          @keydown=${this._handleKeyDown}
          @blur=${this._handleBlur}>
          <uui-icon name="${this._getIcon()}"></uui-icon>
        </button>
        ${this._renderPopover()}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: inline-block;
      position: relative;
    }

    .popover-wrapper {
      display: inline-flex;
      position: relative;
    }

    .warning-trigger {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      width: 24px;
      height: 24px;
      padding: 0;
      border: 0;
      border-radius: 50%;
      cursor: pointer;
      position: relative;
      transition: transform 0.15s ease;
    }

    .warning-trigger:hover {
      transform: scale(1.1);
    }

    .warning-trigger:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
    }

    .warning-trigger.error {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .warning-trigger.warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .warning-trigger uui-icon {
      font-size: 0.875rem;
    }

    .popover {
      position: fixed;
      z-index: 9999;
      min-width: 220px;
      max-width: 300px;
      pointer-events: auto;
    }

    .popover.placement-above {
      transform: translate(-50%, -100%);
    }

    .popover.placement-below {
      transform: translate(-50%, 0);
    }

    .popover-arrow {
      position: absolute;
      inset-inline-start: 50%;
      transform: translateX(-50%);
      width: 0;
      height: 0;
      border-inline-start: 6px solid transparent;
      border-inline-end: 6px solid transparent;
    }

    .popover.placement-above .popover-arrow {
      bottom: -6px;
      border-top: 6px solid var(--uui-color-surface);
    }

    .popover.placement-below .popover-arrow {
      top: -6px;
      border-bottom: 6px solid var(--uui-color-surface);
    }

    .popover-content {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-3);
      padding: var(--uui-size-space-3);
    }

    .warning-list {
      list-style: none;
      margin: 0;
      padding: 0;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .warning-item {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      font-size: 0.8125rem;
      line-height: 1.4;
    }

    .warning-item uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
    }

    .warning-item.error uui-icon {
      color: var(--uui-color-danger);
    }

    .warning-item.warning uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .warning-item span {
      color: var(--uui-color-text);
    }
  `;
}

export default MerchelloWarningPopoverElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-warning-popover": MerchelloWarningPopoverElement;
  }
}
