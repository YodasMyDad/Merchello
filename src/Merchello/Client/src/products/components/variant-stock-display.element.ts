import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import type { VariantWarehouseStockDto } from "@products/types/product.types.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

export interface StockSettingsChangeDetail {
  warehouseId: string;
  stock?: number;
  reorderPoint?: number | null;
  trackStock?: boolean;
  allowBackorder?: boolean;
  backorderLimit?: number | null;
  clearBackorderLimit?: boolean;
}

export interface StockValidationChangeDetail {
  isValid: boolean;
  errors: Record<string, string>;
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
  @state() private _backorderLimitDrafts: Record<string, string> = {};
  @state() private _backorderLimitErrors: Record<string, string> = {};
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

  public get hasValidationErrors(): boolean {
    return Object.keys(this._backorderLimitErrors).length > 0;
  }

  private _emitValidationChange(errors: Record<string, string>): void {
    this.dispatchEvent(
      new CustomEvent<StockValidationChangeDetail>("stock-validation-change", {
        detail: {
          isValid: Object.keys(errors).length === 0,
          errors: { ...errors },
        },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _handleTrackStockChange(warehouseId: string, trackStock: boolean): void {
    if (!trackStock && (this._backorderLimitDrafts[warehouseId] !== undefined || this._backorderLimitErrors[warehouseId])) {
      const nextDrafts = { ...this._backorderLimitDrafts };
      const nextErrors = { ...this._backorderLimitErrors };
      delete nextDrafts[warehouseId];
      delete nextErrors[warehouseId];
      this._backorderLimitDrafts = nextDrafts;
      this._backorderLimitErrors = nextErrors;
      this._emitValidationChange(nextErrors);
    }
    this._emitChange({ warehouseId, trackStock });
  }

  private _handleAllowBackorderChange(warehouseId: string, allowBackorder: boolean): void {
    if (!allowBackorder) {
      const nextDrafts = { ...this._backorderLimitDrafts };
      const nextErrors = { ...this._backorderLimitErrors };
      delete nextDrafts[warehouseId];
      delete nextErrors[warehouseId];
      this._backorderLimitDrafts = nextDrafts;
      this._backorderLimitErrors = nextErrors;
      this._emitValidationChange(nextErrors);
    }
    this._emitChange({ warehouseId, allowBackorder });
  }

  private _handleBackorderLimitChange(warehouseId: string, value: string): void {
    const trimmed = value.trim();
    const nextDrafts = { ...this._backorderLimitDrafts };
    const nextErrors = { ...this._backorderLimitErrors };

    if (trimmed === "") {
      delete nextDrafts[warehouseId];
      delete nextErrors[warehouseId];
      this._backorderLimitDrafts = nextDrafts;
      this._backorderLimitErrors = nextErrors;
      this._emitValidationChange(nextErrors);
      this._emitChange({ warehouseId, backorderLimit: null, clearBackorderLimit: true });
      return;
    }

    if (!/^\d+$/.test(trimmed)) {
      nextDrafts[warehouseId] = value;
      nextErrors[warehouseId] = localizeTerm(
        this,
        "merchelloProducts_backorderLimitMinError",
        "Enter a whole number of 1 or greater, or leave blank for unlimited.",
      );
      this._backorderLimitDrafts = nextDrafts;
      this._backorderLimitErrors = nextErrors;
      this._emitValidationChange(nextErrors);
      return;
    }

    const parsed = Number.parseInt(trimmed, 10);
    if (parsed < 1) {
      nextDrafts[warehouseId] = value;
      nextErrors[warehouseId] = localizeTerm(
        this,
        "merchelloProducts_backorderLimitMinError",
        "Enter a whole number of 1 or greater, or leave blank for unlimited.",
      );
      this._backorderLimitDrafts = nextDrafts;
      this._backorderLimitErrors = nextErrors;
      this._emitValidationChange(nextErrors);
      return;
    }

    delete nextDrafts[warehouseId];
    delete nextErrors[warehouseId];
    this._backorderLimitDrafts = nextDrafts;
    this._backorderLimitErrors = nextErrors;
    this._emitValidationChange(nextErrors);
    this._emitChange({ warehouseId, backorderLimit: parsed, clearBackorderLimit: false });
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
        <uui-box headline=${localizeTerm(this, "merchelloProducts_inventory", "Inventory")}>
          <div class="empty-state">
            <uui-icon name="icon-box"></uui-icon>
            <p>
              ${localizeTerm(
                this,
                "merchelloProducts_noShippingLocationConfigured",
                "No shipping location configured yet",
              )}
            </p>
            <p class="hint">
              ${localizeTerm(
                this,
                "merchelloProducts_configureShippingLocationHint",
                "Configure your store shipping location under Shipping to track inventory.",
              )}
            </p>
          </div>
        </uui-box>
      `;
    }

    const liveAvailable = Math.max(0, primary.stock - primary.reservedStock);
    const liveReserved = primary.reservedStock;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloProducts_inventory", "Inventory")}>
        <umb-property-layout
          label=${localizeTerm(this, "merchelloProducts_trackInventory", "Track Inventory")}
          description=${localizeTerm(
            this,
            "merchelloProducts_trackInventoryDescription",
            "Turn off for unlimited availability (e.g., made-to-order or services).",
          )}>
          <div slot="editor">
            <uui-toggle
              label=${localizeTerm(this, "merchelloProducts_trackInventory", "Track Inventory")}
              .checked=${primary.trackStock}
              @change=${(e: Event) => this._handleTrackStockChange(primary.warehouseId, (e.target as HTMLInputElement).checked)}>
              <uui-visually-hidden>
                ${localizeTerm(this, "merchelloProducts_trackInventory", "Track Inventory")}
              </uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        ${primary.trackStock
          ? html`
              <umb-property-layout
                label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
                description=${liveReserved > 0
                  ? localizeTerm(
                      this,
                      "merchelloProducts_availableWithReservedDescription",
                      "%0% available for purchase (%1% currently reserved in open orders).",
                      liveAvailable,
                      liveReserved,
                    )
                  : localizeTerm(
                      this,
                      "merchelloProducts_totalStockOnHandDescription",
                      "Total stock on hand available to sell.",
                    )}>
                <div slot="editor" class="simple-stock-row">
                  <uui-input
                    label=${localizeTerm(this, "merchelloProducts_quantityOnHand", "Quantity on hand")}
                    type="number"
                    min="0"
                    class="stock-input"
                    .value=${String(primary.stock)}
                    @change=${(e: Event) => this._handleStockChange(primary.warehouseId, (e.target as HTMLInputElement).value)}>
                  </uui-input>
                  ${liveReserved > 0
                    ? html`<uui-tag look="secondary">
                        ${localizeTerm(this, "merchelloProducts_reservedCount", "%0% reserved", liveReserved)}
                      </uui-tag>`
                    : nothing}
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(this, "merchelloProducts_lowStockAlert", "Low Stock Alert")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_lowStockAlertDescription",
                  "Optional threshold for low-stock warnings (leave blank to use the store default).",
                )}>
                <div slot="editor">
                  <uui-input
                    label=${localizeTerm(this, "merchelloProducts_lowStockAlertThreshold", "Low stock alert threshold")}
                    type="number"
                    min="0"
                    class="stock-input"
                    placeholder=${localizeTerm(this, "merchelloProducts_storeDefault", "Store default")}
                    .value=${primary.reorderPoint != null ? String(primary.reorderPoint) : ""}
                    @change=${(e: Event) => this._handleReorderPointChange(primary.warehouseId, (e.target as HTMLInputElement).value)}>
                  </uui-input>
                </div>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(this, "merchelloProducts_allowBackorders", "Allow Backorders")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_allowBackordersDescription",
                  "Continue accepting orders when stock reaches 0. Backordered orders are queued as Awaiting Stock and automatically promoted in FIFO order upon restock.",
                )}>
                <div slot="editor" class="simple-stock-row">
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloProducts_allowBackorders", "Allow Backorders")}
                    .checked=${primary.allowBackorder ?? false}
                    @change=${(e: Event) =>
                      this._handleAllowBackorderChange(primary.warehouseId, (e.target as HTMLInputElement).checked)}>
                    <uui-visually-hidden>
                      ${localizeTerm(this, "merchelloProducts_allowBackorders", "Allow Backorders")}
                    </uui-visually-hidden>
                  </uui-toggle>
                  ${(primary.backorderedQuantity ?? 0) > 0
                    ? html`<span class="badge badge-warning">
                        ${localizeTerm(
                          this,
                          "merchelloProducts_backorderedUnitsCount",
                          "%0% backordered",
                          primary.backorderedQuantity ?? 0,
                        )}
                      </span>`
                    : nothing}
                </div>
              </umb-property-layout>

              ${primary.allowBackorder
                ? html`
                    <umb-property-layout
                      label=${localizeTerm(this, "merchelloProducts_backorderLimit", "Backorder Limit")}
                      description=${localizeTerm(
                        this,
                        "merchelloProducts_backorderLimitDescription",
                        "Maximum units allowed beyond 0 stock. Leave blank for unlimited backorders.",
                      )}>
                      <div slot="editor" class="limit-editor">
                        <uui-input
                          label=${localizeTerm(this, "merchelloProducts_backorderLimit", "Backorder Limit")}
                          type="number"
                          min="1"
                          step="1"
                          class="stock-input"
                          ?error=${Boolean(this._backorderLimitErrors[primary.warehouseId])}
                          error-message=${this._backorderLimitErrors[primary.warehouseId] ?? ""}
                          placeholder=${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
                          .value=${this._backorderLimitDrafts[primary.warehouseId] ??
                            (primary.backorderLimit != null ? String(primary.backorderLimit) : "")}
                          @input=${(e: Event) =>
                            this._handleBackorderLimitChange(primary.warehouseId, (e.target as HTMLInputElement).value)}
                          @change=${(e: Event) =>
                            this._handleBackorderLimitChange(primary.warehouseId, (e.target as HTMLInputElement).value)}>
                        </uui-input>
                        ${this._backorderLimitErrors[primary.warehouseId]
                          ? html`<span class="field-error" role="alert">
                              ${this._backorderLimitErrors[primary.warehouseId]}
                            </span>`
                          : nothing}
                      </div>
                    </umb-property-layout>
                  `
                : nothing}
            `
          : html`
              <p class="untracked-hint">
                ${localizeTerm(
                  this,
                  "merchelloProducts_untrackedInventoryHint",
                  "Inventory is not being tracked for this item, so customers can always purchase it regardless of stock count.",
                )}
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
            <strong>${localizeTerm(this, "merchelloProducts_stockManagement", "Stock Management")}</strong>
            <p>
              ${localizeTerm(
                this,
                "merchelloProducts_stockManagementDescription",
                'Manage stock levels per warehouse. Set reorder points to receive alerts when stock runs low. Disable "Track Stock" for unlimited availability.',
              )}
            </p>
          </div>
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloProducts_warehouseStock", "Warehouse Stock")}>
        ${this.warehouseStock.length > 0
          ? html`
              <div class="stock-summary">
                <strong>${localizeTerm(this, "merchelloProducts_availableStockLabel", "Available Stock:")}</strong>
                ${totals.hasTracked
                  ? totals.available === 1
                    ? localizeTerm(this, "merchelloProducts_unitSingle", "1 unit")
                    : localizeTerm(this, "merchelloProducts_unitsPlural", "%0% units", totals.available)
                  : html`<span>
                      ${localizeTerm(this, "merchelloProducts_unlimitedNotTracked", "Unlimited (not tracked)")}
                    </span>`}
                ${totals.reserved > 0
                  ? html`<span class="reserved-info">
                      ${localizeTerm(this, "merchelloProducts_reservedCountParen", "(%0% reserved)", totals.reserved)}
                    </span>`
                  : ""}
              </div>
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloProducts_columnWarehouse", "Warehouse")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloProducts_columnOnHand", "On Hand")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloProducts_columnReserved", "Reserved")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloProducts_available", "Available")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloProducts_reorderPoint", "Reorder Point")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloProducts_trackStock", "Track Stock")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloProducts_allowBackorders", "Allow Backorders")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloProducts_backorderLimit", "Backorder Limit")}
                    </uui-table-head-cell>
                  </uui-table-head>
                  ${this.warehouseStock.map((ws) => {
                    const available = Math.max(0, ws.stock - ws.reservedStock);
                    const warehouseName = ws.warehouseName ?? "";
                    const trackStockLabel = localizeTerm(
                      this,
                      "merchelloProducts_trackStockForWarehouse",
                      "Track stock for %0%",
                      warehouseName,
                    );
                    return html`
                      <uui-table-row>
                        <uui-table-cell><strong>${ws.warehouseName}</strong></uui-table-cell>
                        <uui-table-cell>
                          <uui-input
                            label=${localizeTerm(
                              this,
                              "merchelloProducts_stockForWarehouse",
                              "Stock for %0%",
                              warehouseName,
                            )}
                            type="number"
                            min="0"
                            class="stock-input"
                            .value=${String(ws.stock)}
                            ?disabled=${!ws.trackStock}
                            @change=${(e: Event) => this._handleStockChange(ws.warehouseId, (e.target as HTMLInputElement).value)}>
                          </uui-input>
                        </uui-table-cell>
                        <uui-table-cell class="numeric-col">
                          ${ws.trackStock ? ws.reservedStock : "-"}
                        </uui-table-cell>
                        <uui-table-cell class="numeric-col">
                          ${ws.trackStock
                            ? html`<strong>${available}</strong>`
                            : html`<span class="untracked-cell">
                                ${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
                              </span>`}
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-input
                            label=${localizeTerm(
                              this,
                              "merchelloProducts_reorderPointForWarehouse",
                              "Reorder point for %0%",
                              warehouseName,
                            )}
                            type="number"
                            min="0"
                            class="stock-input"
                            placeholder=${localizeTerm(this, "merchelloProducts_notSet", "Not set")}
                            .value=${ws.reorderPoint != null ? String(ws.reorderPoint) : ""}
                            ?disabled=${!ws.trackStock}
                            @change=${(e: Event) => this._handleReorderPointChange(ws.warehouseId, (e.target as HTMLInputElement).value)}>
                          </uui-input>
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-toggle
                            label=${trackStockLabel}
                            .checked=${ws.trackStock}
                            @change=${(e: Event) => this._handleTrackStockChange(ws.warehouseId, (e.target as HTMLInputElement).checked)}>
                            <uui-visually-hidden>${trackStockLabel}</uui-visually-hidden>
                          </uui-toggle>
                        </uui-table-cell>
                        <uui-table-cell>
                          <div class="backorder-cell">
                            <uui-toggle
                              label=${localizeTerm(
                                this,
                                "merchelloProducts_allowBackorderForWarehouse",
                                "Allow backorders for %0%",
                                warehouseName,
                              )}
                              .checked=${ws.allowBackorder ?? false}
                              ?disabled=${!ws.trackStock}
                              @change=${(e: Event) =>
                                this._handleAllowBackorderChange(ws.warehouseId, (e.target as HTMLInputElement).checked)}>
                              <uui-visually-hidden>
                                ${localizeTerm(
                                  this,
                                  "merchelloProducts_allowBackorderForWarehouse",
                                  "Allow backorders for %0%",
                                  warehouseName,
                                )}
                              </uui-visually-hidden>
                            </uui-toggle>
                            ${(ws.backorderedQuantity ?? 0) > 0
                              ? html`<span class="backordered-pill">
                                  ${localizeTerm(
                                    this,
                                    "merchelloProducts_backorderedUnitsCount",
                                    "%0% backordered",
                                    ws.backorderedQuantity ?? 0,
                                  )}
                                </span>`
                              : nothing}
                          </div>
                        </uui-table-cell>
                        <uui-table-cell>
                          <div class="limit-editor">
                            <uui-input
                              label=${localizeTerm(
                                this,
                                "merchelloProducts_backorderLimitForWarehouse",
                                "Backorder limit for %0%",
                                warehouseName,
                              )}
                              type="number"
                              min="1"
                              step="1"
                              class="stock-input"
                              ?error=${Boolean(this._backorderLimitErrors[ws.warehouseId])}
                              error-message=${this._backorderLimitErrors[ws.warehouseId] ?? ""}
                              placeholder=${localizeTerm(this, "merchelloCommon_unlimited", "Unlimited")}
                              .value=${this._backorderLimitDrafts[ws.warehouseId] ??
                                (ws.backorderLimit != null ? String(ws.backorderLimit) : "")}
                              ?disabled=${!ws.trackStock || !(ws.allowBackorder ?? false)}
                              @input=${(e: Event) =>
                                this._handleBackorderLimitChange(ws.warehouseId, (e.target as HTMLInputElement).value)}
                              @change=${(e: Event) =>
                                this._handleBackorderLimitChange(ws.warehouseId, (e.target as HTMLInputElement).value)}>
                            </uui-input>
                            ${this._backorderLimitErrors[ws.warehouseId]
                              ? html`<span class="field-error" role="alert">
                                  ${this._backorderLimitErrors[ws.warehouseId]}
                                </span>`
                              : nothing}
                          </div>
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
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloProducts_noWarehousesAssigned",
                    "No warehouses assigned to this product",
                  )}
                </p>
                <p class="hint">
                  ${localizeTerm(
                    this,
                    "merchelloProducts_assignWarehousesInParentHint",
                    "Assign warehouses in the Details tab of the parent product",
                  )}
                </p>
              </div>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    merchelloTableStyles,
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
        border-inline-start: 4px solid var(--uui-color-interactive);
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
        margin-inline-start: var(--uui-size-space-2);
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

      .stock-input {
        width: 120px;
      }

      .limit-editor {
        display: flex;
        flex-direction: column;
        gap: 4px;
      }

      .field-error {
        font-size: 0.75rem;
        color: var(--uui-color-danger-standalone, #b91c1c);
      }

      .untracked-cell {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      uui-table-cell uui-toggle {
        margin: 0;
      }

      .backorder-cell {
        display: flex;
        flex-direction: column;
        gap: 4px;
      }

      .backordered-pill {
        font-size: 0.75rem;
        font-weight: 600;
        color: var(--merchello-color-warning-status-background, #8a6500);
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
