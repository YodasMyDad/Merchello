import { LitElement, css, customElement, html, nothing, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { OrderHoldDto } from "@orders/types/order.types.js";
import { describeHoldSource, describeHoldWarning } from "@orders/utils/order-hold.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { formatDateTime } from "@shared/utils/formatting.js";

/**
 * Shows why an order is on hold, and offers to release it.
 * @fires release-hold - When staff press "Release hold".
 */
@customElement("merchello-order-hold-panel")
export class MerchelloOrderHoldPanelElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false }) hold?: OrderHoldDto;
  @property({ type: Boolean }) canRelease = false;

  override focus(): void {
    this.renderRoot.querySelector<HTMLElement>("uui-button")?.focus();
  }

  private _handleRelease(): void {
    this.dispatchEvent(new CustomEvent("release-hold"));
  }

  override render(): unknown {
    const hold = this.hold;
    if (!hold) return nothing;

    const releaseLabel = localizeTerm(this, "merchelloOrders_releaseHold", "Release hold");
    return html`
      <section aria-labelledby="hold-title">
        <uui-icon name="icon-pause" aria-hidden="true"></uui-icon>
        <div class="details">
          <strong id="hold-title">${localizeTerm(this, "merchelloOrders_holdTitle", "This order is on hold")}</strong>
          <p>${describeHoldSource(this, hold)}</p>
          ${hold.reason
            ? html`<p class="reason">${localizeTerm(this, "merchelloOrders_holdReason", "Reason: %0%", hold.reason)}</p>`
            : nothing}
          ${hold.placedAtUtc
            ? html`<p>${localizeTerm(this, "merchelloOrders_holdSince", "On hold since %0%", formatDateTime(hold.placedAtUtc))}</p>`
            : nothing}
          ${hold.warnings.length > 0
            ? html`
                <p>${localizeTerm(this, "merchelloOrders_holdWarningsTitle", "Check this before you release it:")}</p>
                <ul>
                  ${hold.warnings.map((warning) => html`<li>${describeHoldWarning(this, warning)}</li>`)}
                </ul>
              `
            : nothing}
        </div>
        ${this.canRelease
          ? html`
              <uui-button look="primary" label=${releaseLabel} @click=${this._handleRelease}>${releaseLabel}</uui-button>
            `
          : nothing}
      </section>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    section {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      font-size: 0.875rem;
    }

    uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .details {
      flex: 1 1 16rem;
      min-width: 0;
    }

    .reason {
      overflow-wrap: anywhere;
      white-space: pre-line;
    }

    p,
    ul {
      margin: var(--uui-size-space-1) 0 0;
    }

    ul {
      padding-inline-start: var(--uui-size-space-5);
    }
  `;
}

export default MerchelloOrderHoldPanelElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-order-hold-panel": MerchelloOrderHoldPanelElement;
  }
}
