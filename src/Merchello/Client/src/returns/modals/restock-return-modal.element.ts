import { html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { WarehouseDto } from "@shipping/types/shipping.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  RestockReturnModalData,
  RestockReturnModalValue,
} from "@returns/modals/restock-return-modal.token.js";

interface RestockLineSelection {
  quantityRaw: string;
  warehouseId: string;
}

@customElement("merchello-restock-return-modal")
export class MerchelloRestockReturnModalElement extends UmbModalBaseElement<
  RestockReturnModalData,
  RestockReturnModalValue
> {
  @state() private _warehouses: WarehouseDto[] = [];
  @state() private _lines: Record<string, RestockLineSelection> = {};
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _warehouseLoadError: string | null = null;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    void this._initialize();
  }

  private async _initialize(): Promise<void> {
    this._isLoading = true;
    this._warehouseLoadError = null;
    const { data, error } = await MerchelloApi.getWarehouses();
    if (!this.isConnected) return;

    if (error) {
      this._warehouseLoadError =
        error.message ||
        localizeTerm(this, "merchelloReturns_failedToLoadWarehouses", "Unable to load warehouses.");
    }
    this._warehouses = data ?? [];
    const fallbackWarehouseId = this._warehouses[0]?.id ?? "";

    const ret = this.data?.returnData;
    const next: Record<string, RestockLineSelection> = {};
    if (ret) {
      for (const li of ret.lineItems) {
        if (!li.canRestock) continue;
        const remaining = Math.max(0, li.quantityReceived - li.quantityRestocked);
        next[li.id] = {
          quantityRaw: String(remaining),
          warehouseId: li.warehouseId || fallbackWarehouseId,
        };
      }
    }

    this._lines = next;
    this._isLoading = false;
  }

  private _updateLine(id: string, patch: Partial<RestockLineSelection>): void {
    const existing = this._lines[id];
    if (!existing) return;
    this._lines = {
      ...this._lines,
      [id]: { ...existing, ...patch },
    };
    this._errorMessage = null;
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const ret = this.data?.returnData;
    if (this._isSaving || !ret) return;

    const restockableItems = ret.lineItems.filter((li) => li.canRestock);
    const payloadLines = [];

    for (const li of restockableItems) {
      const sel = this._lines[li.id];
      if (!sel) continue;
      const remaining = Math.max(0, li.quantityReceived - li.quantityRestocked);
      const parsed = Number.parseInt(sel.quantityRaw.trim(), 10);
      const qty = Number.isFinite(parsed) ? Math.max(0, Math.min(remaining, parsed)) : 0;
      if (qty <= 0) continue;

      payloadLines.push({
        returnLineItemId: li.id,
        quantityToRestock: qty,
        warehouseId: sel.warehouseId || li.warehouseId || null,
      });
    }

    if (payloadLines.length === 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_restockSelectQtyError",
        "Enter a restock quantity greater than zero for at least one eligible item.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.restockReturnItems(ret.id, {
      lineItems: payloadLines,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToRestock", "Failed to restock returned items.");
      return;
    }

    this.value = { restocked: true, returnData: data };
    this.modalContext?.submit();
  }

  override render() {
    const ret = this.data?.returnData;
    const headline = ret
      ? localizeTerm(this, "merchelloReturns_restockReturnHeadline", "Restock Items — %0%", ret.rmaNumber)
      : localizeTerm(this, "merchelloReturns_restockItemsButton", "Restock Items");

    const restockableItems = ret ? ret.lineItems.filter((li) => li.canRestock) : [];

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._warehouseLoadError
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._warehouseLoadError}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._initialize()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : nothing}

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : restockableItems.length === 0
              ? html`
                  <uui-box>
                    <p class="empty-copy">
                      ${localizeTerm(
                        this,
                        "merchelloReturns_noRestockableItems",
                        "No eligible received items remain to restock.",
                      )}
                    </p>
                  </uui-box>
                `
              : html`
                  <uui-box
                    headline=${localizeTerm(
                      this,
                      "merchelloReturns_confirmInventoryReturnHeadline",
                      "Confirm Warehouse Inventory Reversal",
                    )}
                  >
                    <p class="intro">
                      ${localizeTerm(
                        this,
                        "merchelloReturns_restockModalIntro",
                        "Choose the quantity and destination warehouse for each resellable item to return to stock.",
                      )}
                    </p>
                    <uui-form>
                      <form id="restock-return-form" @submit=${this._handleSubmit}>
                        <div class="items-list">
                          ${restockableItems.map((li) => {
                            const remaining = Math.max(0, li.quantityReceived - li.quantityRestocked);
                            const sel = this._lines[li.id] ?? {
                              quantityRaw: String(remaining),
                              warehouseId: li.warehouseId ?? "",
                            };
                            const warehouseOptions = this._warehouses.map((w) => ({
                              name:
                                w.name ||
                                w.code ||
                                localizeTerm(this, "merchelloReturns_unnamedWarehouse", "Unnamed warehouse"),
                              value: w.id,
                              selected: w.id === sel.warehouseId,
                            }));
                            const qtyId = `restock-qty-${li.id}`;
                            const whId = `restock-wh-${li.id}`;

                            return html`
                              <div class="item-card">
                                <div class="item-head">
                                  <div>
                                    <strong>${li.name || li.sku}</strong>
                                    ${li.sku ? html`<span class="sku">${li.sku}</span>` : nothing}
                                  </div>
                                  <span class="remaining-badge">
                                    ${localizeTerm(
                                      this,
                                      "merchelloReturns_remainingToRestockBadge",
                                      "%0% remaining",
                                      remaining,
                                    )}
                                  </span>
                                </div>

                                <div class="item-grid">
                                  <uui-form-layout-item>
                                    <uui-label slot="label" for=${qtyId}>
                                      ${localizeTerm(this, "merchelloReturns_quantityToRestockLabel", "Qty to Restock")}
                                    </uui-label>
                                    <uui-input
                                      id=${qtyId}
                                      type="number"
                                      min="0"
                                      max=${String(remaining)}
                                      label=${localizeTerm(
                                        this,
                                        "merchelloReturns_quantityToRestockLabel",
                                        "Qty to Restock",
                                      )}
                                      .value=${sel.quantityRaw}
                                      @input=${(e: Event) =>
                                        this._updateLine(li.id, {
                                          quantityRaw: (e.target as HTMLInputElement).value,
                                        })}
                                      @blur=${() => {
                                        const parsed = Number.parseInt(sel.quantityRaw.trim(), 10);
                                        const clamped = Number.isFinite(parsed)
                                          ? Math.max(0, Math.min(remaining, parsed))
                                          : 0;
                                        this._updateLine(li.id, { quantityRaw: String(clamped) });
                                      }}
                                    ></uui-input>
                                  </uui-form-layout-item>

                                  ${warehouseOptions.length > 0
                                    ? html`
                                        <uui-form-layout-item>
                                          <uui-label slot="label" for=${whId}>
                                            ${localizeTerm(this, "merchelloCommon_warehouse", "Warehouse")}
                                          </uui-label>
                                          <uui-select
                                            id=${whId}
                                            label=${localizeTerm(this, "merchelloCommon_warehouse", "Warehouse")}
                                            .options=${warehouseOptions}
                                            @change=${(e: Event) =>
                                              this._updateLine(li.id, {
                                                warehouseId: (e.target as HTMLSelectElement).value,
                                              })}
                                          ></uui-select>
                                        </uui-form-layout-item>
                                      `
                                    : nothing}
                                </div>
                              </div>
                            `;
                          })}
                        </div>
                      </form>
                    </uui-form>
                  </uui-box>
                `}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => this.modalContext?.reject()}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="restock-return-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloReturns_confirmRestockButton", "Confirm Restock")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isLoading || this._isSaving || restockableItems.length === 0}
          >
            ${localizeTerm(this, "merchelloReturns_confirmRestockButton", "Confirm Restock")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        --merchello-modal-min-width: 100%;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
      }

      .intro,
      .empty-copy {
        margin: 0 0 var(--uui-size-space-4) 0;
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        font-size: 0.875rem;
      }

      .items-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .item-card {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
      }

      .item-head {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-3);
      }

      .sku {
        display: block;
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
        font-family: var(--uui-font-monospace, monospace);
      }

      .remaining-badge {
        font-size: 0.78rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
        white-space: nowrap;
      }

      .item-grid {
        display: grid;
        grid-template-columns: 140px 1fr;
        gap: var(--uui-size-space-3);
      }

      @media (max-width: 600px) {
        .item-grid {
          grid-template-columns: 1fr;
        }
      }
    `,
  ];
}

export default MerchelloRestockReturnModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-restock-return-modal": MerchelloRestockReturnModalElement;
  }
}
