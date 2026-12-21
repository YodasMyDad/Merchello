import { LitElement, html, css } from "@umbraco-cms/backoffice/external/lit";
import { customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import "@inventory/components/inventory-list.element.js";

/**
 * Top-level Movement History workspace view (`pathname: "movements"`).
 * Renders `merchello-inventory-list` in movements mode so Stock Levels,
 * Movement History, and Back-in-Stock Waitlist share one clean workspace tab bar.
 */
@customElement("merchello-inventory-movements-list")
export class MerchelloInventoryMovementsListElement extends UmbElementMixin(LitElement) {
  override render() {
    return html`<merchello-inventory-list mode="movements"></merchello-inventory-list>`;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }
  `;
}

export default MerchelloInventoryMovementsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-inventory-movements-list": MerchelloInventoryMovementsListElement;
  }
}
