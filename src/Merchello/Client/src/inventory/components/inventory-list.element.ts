import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { getProductDetailHref, getVariantDetailHref } from "@shared/utils/navigation.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/pagination.element.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";
import type { SelectOption } from "@shared/types/index.js";
import {
  InventoryMovementType,
  type InventoryMovementDto,
  type WarehouseInventoryItemDto,
  type WarehouseListDto,
} from "@warehouses/types/warehouses.types.js";

type InventoryTab = "stock" | "movements";
type StockFilterValue = "all" | "in-stock" | "low-stock" | "out-of-stock" | "backordered" | "untracked";
type StockActionMode = "adjust" | "set" | "transfer";

@customElement("merchello-inventory-list")
export class MerchelloInventoryListElement extends UmbElementMixin(LitElement) {
  @state() private _activeTab: InventoryTab = "stock";
  @state() private _isSimpleMode = isSimpleMode();

  // Shared location data
  @state() private _warehouses: WarehouseListDto[] = [];

  // Stock tab state
  @state() private _items: WarehouseInventoryItemDto[] = [];
  @state() private _isLoadingStock = true;
  @state() private _stockError: string | null = null;
  @state() private _stockSearch = "";
  @state() private _selectedWarehouseId = "";
  @state() private _stockStatusFilter: StockFilterValue = "all";
  @state() private _stockPage = 1;
  @state() private _stockPageSize = 25;
  @state() private _stockTotalItems = 0;
  @state() private _stockTotalPages = 0;

  // Inline action panel state
  @state() private _activeAction: { mode: StockActionMode; item: WarehouseInventoryItemDto } | null = null;
  @state() private _quantityInput = "";
  @state() private _reasonPreset = "Restock received";
  @state() private _customReason = "";
  @state() private _transferDestinationId = "";
  @state() private _isSubmittingAction = false;

  // Movements tab state
  @state() private _movements: InventoryMovementDto[] = [];
  @state() private _isLoadingMovements = false;
  @state() private _movementsLoaded = false;
  @state() private _movementsError: string | null = null;
  @state() private _movementsSearch = "";
  @state() private _movementsWarehouseId = "";
  @state() private _movementsTypeFilter = "";
  @state() private _movementsPage = 1;
  @state() private _movementsPageSize = 25;
  @state() private _movementsTotalItems = 0;
  @state() private _movementsTotalPages = 0;

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #unsubscribeStoreSettings?: () => void;
  #stockSearchTimer?: ReturnType<typeof setTimeout>;
  #movementsSearchTimer?: ReturnType<typeof setTimeout>;

