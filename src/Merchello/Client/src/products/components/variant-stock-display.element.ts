import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import type { VariantWarehouseStockDto } from "@products/types/product.types.js";

export interface StockSettingsChangeDetail {
  warehouseId: string;
  stock?: number;
  reorderPoint?: number | null;
  trackStock?: boolean;
}

/**
 * Shared component for displaying and editing variant stock settings.
 * Renders a clean single-location Inventory card in Simple Mode, and a
 * multi-warehouse stock table in Enterprise / Advanced Mode.
 *
 * @fires stock-settings-change - Fired when any stock setting changes
 */
@customElement("merchello-variant-stock-display")
export class MerchelloVariantStockDisplayElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) warehouseStock: VariantWarehouseStockDto[] = [];
  /** Pre-calculated total available stock from the backend DTO */
  @property({ type: Number }) totalAvailableStock: number = 0;
  /** Pre-calculated total reserved stock from the backend DTO */
  @property({ type: Number }) totalReservedStock: number = 0;

  @state() private _isSimpleMode = isSimpleMode();
  #unsubscribeStoreSettings?: () => void;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._isSimpleMode = settings.isSimpleMode;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
  }

  private _emitChange(detail: StockSettingsChangeDetail): void {
    this.dispatchEvent(
      new CustomEvent("stock-settings-change", {
        detail,
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleStockChange(warehouseId: string, value: string): void {
    const stock = parseInt(value, 10);
    if (!isNaN(stock) && stock >= 0) {
      this._emitChange({ warehouseId, stock });
    }
  }

  private _handleReorderPointChange(warehouseId: string, value: string): void {
    const reorderPoint = value === "" ? null : parseInt(value, 10);
    if (reorderPoint === null || (!isNaN(reorderPoint) && reorderPoint >= 0)) {
      this._emitChange({ warehouseId, reorderPoint });
    }
  }

  private _handleTrackStockChange(warehouseId: string, trackStock: boolean): void {
    this._emitChange({ warehouseId, trackStock });
  }

  private _getLiveTotals(): { available: number; reserved: number; hasTracked: boolean } {
    if (this.warehouseStock.length === 0) {
      return {
        available: this.totalAvailableStock,
        reserved: this.totalReservedStock,
        hasTracked: false,
      };
    }

    let available = 0;
    let reserved = 0;
    let hasTracked = false;
    for (const ws of this.warehouseStock) {
      if (ws.trackStock) {
        hasTracked = true;
        available += Math.max(0, ws.stock - ws.reservedStock);
        reserved += ws.reservedStock;
      }
    }
    return { available, reserved, hasTracked };
  }

  private _renderSimpleInventory() {
    const primary = this.warehouseStock[0];

    if (!primary) {
      return html`
        <uui-box headline="Inventory">
          <div class="empty-state">
            <uui-icon name="icon-box"></uui-icon>
            <p>No shipping location configured yet</p>
            <p class="hint">Configure your store shipping location under Shipping to track inventory.</p>
          </div>
        </uui-box>
      `;
    }

    const liveAvailable = Math.max(0, primary.stock - primary.reservedStock);
    const liveReserved = primary.reservedStock;

    return html`
      <uui-box headline="Inventory">
        <umb-property-layout
          label="Track Inventory"
          description="Turn off for unlimited availability (e.g., made-to-order or services).">
          <div slot="editor">
            <uui-toggle
              label="Track inventory"
              .checked=${primary.trackStock}
              @change=${(e: Event) => this._handleTrackStockChange(primary.warehouseId, (e.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>Track inventory</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        ${primary.trackStock
          ? html`
              <umb-property-layout
                label="Quantity"
                description=${liveReserved > 0
                  ? `${liveAvailable} available for purchase (${liveReserved} currently reserved in open orders).`
                  : "Total stock on hand available to sell."}>
                <div slot="editor" class="simple-stock-row">
                  <uui-input
                    label="Quantity on hand"
                    type="number"
                    min="0"
                    class="stock-input"
                    .value=${String(primary.stock)}
                    @change=${(e: Event) => this._handleStockChange(primary.warehouseId, (e.target as HTMLInputElement).value)}>
                  </uui-input>
                  ${liveReserved > 0
                    ? html`<uui-tag look="secondary">${liveReserved} reserved</uui-tag>`
                    : nothing}
                </div>
              </umb-property-layout>

              <umb-property-layout
                label="Low Stock Alert"
                description="Optional threshold for low-stock warnings (leave blank to use the store default).">
                <div slot="editor">
                  <uui-input
                    label="Low stock alert threshold"
                    type="number"
                    min="0"
                    class="stock-input"
                    placeholder="Store default"
                    .value=${primary.reorderPoint != null ? String(primary.reorderPoint) : ""}
                    @change=${(e: Event) => this._handleReorderPointChange(primary.warehouseId, (e.target as HTMLInputElement).value)}>
                  </uui-input>
                </div>
              </umb-property-layout>
            `
          : html`
              <p class="untracked-hint">
                Inventory is not being tracked for this item, so customers can always purchase it regardless of stock count.
              </p>
            `}
      </uui-box>
    `;
  }

  override render() {
    if (this._isSimpleMode && this.warehouseStock.length <= 1) {
      return this._renderSimpleInventory();
    }

    const totals = this._getLiveTotals();

    return html`
      <uui-box class="info-banner">
        <div class="info-content">
          <uui-icon name="icon-info"></uui-icon>
          <div>
            <strong>Stock Management</strong>
            <p>Manage stock levels per warehouse. Set reorder points to receive alerts when stock runs low. Disable "Track Stock" for unlimited availability.</p>
          </div>
        </div>
      </uui-box>

      <uui-box headline="Warehouse Stock">
        ${this.warehouseStock.length > 0
          ? html`
              <div class="stock-summary">
                <strong>Available Stock:</strong>
                ${totals.hasTracked
                  ? html`${totals.available} ${totals.available === 1 ? "unit" : "units"}`
                  : html`<span>Unlimited (not tracked)</span>`}
                ${totals.reserved > 0 ? html`<span class="reserved-info">(${totals.reserved} reserved)</span>` : ""}
              </div>
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Warehouse</uui-table-head-cell>
                    <uui-table-head-cell>On Hand</uui-table-head-cell>
                    <uui-table-head-cell>Reserved</uui-table-head-cell>
                    <uui-table-head-cell>Available</uui-table-head-cell>
                    <uui-table-head-cell>Reorder Point</uui-table-head-cell>
                    <uui-table-head-cell>Track Stock</uui-table-head-cell>
                  </uui-table-head>
                  ${this.warehouseStock.map((ws) => {
                    const available = Math.max(0, ws.stock - ws.reservedStock);
                    return html`
                      <uui-table-row>
                        <uui-table-cell><strong>${ws.warehouseName}</strong></uui-table-cell>
                        <uui-table-cell>
                          <uui-input
                            label="Stock for ${ws.warehouseName}"
                            type="number"
                            min="0"
                            class="stock-input"
                            .value=${String(ws.stock)}
                            ?disabled=${!ws.trackStock}
                            @change=${(e: Event) => this._handleStockChange(ws.warehouseId, (e.target as HTMLInputElement).value)}>
                          </uui-input>
                        </uui-table-cell>
                        <uui-table-cell class="numeric-cell">
                          ${ws.trackStock ? ws.reservedStock : "-"}
                        </uui-table-cell>
                        <uui-table-cell class="numeric-cell">
                          ${ws.trackStock ? html`<strong>${available}</strong>` : html`<span class="untracked-cell">Unlimited</span>`}
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-input
                            label="Reorder point for ${ws.warehouseName}"
                            type="number"
                            min="0"
                            class="stock-input"
                            placeholder="Not set"
                            .value=${ws.reorderPoint != null ? String(ws.reorderPoint) : ""}
                            ?disabled=${!ws.trackStock}
                            @change=${(e: Event) => this._handleReorderPointChange(ws.warehouseId, (e.target as HTMLInputElement).value)}>
                          </uui-input>
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-toggle
                            label=${`Track stock for ${ws.warehouseName}`}
                            .checked=${ws.trackStock}
                            @change=${(e: Event) => this._handleTrackStockChange(ws.warehouseId, (e.target as HTMLInputElement).checked)}>
                            <uui-visually-hidden>Track stock for ${ws.warehouseName}</uui-visually-hidden>
                          </uui-toggle>
                        </uui-table-cell>
                      </uui-table-row>
                    `;
                  })}
                </uui-table>
              </div>
            `
          : html`
              <div class="empty-state">
                <uui-icon name="icon-box"></uui-icon>
                <p>No warehouses assigned to this product</p>
                <p class="hint">Assign warehouses in the Details tab of the parent product</p>
              </div>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: contents;
      }

      uui-box {
        --uui-box-default-padding: var(--uui-size-space-5);
      }

      uui-box + uui-box {
        margin-top: var(--uui-size-space-5);
      }

      .info-banner {
        background: var(--uui-color-surface-alt);
        border-left: 4px solid var(--uui-color-interactive);
      }

      .info-content {
        display: flex;
        gap: var(--uui-size-space-4);
        align-items: flex-start;
      }

      .info-content uui-icon {
        font-size: 24px;
        color: var(--uui-color-interactive);
        flex-shrink: 0;
      }

      .info-content p {
        margin: var(--uui-size-space-2) 0 0;
        color: var(--uui-color-text-alt);
      }

      .stock-summary {
        margin-bottom: var(--uui-size-space-4);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .reserved-info {
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
        margin-left: var(--uui-size-space-2);
      }

      .simple-stock-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .untracked-hint {
        margin: var(--uui-size-space-3) 0 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .table-container {
        overflow-x: auto;
      }

      .stock-input {
        width: 120px;
      }

      .numeric-cell {
        font-variant-numeric: tabular-nums;
      }

      .untracked-cell {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      uui-table-cell uui-toggle {
        margin: 0;
      }

      .empty-state {
        text-align: center;
        padding: var(--uui-size-space-6);
        color: var(--uui-color-text-alt);
      }

      .empty-state uui-icon {
        font-size: 48px;
        opacity: 0.5;
      }

      .empty-state p {
        margin: var(--uui-size-space-3) 0 0;
      }

      .empty-state .hint {
        font-size: 0.875rem;
        opacity: 0.8;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-variant-stock-display": MerchelloVariantStockDisplayElement;
  }
}
