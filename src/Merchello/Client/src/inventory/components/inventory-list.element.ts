import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { getProductDetailHref, getVariantDetailHref } from "@shared/utils/navigation.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import {
  getActiveBackofficeLocale,
  localizeStatusLabel,
  localizeTerm,
} from "@localization/utils/localize.js";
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
type StockFilterValue =
  | "all"
  | "in-stock"
  | "low-stock"
  | "out-of-stock"
  | "backorder-open"
  | "backordered"
  | "untracked";
type StockActionMode = "adjust" | "set" | "transfer";
type ReasonPresetKey = "restock" | "countCorrection" | "damaged" | "returnRestocked" | "transfer" | "custom";

@customElement("merchello-inventory-list")
export class MerchelloInventoryListElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) mode: InventoryTab = "stock";
  @state() private _isSimpleMode = isSimpleMode();

  // Shared location data
  @state() private _warehouses: WarehouseListDto[] = [];

  // Stock tab state
  @state() private _items: WarehouseInventoryItemDto[] = [];
  @state() private _isLoadingStock = true;
  @state() private _stockError: string | null = null;
  @state() private _stockSearch = "";
  @state() private _pendingStockSearch = "";
  @state() private _selectedWarehouseId = "";
  @state() private _stockStatusFilter: StockFilterValue = "all";
  @state() private _stockPage = 1;
  @state() private _stockPageSize = 25;
  @state() private _stockTotalItems = 0;
  @state() private _stockTotalPages = 0;

  // Inline action panel state
  @state() private _activeAction: { mode: StockActionMode; item: WarehouseInventoryItemDto } | null = null;
  @state() private _quantityInput = "";
  @state() private _reasonPreset: ReasonPresetKey = "restock";
  @state() private _customReason = "";
  @state() private _transferDestinationId = "";
  @state() private _isSubmittingAction = false;

  // Movements tab state
  @state() private _movements: InventoryMovementDto[] = [];
  @state() private _isLoadingMovements = false;
  @state() private _movementsLoaded = false;
  @state() private _movementsError: string | null = null;
  @state() private _movementsSearch = "";
  @state() private _pendingMovementsSearch = "";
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
  #stockRequestId = 0;
  #movementsRequestId = 0;

  #onStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this._selectedWarehouseId = "";
    this._movementsWarehouseId = "";
    this._stockPage = 1;
    this._movementsLoaded = false;
    this._movements = [];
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

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("mode") && this.mode === "movements" && !this._movementsLoaded && !this._isLoadingMovements) {
      void this._loadMovements();
    }
  }

  private async _loadInitialData(): Promise<void> {
    const { data: warehouses } = await MerchelloApi.getWarehousesList();
    if (!this.#isConnected) return;
    this._warehouses = warehouses ?? [];
    if (this.mode === "movements") {
      await this._loadMovements();
    } else {
      await this._loadStock();
    }
  }

  private async _loadStock(): Promise<void> {
    const requestId = ++this.#stockRequestId;
    this._isLoadingStock = true;
    this._stockError = null;

    const { data, error } = await MerchelloApi.getCrossLocationInventory({
      warehouseId: this._selectedWarehouseId || undefined,
      search: this._stockSearch.trim() || undefined,
      stockStatus: this._stockStatusFilter,
      page: this._stockPage,
      pageSize: this._stockPageSize,
    });

    if (!this.#isConnected || requestId !== this.#stockRequestId) return;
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
    const requestId = ++this.#movementsRequestId;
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

    if (!this.#isConnected || requestId !== this.#movementsRequestId) return;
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

  private _clearStockSearch(): void {
    if (this.#stockSearchTimer) {
      clearTimeout(this.#stockSearchTimer);
      this.#stockSearchTimer = undefined;
    }
    this._pendingStockSearch = "";
    this._stockSearch = "";
    this._stockPage = 1;
    void this._loadStock();
  }

  private _clearMovementsSearch(): void {
    if (this.#movementsSearchTimer) {
      clearTimeout(this.#movementsSearchTimer);
      this.#movementsSearchTimer = undefined;
    }
    this._pendingMovementsSearch = "";
    this._movementsSearch = "";
    this._movementsPage = 1;
    void this._loadMovements();
  }

  private _getProductLinkHref(
    productRootId?: string | null,
    productId?: string | null,
    variantCount?: number,
  ): string | null {
    if (!productRootId) return null;
    if (!productId || productId === productRootId || (variantCount !== undefined && variantCount <= 1)) {
      return getProductDetailHref(productRootId);
    }
    return getVariantDetailHref(productRootId, productId);
  }

  private _handleStockSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._pendingStockSearch = value;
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

  private _hasStockFilters(): boolean {
    return Boolean(
      this._pendingStockSearch.trim() ||
        this._stockSearch.trim() ||
        this._selectedWarehouseId ||
        this._stockStatusFilter !== "all",
    );
  }

  private _clearStockFilters(): void {
    if (this.#stockSearchTimer) {
      clearTimeout(this.#stockSearchTimer);
      this.#stockSearchTimer = undefined;
    }
    this._pendingStockSearch = "";
    this._stockSearch = "";
    this._selectedWarehouseId = "";
    this._stockStatusFilter = "all";
    this._stockPage = 1;
    void this._loadStock();
  }

  private _handleStockPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._stockPage = e.detail.page;
    void this._loadStock();
  }

  private _handleMovementsSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._pendingMovementsSearch = value;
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

  private _hasMovementFilters(): boolean {
    return Boolean(
      this._pendingMovementsSearch.trim() ||
        this._movementsSearch.trim() ||
        this._movementsWarehouseId ||
        this._movementsTypeFilter !== "",
    );
  }

  private _clearMovementFilters(): void {
    if (this.#movementsSearchTimer) {
      clearTimeout(this.#movementsSearchTimer);
      this.#movementsSearchTimer = undefined;
    }
    this._pendingMovementsSearch = "";
    this._movementsSearch = "";
    this._movementsWarehouseId = "";
    this._movementsTypeFilter = "";
    this._movementsPage = 1;
    void this._loadMovements();
  }

  private _handleMovementsPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._movementsPage = e.detail.page;
    void this._loadMovements();
  }

  private _openAction(mode: StockActionMode, item: WarehouseInventoryItemDto): void {
    if (!item.trackStock) return;
    this._activeAction = { mode, item };
    this._reasonPreset =
      mode === "transfer"
        ? "transfer"
        : mode === "set"
          ? "countCorrection"
          : "restock";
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

    void this.updateComplete.then(() => {
      if (!this.#isConnected) return;
      const panel = this.shadowRoot?.querySelector<HTMLElement>(".action-panel");
      if (panel && typeof panel.scrollIntoView === "function") {
        panel.scrollIntoView({ behavior: "smooth", block: "nearest" });
      }
      const qtyInput = this.shadowRoot?.querySelector<HTMLElement>("#inv-qty");
      qtyInput?.focus();
    });
  }

  private _closeAction(): void {
    this._activeAction = null;
    this._quantityInput = "";
    this._customReason = "";
  }

  private _getReasonPresetLabel(key: ReasonPresetKey): string {
    switch (key) {
      case "restock":
        return localizeTerm(this, "merchelloWarehouses_reasonRestock", "Restock received");
      case "countCorrection":
        return localizeTerm(this, "merchelloWarehouses_reasonCountCorrection", "Stock count correction");
      case "damaged":
        return localizeTerm(this, "merchelloWarehouses_reasonDamaged", "Damaged / lost");
      case "returnRestocked":
        return localizeTerm(this, "merchelloWarehouses_reasonReturn", "Return restocked");
      case "transfer":
        return localizeTerm(this, "merchelloWarehouses_reasonTransfer", "Warehouse transfer");
      case "custom":
        return localizeTerm(this, "merchelloWarehouses_reasonOther", "Other (custom note)");
    }
  }

  private _resolveReasonText(): string | null {
    if (this._reasonPreset === "custom") {
      return this._customReason.trim() || null;
    }
    const presetLabel = this._getReasonPresetLabel(this._reasonPreset);
    return this._customReason.trim()
      ? `${presetLabel}: ${this._customReason.trim()}`
      : presetLabel;
  }

  private _parseStrictInteger(raw: string, allowNegative: boolean): number | null {
    const trimmed = raw.trim();
    const pattern = allowNegative ? /^[+-]?\d+$/ : /^\d+$/;
    if (!pattern.test(trimmed)) return null;
    const parsed = Number.parseInt(trimmed, 10);
    return Number.isSafeInteger(parsed) ? parsed : null;
  }

  private _getActionPreview(): { stockAfter: number; availableAfter: number; belowReserved: boolean } | null {
    if (!this._activeAction) return null;
    const { mode, item } = this._activeAction;
    if (mode === "adjust") {
      const delta = this._parseStrictInteger(this._quantityInput, true);
      if (delta === null || delta === 0) return null;
      const stockAfter = Math.max(0, item.stock + delta);
      return {
        stockAfter,
        availableAfter: Math.max(0, stockAfter - item.reservedStock),
        belowReserved: stockAfter < item.reservedStock,
      };
    }
    if (mode === "set") {
      const stockAfter = this._parseStrictInteger(this._quantityInput, false);
      if (stockAfter === null || stockAfter < 0) return null;
      return {
        stockAfter,
        availableAfter: Math.max(0, stockAfter - item.reservedStock),
        belowReserved: stockAfter < item.reservedStock,
      };
    }
    const qty = this._parseStrictInteger(this._quantityInput, false);
    if (qty === null || qty <= 0) return null;
    const stockAfter = Math.max(0, item.stock - qty);
    return {
      stockAfter,
      availableAfter: Math.max(0, stockAfter - item.reservedStock),
      belowReserved: stockAfter < item.reservedStock,
    };
  }

  private _handleActionFormSubmit(e: Event): void {
    e.preventDefault();
    void this._submitAction();
  }

  private _handleActionKeydown(e: KeyboardEvent): void {
    if (e.key === "Escape") {
      e.preventDefault();
      this._closeAction();
      return;
    }
    if (e.key === "Enter") {
      const target = e.target as HTMLElement | null;
      if (target && (target.tagName === "UUI-INPUT" || target.tagName === "INPUT")) {
        e.preventDefault();
        void this._submitAction();
      }
    }
  }

  private async _submitAction(): Promise<void> {
    if (!this._activeAction || this._isSubmittingAction) return;
    const { mode, item } = this._activeAction;
    const warehouseId = item.warehouseId;
    if (!warehouseId) return;

    this._isSubmittingAction = true;
    const reason = this._resolveReasonText();
    const itemLabel = item.sku || item.productName || localizeTerm(this, "merchelloWarehouses_item", "item");

    if (mode === "adjust") {
      const adjustment = this._parseStrictInteger(this._quantityInput, true);
      if (adjustment === null || adjustment === 0) {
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
      const stock = this._parseStrictInteger(this._quantityInput, false);
      if (stock === null || stock < 0) {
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
      const quantity = this._parseStrictInteger(this._quantityInput, false);
      if (quantity === null || quantity <= 0 || !this._transferDestinationId) {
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
        name: localizeTerm(this, "merchelloStatus_backorderOpen", "Backorder Open"),
        value: "backorder-open",
        selected: this._stockStatusFilter === "backorder-open",
      },
      {
        name: localizeTerm(this, "merchelloStatus_backordered", "Backordered"),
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

  private _getMovementTypeLabel(type: InventoryMovementType, fallback?: string): string {
    switch (type) {
      case InventoryMovementType.ManualSet:
        return localizeTerm(this, "merchelloWarehouses_movementManualSet", "Manual Set");
      case InventoryMovementType.ManualAdjustment:
        return localizeTerm(this, "merchelloWarehouses_movementManualAdjustment", "Manual Adjustment");
      case InventoryMovementType.Reserved:
        return localizeTerm(this, "merchelloWarehouses_movementReserved", "Reserved");
      case InventoryMovementType.ReservationReleased:
        return localizeTerm(this, "merchelloWarehouses_movementReservationReleased", "Reservation Released");
      case InventoryMovementType.Allocated:
        return localizeTerm(this, "merchelloWarehouses_movementAllocated", "Allocated");
      case InventoryMovementType.AllocationReversed:
        return localizeTerm(this, "merchelloWarehouses_movementAllocationReversed", "Allocation Reversed");
      case InventoryMovementType.AllocationRestoredToReservation:
        return localizeTerm(this, "merchelloWarehouses_movementAllocationRestoredToReservation", "Allocation Restored");
      case InventoryMovementType.TransferOut:
        return localizeTerm(this, "merchelloWarehouses_movementTransferOut", "Transfer Out");
      case InventoryMovementType.TransferIn:
        return localizeTerm(this, "merchelloWarehouses_movementTransferIn", "Transfer In");
      case InventoryMovementType.FulfilmentSync:
        return localizeTerm(this, "merchelloWarehouses_movementFulfilmentSync", "Fulfilment Sync");
      default:
        return fallback || String(type);
    }
  }

  private _getMovementTypeOptions(): SelectOption[] {
    const types: InventoryMovementType[] = [
      InventoryMovementType.ManualSet,
      InventoryMovementType.ManualAdjustment,
      InventoryMovementType.Reserved,
      InventoryMovementType.ReservationReleased,
      InventoryMovementType.Allocated,
      InventoryMovementType.AllocationReversed,
      InventoryMovementType.AllocationRestoredToReservation,
      InventoryMovementType.TransferOut,
      InventoryMovementType.TransferIn,
      InventoryMovementType.FulfilmentSync,
    ];
    return [
      {
        name: localizeTerm(this, "merchelloWarehouses_allMovementTypes", "All Movement Types"),
        value: "",
        selected: this._movementsTypeFilter === "",
      },
      ...types.map((t) => ({
        name: this._getMovementTypeLabel(t),
        value: String(t),
        selected: this._movementsTypeFilter === String(t),
      })),
    ];
  }

  private _getReasonPresetOptions(): SelectOption[] {
    const keys: ReasonPresetKey[] = [
      "restock",
      "countCorrection",
      "damaged",
      "returnRestocked",
      "transfer",
      "custom",
    ];
    return keys.map((key) => ({
      name: this._getReasonPresetLabel(key),
      value: key,
      selected: key === this._reasonPreset,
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
    return formatDateTime(iso, getActiveBackofficeLocale(this));
  }

  private _formatShortDate(iso?: string | null): string {
    if (!iso) return "";
    const parsed = new Date(iso);
    if (Number.isNaN(parsed.getTime())) return iso;
    return parsed.toLocaleDateString(getActiveBackofficeLocale(this), {
      year: "numeric",
      month: "short",
      day: "numeric",
      timeZone: "UTC",
    });
  }

  private _renderActionPanel(): unknown {
    if (!this._activeAction) return nothing;
    const { mode, item } = this._activeAction;
    const itemName = item.productName || item.sku || "";
    const preview = this._getActionPreview();

    return html`
      <uui-box class="action-panel">
        <form @submit=${this._handleActionFormSubmit} @keydown=${this._handleActionKeydown}>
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
                ${item.sku
                  ? html`<span>${localizeTerm(this, "merchelloCommon_sku", "SKU")}: ${item.sku}</span>`
                  : nothing}
                ${this._showLocationColumn && item.warehouseName ? html`<span>• ${item.warehouseName}</span>` : nothing}
                <span>
                  • ${localizeTerm(this, "merchelloWarehouses_currentOnHand", "On hand: %0%", formatNumber(item.stock))}
                </span>
              </span>
            </div>
            <uui-button
              type="button"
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
                        type="button"
                        look=${mode === "adjust" ? "primary" : "outline"}
                        compact
                        label=${localizeTerm(this, "merchelloWarehouses_modeAdjustDelta", "Adjust (+/-)")}
                        @click=${() => this._openAction("adjust", item)}>
                        ${localizeTerm(this, "merchelloWarehouses_modeAdjustDelta", "Adjust (+/-)")}
                      </uui-button>
                      <uui-button
                        type="button"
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
                step="1"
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
                  this._reasonPreset = (e.target as HTMLSelectElement).value as ReasonPresetKey;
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
                type="button"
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

          ${preview
            ? html`
                <div class="action-preview" aria-live="polite">
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloWarehouses_stockPreview",
                      "Result: On hand %0% → %1% · Available %2% → %3%",
                      formatNumber(item.stock),
                      formatNumber(preview.stockAfter),
                      formatNumber(item.availableStock),
                      formatNumber(preview.availableAfter),
                    )}
                  </span>
                  ${preview.belowReserved
                    ? html`
                        <span class="preview-warning" role="alert">
                          ${localizeTerm(
                            this,
                            "merchelloWarehouses_belowReservedWarning",
                            "New on-hand stock (%0%) is below currently reserved units (%1%).",
                            formatNumber(preview.stockAfter),
                            formatNumber(item.reservedStock),
                          )}
                        </span>
                      `
                    : nothing}
                </div>
              `
            : nothing}
        </form>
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
    const hasFilters = this._hasStockFilters();

    const searchPlaceholder = this._showLocationColumn
      ? localizeTerm(
          this,
          "merchelloWarehouses_inventorySearchPlaceholder",
          "Search by product, SKU, vendor, or location...",
        )
      : localizeTerm(
          this,
          "merchelloWarehouses_inventorySimpleSearchPlaceholder",
          "Search by product or SKU...",
        );

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              label=${searchPlaceholder}
              placeholder=${searchPlaceholder}
              .value=${this._pendingStockSearch}
              @input=${this._handleStockSearchInput}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._pendingStockSearch
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="default"
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${this._clearStockSearch}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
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
            ${hasFilters
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                    @click=${this._clearStockFilters}>
                    ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                  </uui-button>
                `
              : nothing}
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
                headline=${hasFilters
                  ? localizeTerm(this, "merchelloWarehouses_noMatchingInventoryHeadline", "No matching inventory records")
                  : localizeTerm(this, "merchelloWarehouses_noInventoryHeadline", "No inventory records found")}
                message=${hasFilters
                  ? localizeTerm(
                      this,
                      "merchelloCommon_noProductsFoundDescription",
                      "Try adjusting your search or filter criteria.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloWarehouses_noInventoryMessage",
                      "Physical products assigned to a location will appear here once created.",
                    )}>
                ${hasFilters
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                        @click=${this._clearStockFilters}>
                        ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                      </uui-button>
                    `
                  : nothing}
              </merchello-empty-state>
            `
          : html`
              <div class="table-container">
                <uui-table class="merchello-table inventory-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_columnProduct", "Product")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_sku", "SKU")}</uui-table-head-cell>
                    ${this._showLocationColumn
                      ? html`<uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_location", "Location")}</uui-table-head-cell>`
                      : nothing}
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_onHand", "On Hand")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_reserved", "Reserved")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_available", "Available")}</uui-table-head-cell>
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
    const variantCount = (item as WarehouseInventoryItemDto & { variantCount?: number }).variantCount;
    const detailHref = this._getProductLinkHref(item.productRootId, item.productId, variantCount);
    const statusLabel = localizeStatusLabel(
      this,
      item.stockStatusLabel || item.stockStatus || "In Stock",
      item.stockStatusCssClass,
    );

    return html`
      <uui-table-row>
        <uui-table-cell>
          <div class="product-cell">
            ${detailHref
              ? html`
                  <a class="product-link" href=${detailHref}>
                    ${item.productName || localizeTerm(this, "merchelloProducts_unnamed", "Unnamed")}
                  </a>
                `
              : html`<span>${item.productName || localizeTerm(this, "merchelloProducts_unnamed", "Unnamed")}</span>`}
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
        <uui-table-cell class="numeric-col">
          ${item.trackStock ? formatNumber(item.stock) : "—"}
        </uui-table-cell>
        <uui-table-cell class="numeric-col">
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
        <uui-table-cell class="numeric-col">
          <strong>${item.trackStock ? formatNumber(item.availableStock) : "∞"}</strong>
        </uui-table-cell>
        <uui-table-cell>
          <span class=${badgeClass}>${statusLabel}</span>
        </uui-table-cell>
        ${this._canEditStock
          ? html`
              <uui-table-cell class="actions-col">
                <div class="row-actions">
                  ${item.trackStock
                    ? html`
                        <uui-button
                          look="secondary"
                          compact
                          label=${localizeTerm(this, "merchelloWarehouses_adjust", "Adjust")}
                          @click=${() => this._openAction("adjust", item)}>
                          ${localizeTerm(this, "merchelloWarehouses_adjust", "Adjust")}
                        </uui-button>
                        ${this._canTransfer && item.availableStock > 0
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
                      `
                    : detailHref
                      ? html`
                          <a class="enable-tracking-link" href=${detailHref}>
                            ${localizeTerm(this, "merchelloWarehouses_enableTracking", "Enable tracking")}
                          </a>
                        `
                      : "—"}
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
    const hasFilters = this._hasMovementFilters();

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
              .value=${this._pendingMovementsSearch}
              @input=${this._handleMovementsSearchInput}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._pendingMovementsSearch
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="default"
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${this._clearMovementsSearch}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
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
            ${hasFilters
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                    @click=${this._clearMovementFilters}>
                    ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                  </uui-button>
                `
              : nothing}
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
                headline=${hasFilters
                  ? localizeTerm(this, "merchelloWarehouses_noMatchingMovementsHeadline", "No matching stock movements")
                  : localizeTerm(this, "merchelloWarehouses_noMovementsHeadline", "No stock movements yet")}
                message=${hasFilters
                  ? localizeTerm(
                      this,
                      "merchelloCommon_noProductsFoundDescription",
                      "Try adjusting your search or filter criteria.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloWarehouses_noMovementsMessage",
                      "Adjustments, reservations, allocations, and transfers will be recorded here automatically.",
                    )}>
                ${hasFilters
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                        @click=${this._clearMovementFilters}>
                        ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                      </uui-button>
                    `
                  : nothing}
              </merchello-empty-state>
            `
          : html`
              <div class="table-container">
                <uui-table class="merchello-table inventory-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_columnProduct", "Product")}</uui-table-head-cell>
                    ${this._showLocationColumn
                      ? html`<uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_location", "Location")}</uui-table-head-cell>`
                      : nothing}
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_stockChange", "Stock Change")}</uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_onHand", "On Hand")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_actor", "Actor")}</uui-table-head-cell>
                  </uui-table-head>
                  ${this._movements.map((m) => {
                    const variantCount = (m as InventoryMovementDto & { variantCount?: number }).variantCount;
                    const detailHref = this._getProductLinkHref(m.productRootId, m.productId, variantCount);
                    return html`
                      <uui-table-row>
                        <uui-table-cell class="nowrap">${this._formatDate(m.dateCreatedUtc)}</uui-table-cell>
                        <uui-table-cell>
                          <div class="product-cell">
                            ${detailHref
                              ? html`<a class="product-link" href=${detailHref}>${m.productName || "—"}</a>`
                              : html`<span>${m.productName || "—"}</span>`}
                            ${m.sku ? html`<span class="sku-text">${m.sku}</span>` : nothing}
                          </div>
                        </uui-table-cell>
                        ${this._showLocationColumn
                          ? html`<uui-table-cell>${m.warehouseName || "—"}</uui-table-cell>`
                          : nothing}
                        <uui-table-cell class="nowrap">
                          <span class="badge badge-default nowrap">
                            ${this._getMovementTypeLabel(m.movementType, m.movementTypeLabel)}
                          </span>
                        </uui-table-cell>
                        <uui-table-cell class="numeric-col">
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
                        <uui-table-cell class="numeric-col nowrap">
                          ${formatNumber(m.stockBefore)} → ${formatNumber(m.stockAfter)}
                        </uui-table-cell>
                        <uui-table-cell>${m.reason || "—"}</uui-table-cell>
                        <uui-table-cell>${m.actorName || "—"}</uui-table-cell>
                      </uui-table-row>
                    `;
                  })}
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
          ${this.mode === "movements" ? this._renderMovementsTab() : this._renderStockTab()}
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = [
    collectionLayoutStyles,
    badgeStyles,
    merchelloTableStyles,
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

      .inventory-table {
        width: 100%;
      }

      .nowrap {
        white-space: nowrap;
      }

      .product-cell {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .product-link,
      .enable-tracking-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-weight: 600;
      }

      .enable-tracking-link {
        font-size: 0.8125rem;
        font-weight: 500;
      }

      .product-link:hover,
      .enable-tracking-link:hover {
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
        color: var(--merchello-color-warning-status-background, #8a6500);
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

      .action-preview {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-3);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        font-size: 0.8125rem;
        font-variant-numeric: tabular-nums;
      }

      .preview-warning {
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
        font-weight: 600;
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