  #onStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this._selectedWarehouseId = "";
    this._movementsWarehouseId = "";
    this._stockPage = 1;
    this._movementsPage = 1;
    this._activeAction = null;
    void this._loadInitialData();
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._isSimpleMode = settings.isSimpleMode;
    });
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    void this._loadInitialData();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    if (this.#stockSearchTimer) clearTimeout(this.#stockSearchTimer);
    if (this.#movementsSearchTimer) clearTimeout(this.#movementsSearchTimer);
    this.#isConnected = false;
    super.disconnectedCallback();
  }

  private get _canEditStock(): boolean {
    return (
      this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite) ||
      this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
    );
  }

  private get _showLocationColumn(): boolean {
    return !this._isSimpleMode || this._warehouses.length > 1;
  }

  private get _canTransfer(): boolean {
    return !this._isSimpleMode && this._warehouses.length > 1 && this._canEditStock;
  }

  private async _loadInitialData(): Promise<void> {
    const { data: warehouses } = await MerchelloApi.getWarehousesList();
    if (!this.#isConnected) return;
    this._warehouses = warehouses ?? [];
    await this._loadStock();
    if (this._activeTab === "movements") {
      await this._loadMovements();
    }
  }

  private async _loadStock(): Promise<void> {
    this._isLoadingStock = true;
    this._stockError = null;

    const { data, error } = await MerchelloApi.getCrossLocationInventory({
      warehouseId: this._selectedWarehouseId || undefined,
      search: this._stockSearch.trim() || undefined,
      stockStatus: this._stockStatusFilter,
      page: this._stockPage,
      pageSize: this._stockPageSize,
    });

    if (!this.#isConnected) return;
    this._isLoadingStock = false;

    if (error) {
      this._stockError = error.message;
      return;
    }

    if (data) {
      this._items = data.items;
      this._stockTotalItems = data.totalItems;
      this._stockTotalPages = data.totalPages;
    }
  }

  private async _loadMovements(): Promise<void> {
    this._isLoadingMovements = true;
    this._movementsError = null;

    const parsedType = this._movementsTypeFilter !== "" ? Number(this._movementsTypeFilter) : undefined;
    const { data, error } = await MerchelloApi.getCrossLocationInventoryMovements({
      warehouseId: this._movementsWarehouseId || undefined,
      movementType: Number.isFinite(parsedType) ? parsedType : undefined,
      search: this._movementsSearch.trim() || undefined,
      page: this._movementsPage,
      pageSize: this._movementsPageSize,
    });

    if (!this.#isConnected) return;
    this._isLoadingMovements = false;
    this._movementsLoaded = true;

    if (error) {
      this._movementsError = error.message;
      return;
    }

    if (data) {
      this._movements = data.items;
      this._movementsTotalItems = data.totalItems;
      this._movementsTotalPages = data.totalPages;
    }
  }

  private _handleTabSelect(tab: InventoryTab): void {
    this._activeTab = tab;
    if (tab === "movements" && !this._movementsLoaded) {
      void this._loadMovements();
    }
  }

  private _handleStockSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    if (this.#stockSearchTimer) clearTimeout(this.#stockSearchTimer);
    this.#stockSearchTimer = setTimeout(() => {
      this._stockSearch = value;
      this._stockPage = 1;
      void this._loadStock();
    }, 300);
  }

  private _handleWarehouseFilterChange(e: Event): void {
    this._selectedWarehouseId = (e.target as HTMLSelectElement).value;
    this._stockPage = 1;
    void this._loadStock();
  }

  private _handleStatusFilterChange(e: Event): void {
    this._stockStatusFilter = ((e.target as HTMLSelectElement).value || "all") as StockFilterValue;
    this._stockPage = 1;
    void this._loadStock();
  }

  private _handleStockPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._stockPage = e.detail.page;
    void this._loadStock();
  }

  private _handleMovementsSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    if (this.#movementsSearchTimer) clearTimeout(this.#movementsSearchTimer);
    this.#movementsSearchTimer = setTimeout(() => {
      this._movementsSearch = value;
      this._movementsPage = 1;
      void this._loadMovements();
    }, 300);
  }

  private _handleMovementsWarehouseChange(e: Event): void {
    this._movementsWarehouseId = (e.target as HTMLSelectElement).value;
    this._movementsPage = 1;
    void this._loadMovements();
  }

  private _handleMovementsTypeChange(e: Event): void {
    this._movementsTypeFilter = (e.target as HTMLSelectElement).value;
    this._movementsPage = 1;
    void this._loadMovements();
  }

  private _handleMovementsPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._movementsPage = e.detail.page;
    void this._loadMovements();
  }

  private _openAction(mode: StockActionMode, item: WarehouseInventoryItemDto): void {
    this._activeAction = { mode, item };
    this._reasonPreset =
      mode === "transfer"
        ? "Warehouse transfer"
        : mode === "set"
          ? "Stock count correction"
          : "Restock received";
    this._customReason = "";
    if (mode === "set") {
      this._quantityInput = String(item.stock);
    } else if (mode === "transfer") {
      this._quantityInput = "1";
      const destinations = this._warehouses.filter((w) => w.id !== item.warehouseId);
      this._transferDestinationId = destinations[0]?.id ?? "";
    } else {
      this._quantityInput = "";
    }
  }

  private _closeAction(): void {
    this._activeAction = null;
    this._quantityInput = "";
    this._customReason = "";
  }

  private _resolveReasonText(): string | null {
    if (this._reasonPreset === "custom") {
      return this._customReason.trim() || null;
    }
    return this._customReason.trim()
      ? `${this._reasonPreset}: ${this._customReason.trim()}`
      : this._reasonPreset;
  }

  private async _submitAction(): Promise<void> {
    if (!this._activeAction) return;
    const { mode, item } = this._activeAction;
    const warehouseId = item.warehouseId;
    if (!warehouseId) return;

    this._isSubmittingAction = true;
    const reason = this._resolveReasonText();
    const itemLabel = item.sku || item.productName || localizeTerm(this, "merchelloWarehouses_item", "item");

    if (mode === "adjust") {
      const adjustment = Number.parseInt(this._quantityInput, 10);
      if (!Number.isInteger(adjustment) || adjustment === 0) {
        this._isSubmittingAction = false;
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_invalidAdjustmentHeadline", "Invalid adjustment"),
            message: localizeTerm(
              this,
              "merchelloWarehouses_invalidAdjustmentMessage",
              "Enter a non-zero whole number (e.g., 10 or -5).",
            ),
          },
        });
        return;
      }

      const { error } = await MerchelloApi.adjustWarehouseStock(warehouseId, {
        productId: item.productId,
        adjustment,
        reason,
      });

      if (!this.#isConnected) return;
      this._isSubmittingAction = false;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_stockAdjustmentFailed", "Stock adjustment failed"),
            message: error.message,
          },
        });
        return;
      }

      const formattedDelta = adjustment > 0 ? `+${adjustment}` : String(adjustment);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_stockAdjustedHeadline", "Stock adjusted"),
          message: localizeTerm(
            this,
            "merchelloWarehouses_stockAdjustedMessage",
            "Adjusted %0% by %1%.",
            itemLabel,
            formattedDelta,
          ),
        },
      });
    } else if (mode === "set") {
      const stock = Number.parseInt(this._quantityInput, 10);
      if (!Number.isInteger(stock) || stock < 0) {
        this._isSubmittingAction = false;
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_invalidStockHeadline", "Invalid stock quantity"),
            message: localizeTerm(
              this,
              "merchelloWarehouses_invalidStockMessage",
              "Enter a whole number of 0 or greater.",
            ),
          },
        });
        return;
      }

      const { error } = await MerchelloApi.setWarehouseStock(warehouseId, {
        productId: item.productId,
        stock,
        reorderPoint: item.reorderPoint ?? null,
        reorderQuantity: item.reorderQuantity ?? null,
        reason,
      });

      if (!this.#isConnected) return;
      this._isSubmittingAction = false;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_stockSetFailed", "Failed to set stock"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_stockSetHeadline", "Stock updated"),
          message: localizeTerm(
            this,
            "merchelloWarehouses_stockSetMessage",
            "Set %0% stock to %1%.",
            itemLabel,
            formatNumber(stock),
          ),
        },
      });
    } else {
      const quantity = Number.parseInt(this._quantityInput, 10);
      if (!Number.isInteger(quantity) || quantity <= 0 || !this._transferDestinationId) {
        this._isSubmittingAction = false;
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_invalidTransferHeadline", "Invalid transfer"),
            message: localizeTerm(
              this,
              "merchelloWarehouses_invalidTransferMessage",
              "Select a destination warehouse and enter a positive whole number.",
            ),
          },
        });
        return;
      }

      const { error } = await MerchelloApi.transferWarehouseStock({
        productId: item.productId,
        fromWarehouseId: warehouseId,
        toWarehouseId: this._transferDestinationId,
        quantity,
        reason,
      });

      if (!this.#isConnected) return;
      this._isSubmittingAction = false;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_stockTransferFailed", "Stock transfer failed"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_stockTransferredHeadline", "Stock transferred"),
          message:
            quantity === 1
              ? localizeTerm(
                  this,
                  "merchelloWarehouses_stockTransferredSingular",
                  "Transferred %0% unit of %1%.",
                  quantity,
                  itemLabel,
                )
              : localizeTerm(
                  this,
                  "merchelloWarehouses_stockTransferredPlural",
                  "Transferred %0% units of %1%.",
                  quantity,
                  itemLabel,
                ),
        },
      });
    }

    this._closeAction();
    this._movementsPage = 1;
    await this._loadStock();
    if (this._movementsLoaded) {
      await this._loadMovements();
    }
  }

  private _getWarehouseFilterOptions(selectedValue: string): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloWarehouses_allLocations", "All Locations"),
        value: "",
        selected: selectedValue === "",
      },
      ...this._warehouses.map((w) => ({
        name: w.name || w.code || w.id,
        value: w.id,
        selected: w.id === selectedValue,
      })),
    ];
  }

  private _getStockStatusOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloWarehouses_allStockStatuses", "All Stock Statuses"),
        value: "all",
        selected: this._stockStatusFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloStatus_inStock", "In Stock"),
        value: "in-stock",
        selected: this._stockStatusFilter === "in-stock",
      },
      {
        name: localizeTerm(this, "merchelloStatus_lowStock", "Low Stock"),
        value: "low-stock",
        selected: this._stockStatusFilter === "low-stock",
      },
      {
        name: localizeTerm(this, "merchelloStatus_outOfStock", "Out of Stock"),
        value: "out-of-stock",
        selected: this._stockStatusFilter === "out-of-stock",
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_stockBackorderedFilter", "Backordered / Backorder Open"),
        value: "backordered",
        selected: this._stockStatusFilter === "backordered",
      },
      {
        name: localizeTerm(this, "merchelloStatus_untracked", "Untracked"),
        value: "untracked",
        selected: this._stockStatusFilter === "untracked",
      },
    ];
  }

  private _getMovementTypeOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloWarehouses_allMovementTypes", "All Movement Types"),
        value: "",
        selected: this._movementsTypeFilter === "",
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementManualSet", "Manual Set"),
        value: String(InventoryMovementType.ManualSet),
        selected: this._movementsTypeFilter === String(InventoryMovementType.ManualSet),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementManualAdjustment", "Manual Adjustment"),
        value: String(InventoryMovementType.ManualAdjustment),
        selected: this._movementsTypeFilter === String(InventoryMovementType.ManualAdjustment),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementReserved", "Reserved"),
        value: String(InventoryMovementType.Reserved),
        selected: this._movementsTypeFilter === String(InventoryMovementType.Reserved),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementReservationReleased", "Reservation Released"),
        value: String(InventoryMovementType.ReservationReleased),
        selected: this._movementsTypeFilter === String(InventoryMovementType.ReservationReleased),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementAllocated", "Allocated"),
        value: String(InventoryMovementType.Allocated),
        selected: this._movementsTypeFilter === String(InventoryMovementType.Allocated),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementTransferOut", "Transfer Out"),
        value: String(InventoryMovementType.TransferOut),
        selected: this._movementsTypeFilter === String(InventoryMovementType.TransferOut),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementTransferIn", "Transfer In"),
        value: String(InventoryMovementType.TransferIn),
        selected: this._movementsTypeFilter === String(InventoryMovementType.TransferIn),
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_movementFulfilmentSync", "Fulfilment Sync"),
        value: String(InventoryMovementType.FulfilmentSync),
        selected: this._movementsTypeFilter === String(InventoryMovementType.FulfilmentSync),
      },
    ];
  }

  private _getReasonPresetOptions(): SelectOption[] {
    const presets = [
      { value: "Restock received", label: localizeTerm(this, "merchelloWarehouses_reasonRestock", "Restock received") },
      {
        value: "Stock count correction",
        label: localizeTerm(this, "merchelloWarehouses_reasonCountCorrection", "Stock count correction"),
      },
      { value: "Damaged / lost", label: localizeTerm(this, "merchelloWarehouses_reasonDamaged", "Damaged / lost") },
      { value: "Return restocked", label: localizeTerm(this, "merchelloWarehouses_reasonReturn", "Return restocked") },
      {
        value: "Warehouse transfer",
        label: localizeTerm(this, "merchelloWarehouses_reasonTransfer", "Warehouse transfer"),
      },
      { value: "custom", label: localizeTerm(this, "merchelloWarehouses_reasonOther", "Other (custom note)") },
    ];
    return presets.map((p) => ({
      name: p.label,
      value: p.value,
      selected: p.value === this._reasonPreset,
    }));
  }

  private _getTransferDestinationOptions(sourceWarehouseId: string): SelectOption[] {
    return this._warehouses
      .filter((w) => w.id !== sourceWarehouseId)
      .map((w) => ({
        name: w.name || w.code || w.id,
        value: w.id,
        selected: w.id === this._transferDestinationId,
      }));
  }

  private _formatDate(iso?: string | null): string {
    if (!iso) return "";
    const parsed = new Date(iso);
    if (Number.isNaN(parsed.getTime())) return iso;
    return parsed.toLocaleString(undefined, {
      year: "numeric",
      month: "short",
      day: "numeric",
      hour: "2-digit",
      minute: "2-digit",
    });
  }

  private _formatShortDate(iso?: string | null): string {
    if (!iso) return "";
    const parsed = new Date(iso);
    if (Number.isNaN(parsed.getTime())) return iso;
    return parsed.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" });
  }

  private _renderActionPanel(): unknown {
    if (!this._activeAction) return nothing;
    const { mode, item } = this._activeAction;
    const itemName = item.productName || item.sku || "";

    return html`
      <uui-box class="action-panel">
        <div class="action-panel-header">
          <div>
            <strong>
              ${mode === "adjust"
                ? localizeTerm(this, "merchelloWarehouses_adjustStockTitle", "Adjust Stock: %0%", itemName)
                : mode === "set"
                  ? localizeTerm(this, "merchelloWarehouses_setStockFor", "Set Exact Stock: %0%", itemName)
                  : localizeTerm(this, "merchelloWarehouses_transferStockTitle", "Transfer Stock: %0%", itemName)}
            </strong>
            <span class="action-panel-meta">
              ${item.sku ? html`<span>SKU: ${item.sku}</span>` : nothing}
              ${this._showLocationColumn && item.warehouseName ? html`<span>• ${item.warehouseName}</span>` : nothing}
              <span>
                • ${localizeTerm(this, "merchelloWarehouses_currentOnHand", "On hand: %0%", formatNumber(item.stock))}
              </span>
            </span>
          </div>
          <uui-button
            look="default"
            compact
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._closeAction}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
        </div>

        <div class="action-panel-fields">
          ${mode !== "transfer"
            ? html`
                <div class="field-group">
                  <label>${localizeTerm(this, "merchelloWarehouses_adjustmentMode", "Mode")}</label>
                  <div class="mode-toggle">
                    <uui-button
                      look=${mode === "adjust" ? "primary" : "outline"}
                      compact
                      label=${localizeTerm(this, "merchelloWarehouses_modeAdjustDelta", "Adjust (+/-)")}
                      @click=${() => this._openAction("adjust", item)}>
                      ${localizeTerm(this, "merchelloWarehouses_modeAdjustDelta", "Adjust (+/-)")}
                    </uui-button>
                    <uui-button
                      look=${mode === "set" ? "primary" : "outline"}
                      compact
                      label=${localizeTerm(this, "merchelloWarehouses_modeSetExact", "Set Exact")}
                      @click=${() => this._openAction("set", item)}>
                      ${localizeTerm(this, "merchelloWarehouses_modeSetExact", "Set Exact")}
                    </uui-button>
                  </div>
                </div>
              `
            : nothing}

          <div class="field-group">
            <label for="inv-qty">
              ${mode === "adjust"
                ? localizeTerm(this, "merchelloWarehouses_deltaLabel", "Adjustment (+/-)")
                : mode === "set"
                  ? localizeTerm(this, "merchelloWarehouses_newOnHandLabel", "New On-Hand Quantity")
                  : localizeTerm(this, "merchelloWarehouses_transferQuantityLabel", "Transfer Quantity")}
            </label>
            <uui-input
              id="inv-qty"
              label=${mode === "adjust"
                ? localizeTerm(this, "merchelloWarehouses_deltaLabel", "Adjustment (+/-)")
                : mode === "set"
                  ? localizeTerm(this, "merchelloWarehouses_newOnHandLabel", "New On-Hand Quantity")
                  : localizeTerm(this, "merchelloWarehouses_transferQuantityLabel", "Transfer Quantity")}
              type="number"
              .value=${this._quantityInput}
              placeholder=${mode === "adjust" ? "+10 or -5" : "0"}
              @input=${(e: Event) => {
                this._quantityInput = (e.target as HTMLInputElement).value;
              }}>
            </uui-input>
          </div>

          ${mode === "transfer" && item.warehouseId
            ? html`
                <div class="field-group">
                  <label for="inv-dest">
                    ${localizeTerm(this, "merchelloWarehouses_destinationWarehouse", "Destination Location")}
                  </label>
                  <uui-select
                    id="inv-dest"
                    label=${localizeTerm(this, "merchelloWarehouses_destinationWarehouse", "Destination Location")}
                    .options=${this._getTransferDestinationOptions(item.warehouseId)}
                    @change=${(e: Event) => {
                      this._transferDestinationId = (e.target as HTMLSelectElement).value;
                    }}>
                  </uui-select>
                </div>
              `
            : nothing}

          <div class="field-group">
            <label for="inv-reason-preset">${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}</label>
            <uui-select
              id="inv-reason-preset"
              label=${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}
              .options=${this._getReasonPresetOptions()}
              @change=${(e: Event) => {
                this._reasonPreset = (e.target as HTMLSelectElement).value;
              }}>
            </uui-select>
          </div>

          <div class="field-group field-grow">
            <label for="inv-reason-note">
              ${localizeTerm(this, "merchelloWarehouses_reasonNote", "Note (optional)")}
            </label>
            <uui-input
              id="inv-reason-note"
              label=${localizeTerm(this, "merchelloWarehouses_reasonNote", "Note (optional)")}
              type="text"
              .value=${this._customReason}
              placeholder=${localizeTerm(this, "merchelloWarehouses_reasonNotePlaceholder", "PO #, shelf audit, etc.")}
              @input=${(e: Event) => {
                this._customReason = (e.target as HTMLInputElement).value;
              }}>
            </uui-input>
          </div>

          <div class="field-actions">
            <uui-button
              look="primary"
              color="positive"
              ?disabled=${this._isSubmittingAction}
              label=${localizeTerm(this, "merchelloCommon_apply", "Apply")}
              @click=${this._submitAction}>
              ${this._isSubmittingAction
                ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                : localizeTerm(this, "merchelloCommon_apply", "Apply")}
            </uui-button>
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderStockTab(): unknown {
    const pagination: PaginationState = {
      page: this._stockPage,
      pageSize: this._stockPageSize,
      totalItems: this._stockTotalItems,
      totalPages: this._stockTotalPages,
    };

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              label=${localizeTerm(
                this,
                "merchelloWarehouses_inventorySearchPlaceholder",
                "Search by product, SKU, vendor, or location...",
              )}
              placeholder=${localizeTerm(
                this,
                "merchelloWarehouses_inventorySearchPlaceholder",
                "Search by product, SKU, vendor, or location...",
              )}
              .value=${this._stockSearch}
              @input=${this._handleStockSearchInput}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
            </uui-input>
          </div>
          <div class="filter-dropdowns">
            ${this._showLocationColumn
              ? html`
                  <uui-select
                    label=${localizeTerm(this, "merchelloWarehouses_filterByLocation", "Location")}
                    .options=${this._getWarehouseFilterOptions(this._selectedWarehouseId)}
                    @change=${this._handleWarehouseFilterChange}>
                  </uui-select>
                `
              : nothing}
            <uui-select
              label=${localizeTerm(this, "merchelloProducts_stockStatus", "Stock Status")}
              .options=${this._getStockStatusOptions()}
              @change=${this._handleStatusFilterChange}>
            </uui-select>
          </div>
        </div>
      </div>

      ${this._renderActionPanel()}

      ${this._stockError
        ? html`
            <div class="error-banner" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._stockError}</span>
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                @click=${() => this._loadStock()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
            </div>
          `
        : nothing}

      ${this._isLoadingStock
        ? html`<div class="loading"><uui-loader></uui-loader></div>`
        : this._items.length === 0
          ? html`
              <merchello-empty-state
                icon="icon-layers"
                headline=${localizeTerm(this, "merchelloWarehouses_noInventoryHeadline", "No inventory records found")}
                message=${localizeTerm(
                  this,
                  "merchelloWarehouses_noInventoryMessage",
                  "Physical products assigned to a location will appear here once created.",
                )}>
              </merchello-empty-state>
            `
          : html`
              <div class="table-container">
                <uui-table class="inventory-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_columnProduct", "Product")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_sku", "SKU")}</uui-table-head-cell>
                    ${this._showLocationColumn
                      ? html`<uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_location", "Location")}</uui-table-head-cell>`
                      : nothing}
                    <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloWarehouses_onHand", "On Hand")}</uui-table-head-cell>
                    <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloWarehouses_reserved", "Reserved")}</uui-table-head-cell>
                    <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloWarehouses_available", "Available")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    ${this._canEditStock
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._items.map((item) => this._renderStockRow(item))}
                </uui-table>
              </div>
              <merchello-pagination
                .state=${pagination}
                .disabled=${this._isLoadingStock}
                @page-change=${this._handleStockPageChange}>
              </merchello-pagination>
            `}
    `;
  }

  private _renderStockRow(item: WarehouseInventoryItemDto): unknown {
    const badgeClass = `badge badge-${item.stockStatusCssClass || "default"}`;
    const detailHref = item.productRootId
      ? getVariantDetailHref(item.productRootId, item.productId)
      : getProductDetailHref(item.productRootId);

    return html`
      <uui-table-row>
        <uui-table-cell>
          <div class="product-cell">
            <a class="product-link" href=${detailHref}>
              ${item.productName || localizeTerm(this, "merchelloProducts_unnamed", "Unnamed")}
            </a>
            <div class="product-subbadges">
              ${item.isPreOrder
                ? html`
                    <span class="badge badge-info">
                      ${localizeTerm(this, "merchelloProducts_preOrder", "Pre-Order")}
                      ${item.expectedReleaseDateUtc ? ` • ${this._formatShortDate(item.expectedReleaseDateUtc)}` : ""}
                    </span>
                  `
                : nothing}
              ${item.allowBackorder
                ? html`
                    <span class="badge badge-warning">
                      ${item.backorderLimit != null
                        ? localizeTerm(
                            this,
                            "merchelloProducts_backorderLimitBadge",
                            "Backorder (max %0%)",
                            formatNumber(item.backorderLimit),
                          )
                        : localizeTerm(this, "merchelloProducts_backorderUnlimitedBadge", "Backorder (unlimited)")}
                    </span>
                  `
                : nothing}
            </div>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <span class="sku-text">${item.sku || "—"}</span>
        </uui-table-cell>
        ${this._showLocationColumn
          ? html`<uui-table-cell>${item.warehouseName || "—"}</uui-table-cell>`
          : nothing}
        <uui-table-cell class="num-col">
          ${item.trackStock ? formatNumber(item.stock) : "—"}
        </uui-table-cell>
        <uui-table-cell class="num-col">
          ${item.trackStock
            ? html`
                <span>${formatNumber(item.reservedStock)}</span>
                ${(item.backorderedQuantity ?? 0) > 0
                  ? html`
                      <span class="backordered-note">
                        (${formatNumber(item.backorderedQuantity ?? 0)}
                        ${localizeTerm(this, "merchelloWarehouses_backorderedShort", "backordered")})
                      </span>
                    `
                  : nothing}
              `
            : "—"}
        </uui-table-cell>
        <uui-table-cell class="num-col">
          <strong>${item.trackStock ? formatNumber(item.availableStock) : "∞"}</strong>
        </uui-table-cell>
        <uui-table-cell>
          <span class=${badgeClass}>${item.stockStatusLabel || item.stockStatus || "In Stock"}</span>
        </uui-table-cell>
        ${this._canEditStock
          ? html`
              <uui-table-cell class="actions-col">
                <div class="row-actions">
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloWarehouses_adjust", "Adjust")}
                    @click=${() => this._openAction("adjust", item)}>
                    ${localizeTerm(this, "merchelloWarehouses_adjust", "Adjust")}
                  </uui-button>
                  ${this._canTransfer && item.trackStock && item.availableStock > 0
                    ? html`
                        <uui-button
                          look="outline"
                          compact
                          label=${localizeTerm(this, "merchelloWarehouses_transfer", "Transfer")}
                          @click=${() => this._openAction("transfer", item)}>
                          ${localizeTerm(this, "merchelloWarehouses_transfer", "Transfer")}
                        </uui-button>
                      `
                    : nothing}
                </div>
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderMovementsTab(): unknown {
    const pagination: PaginationState = {
      page: this._movementsPage,
      pageSize: this._movementsPageSize,
      totalItems: this._movementsTotalItems,
      totalPages: this._movementsTotalPages,
    };

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              label=${localizeTerm(
                this,
                "merchelloWarehouses_movementsSearchPlaceholder",
                "Search movements by product, SKU, reason, or actor...",
              )}
              placeholder=${localizeTerm(
                this,
                "merchelloWarehouses_movementsSearchPlaceholder",
                "Search movements by product, SKU, reason, or actor...",
              )}
              .value=${this._movementsSearch}
              @input=${this._handleMovementsSearchInput}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
            </uui-input>
          </div>
          <div class="filter-dropdowns">
            ${this._showLocationColumn
              ? html`
                  <uui-select
                    label=${localizeTerm(this, "merchelloWarehouses_filterByLocation", "Location")}
                    .options=${this._getWarehouseFilterOptions(this._movementsWarehouseId)}
                    @change=${this._handleMovementsWarehouseChange}>
                  </uui-select>
                `
              : nothing}
            <uui-select
              label=${localizeTerm(this, "merchelloWarehouses_filterByMovementType", "Movement Type")}
              .options=${this._getMovementTypeOptions()}
              @change=${this._handleMovementsTypeChange}>
            </uui-select>
          </div>
        </div>
      </div>

      ${this._movementsError
        ? html`
            <div class="error-banner" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._movementsError}</span>
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                @click=${() => this._loadMovements()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
            </div>
          `
        : nothing}

      ${this._isLoadingMovements
        ? html`<div class="loading"><uui-loader></uui-loader></div>`
        : this._movements.length === 0
          ? html`
              <merchello-empty-state
                icon="icon-history"
                headline=${localizeTerm(this, "merchelloWarehouses_noMovementsHeadline", "No stock movements yet")}
                message=${localizeTerm(
                  this,
                  "merchelloWarehouses_noMovementsMessage",
                  "Adjustments, reservations, allocations, and transfers will be recorded here automatically.",
                )}>
              </merchello-empty-state>
            `
          : html`
              <div class="table-container">
                <uui-table class="inventory-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_columnProduct", "Product")}</uui-table-head-cell>
                    ${this._showLocationColumn
                      ? html`<uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_location", "Location")}</uui-table-head-cell>`
                      : nothing}
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                    <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloWarehouses_stockChange", "Stock Change")}</uui-table-head-cell>
                    <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloWarehouses_onHand", "On Hand")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_actor", "Actor")}</uui-table-head-cell>
                  </uui-table-head>
                  ${this._movements.map(
                    (m) => html`
                      <uui-table-row>
                        <uui-table-cell class="nowrap">${this._formatDate(m.dateCreatedUtc)}</uui-table-cell>
                        <uui-table-cell>
                          <div class="product-cell">
                            <span>${m.productName || "—"}</span>
                            ${m.sku ? html`<span class="sku-text">${m.sku}</span>` : nothing}
                          </div>
                        </uui-table-cell>
                        ${this._showLocationColumn
                          ? html`<uui-table-cell>${m.warehouseName || "—"}</uui-table-cell>`
                          : nothing}
                        <uui-table-cell>
                          <span class="badge badge-default">${m.movementTypeLabel}</span>
                        </uui-table-cell>
                        <uui-table-cell class="num-col">
                          ${m.quantityDelta !== 0
                            ? html`
                                <span class=${m.quantityDelta > 0 ? "delta-pos" : "delta-neg"}>
                                  ${m.quantityDelta > 0 ? `+${m.quantityDelta}` : m.quantityDelta}
                                </span>
                              `
                            : m.reservedDelta !== 0
                              ? html`
                                  <span class="delta-muted">
                                    ${localizeTerm(
                                      this,
                                      "merchelloWarehouses_reservedDeltaShort",
                                      "Res %0%",
                                      m.reservedDelta > 0 ? `+${m.reservedDelta}` : String(m.reservedDelta),
                                    )}
                                  </span>
                                `
                              : "0"}
                        </uui-table-cell>
                        <uui-table-cell class="num-col nowrap">
                          ${formatNumber(m.stockBefore)} → ${formatNumber(m.stockAfter)}
                        </uui-table-cell>
                        <uui-table-cell>${m.reason || "—"}</uui-table-cell>
                        <uui-table-cell>${m.actorName || "—"}</uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
              <merchello-pagination
                .state=${pagination}
                .disabled=${this._isLoadingMovements}
                @page-change=${this._handleMovementsPageChange}>
              </merchello-pagination>
            `}
    `;
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="content layout-container">
          <div class="tab-bar">
            <uui-tab-group>
              <uui-tab
                label=${localizeTerm(this, "merchelloWarehouses_stockLevelsTab", "Stock Levels")}
                ?active=${this._activeTab === "stock"}
                @click=${() => this._handleTabSelect("stock")}>
                <uui-icon slot="icon" name="icon-layers"></uui-icon>
                ${localizeTerm(this, "merchelloWarehouses_stockLevelsTab", "Stock Levels")}
              </uui-tab>
              <uui-tab
                label=${localizeTerm(this, "merchelloWarehouses_movementHistoryTab", "Movement History")}
                ?active=${this._activeTab === "movements"}
                @click=${() => this._handleTabSelect("movements")}>
                <uui-icon slot="icon" name="icon-history"></uui-icon>
                ${localizeTerm(this, "merchelloWarehouses_movementHistoryTab", "Movement History")}
              </uui-tab>
            </uui-tab-group>
          </div>

          ${this._activeTab === "stock" ? this._renderStockTab() : this._renderMovementsTab()}
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = [
    collectionLayoutStyles,
    badgeStyles,
    css`
      :host {
        display: block;
        height: 100%;
      }

      .layout-container {
        padding: var(--uui-size-layout-1);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .tab-bar {
        border-bottom: 1px solid var(--uui-color-border);
      }

      .table-container {
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow-x: auto;
      }

      .inventory-table {
        width: 100%;
      }

      .num-col {
        text-align: right;
        white-space: nowrap;
      }

      .actions-col {
        text-align: right;
        white-space: nowrap;
      }

      .nowrap {
        white-space: nowrap;
      }

      .product-cell {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .product-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-weight: 600;
      }

      .product-link:hover {
        text-decoration: underline;
      }

      .product-subbadges {
        display: flex;
        flex-wrap: wrap;
        gap: 4px;
        margin-top: 2px;
      }

      .sku-text {
        font-family: var(--uui-font-monospace, monospace);
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .backordered-note {
        display: block;
        font-size: 0.75rem;
        color: #8a6500;
        font-weight: 600;
      }

      .row-actions {
        display: inline-flex;
        gap: var(--uui-size-space-2);
        justify-content: flex-end;
      }

      .action-panel {
        border: 1px solid var(--uui-color-selected);
      }

      .action-panel-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-4);
      }

      .action-panel-meta {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .action-panel-fields {
        display: flex;
        flex-wrap: wrap;
        align-items: flex-end;
        gap: var(--uui-size-space-4);
      }

      .field-group {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        min-width: 160px;
      }

      .field-group label {
        font-size: 0.8125rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .field-grow {
        flex: 1;
        min-width: 200px;
      }

      .mode-toggle {
        display: inline-flex;
        gap: var(--uui-size-space-1);
      }

      .field-actions {
        display: flex;
        align-items: flex-end;
      }

      .delta-pos {
        color: var(--uui-color-positive-standalone, #15803d);
        font-weight: 600;
      }

      .delta-neg {
        color: var(--uui-color-danger-standalone, #b91c1c);
        font-weight: 600;
      }

      .delta-muted {
        color: var(--uui-color-text-alt);
        font-size: 0.8125rem;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloInventoryListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-inventory-list": MerchelloInventoryListElement;
  }
}
