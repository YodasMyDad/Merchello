import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { isSimpleMode } from "@api/store-settings.js";
import { formatCurrency, formatItemCount, formatShortDate, getSafeHttpUrl } from "@shared/utils/formatting.js";
import {
  ShipmentStatus,
  type FulfillmentSummaryDto,
  type OrderFulfillmentDto,
  type FulfillmentLineItemDto,
  type CreateShipmentDto,
  type ShipmentDetailDto,
} from "@orders/types/order.types.js";
import type { FulfillmentModalData, FulfillmentModalValue } from "@orders/modals/fulfillment-modal.token.js";

// Import shared components
import "@shared/components/line-item-identity.element.js";
import { getProductDisplayName } from "@shared/utils/product-display-name.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";

interface SelectedItem {
  lineItemId: string;
  quantity: number;
  quantityInput: string;
  maxQuantity: number;
  name: string;
  sku: string | null;
}

interface OrderTrackingInfo {
  carrier: string;
  trackingNumber: string;
  trackingUrl: string;
  markAsShipped: boolean;
  markAsReadyForPickup: boolean;
}

@customElement("merchello-fulfillment-modal")
export class MerchelloFulfillmentModalElement extends UmbModalBaseElement<
  FulfillmentModalData,
  FulfillmentModalValue
> {
  @state() private _summary: FulfillmentSummaryDto | null = null;
  @state() private _isLoading: boolean = true;
  @state() private _errorMessage: string | null = null;
  @state() private _isCreating: boolean = false;
  @state() private _deletingShipmentId: string | null = null;
  @state() private _shipmentsCreated: number = 0;

  // Selection state per order (orderId -> Map of lineItemId -> SelectedItem)
  @state() private _selectedItems: Map<string, Map<string, SelectedItem>> = new Map();

  // Per-order tracking info
  @state() private _orderTrackingInfo: Map<string, OrderTrackingInfo> = new Map();

  // Collapsible state
  @state() private _expandedOrders: Set<string> = new Set();
  @state() private _existingShipmentsExpanded: boolean = false;

  #isConnected = false;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadFulfillmentSummary();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadFulfillmentSummary(preserveError: boolean = false): Promise<void> {
    const existingError = preserveError ? this._errorMessage : null;
    this._isLoading = true;
    if (!preserveError) {
      this._errorMessage = null;
    }

    const { data, error } = await MerchelloApi.getFulfillmentSummary(this.data!.invoiceId);

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    this._summary = data ?? null;
    this._errorMessage = existingError;
    this._isLoading = false;

    // Initialize state for non-cancelled orders with remaining items
    if (this._summary) {
      const newTrackingInfo = new Map<string, OrderTrackingInfo>();
      const newExpanded = new Set<string>();
      const newSelectedItems = new Map<string, Map<string, SelectedItem>>();

      for (const order of this._summary.orders) {
        if (order.isCancelled) continue;
        const hasRemainingItems = order.lineItems.some((li) => li.remainingQuantity > 0);
        if (hasRemainingItems) {
          newTrackingInfo.set(order.orderId, {
            carrier: "",
            trackingNumber: "",
            trackingUrl: "",
            markAsShipped: false,
            markAsReadyForPickup: Boolean(order.isLocalPickup),
          });
          newExpanded.add(order.orderId);

          // Pre-select all remaining items by default
          const orderSelections = new Map<string, SelectedItem>();
          for (const item of order.lineItems) {
            if (item.remainingQuantity > 0) {
              orderSelections.set(item.id, {
                lineItemId: item.id,
                quantity: item.remainingQuantity,
                quantityInput: String(item.remainingQuantity),
                maxQuantity: item.remainingQuantity,
                name: getProductDisplayName(item.productRootName, item.name) || localizeTerm(this, "merchelloCommon_unknown", "Unknown"),
                sku: item.sku,
              });
            }
          }
          newSelectedItems.set(order.orderId, orderSelections);
        }
      }

      this._orderTrackingInfo = newTrackingInfo;
      this._expandedOrders = newExpanded;
      this._selectedItems = newSelectedItems;
    }
  }

  private _toggleOrderExpanded(orderId: string): void {
    const newExpanded = new Set(this._expandedOrders);
    if (newExpanded.has(orderId)) {
      newExpanded.delete(orderId);
    } else {
      newExpanded.add(orderId);
    }
    this._expandedOrders = newExpanded;
  }

  private _updateOrderTracking<K extends keyof OrderTrackingInfo>(
    orderId: string,
    field: K,
    value: OrderTrackingInfo[K]
  ): void {
    const current = this._orderTrackingInfo.get(orderId);
    if (!current) return;

    const updated: OrderTrackingInfo = { ...current, [field]: value };
    const newMap = new Map(this._orderTrackingInfo);
    newMap.set(orderId, updated);
    this._orderTrackingInfo = newMap;
    if (this._errorMessage) {
      this._errorMessage = null;
    }
  }

  private _toggleItemSelection(orderId: string, item: FulfillmentLineItemDto): void {
    const orderSelections = this._selectedItems.get(orderId) ?? new Map();

    if (orderSelections.has(item.id)) {
      orderSelections.delete(item.id);
    } else {
      orderSelections.set(item.id, {
        lineItemId: item.id,
        quantity: item.remainingQuantity,
        quantityInput: String(item.remainingQuantity),
        maxQuantity: item.remainingQuantity,
        name: getProductDisplayName(item.productRootName, item.name) || localizeTerm(this, "merchelloCommon_unknown", "Unknown"),
        sku: item.sku,
      });
    }

    this._selectedItems.set(orderId, orderSelections);
    this._selectedItems = new Map(this._selectedItems); // Trigger reactivity
  }

  private _handleQuantityInput(orderId: string, lineItemId: string, rawValue: string): void {
    const orderSelections = this._selectedItems.get(orderId);
    if (!orderSelections) return;

    const item = orderSelections.get(lineItemId);
    if (!item) return;

    const parsed = parseInt(rawValue, 10);
    const nextQty = Number.isFinite(parsed)
      ? Math.max(1, Math.min(parsed, item.maxQuantity))
      : item.quantity;

    orderSelections.set(lineItemId, {
      ...item,
      quantity: nextQty,
      quantityInput: rawValue,
    });

    this._selectedItems = new Map(this._selectedItems);
  }

  private _handleQuantityBlur(orderId: string, lineItemId: string): void {
    const orderSelections = this._selectedItems.get(orderId);
    if (!orderSelections) return;

    const item = orderSelections.get(lineItemId);
    if (!item) return;

    const parsed = parseInt(item.quantityInput, 10);
    const clamped = Number.isFinite(parsed)
      ? Math.max(1, Math.min(parsed, item.maxQuantity))
      : 1;

    orderSelections.set(lineItemId, {
      ...item,
      quantity: clamped,
      quantityInput: String(clamped),
    });

    this._selectedItems = new Map(this._selectedItems);
  }

  private _selectAllItems(orderId: string): void {
    const order = this._summary?.orders.find((o) => o.orderId === orderId);
    if (!order) return;

    const orderSelections = new Map<string, SelectedItem>();
    for (const item of order.lineItems) {
      if (item.remainingQuantity > 0) {
        orderSelections.set(item.id, {
          lineItemId: item.id,
          quantity: item.remainingQuantity,
          quantityInput: String(item.remainingQuantity),
          maxQuantity: item.remainingQuantity,
          name: getProductDisplayName(item.productRootName, item.name) || localizeTerm(this, "merchelloCommon_unknown", "Unknown"),
          sku: item.sku,
        });
      }
    }

    this._selectedItems.set(orderId, orderSelections);
    this._selectedItems = new Map(this._selectedItems);
  }

  private _clearSelection(orderId: string): void {
    this._selectedItems.set(orderId, new Map());
    this._selectedItems = new Map(this._selectedItems);
  }

  private _getSelectedCount(orderId: string): number {
    return this._selectedItems.get(orderId)?.size ?? 0;
  }

  private _getTotalSelectedQuantity(orderId: string): number {
    const orderSelections = this._selectedItems.get(orderId);
    if (!orderSelections) return 0;
    return Array.from(orderSelections.values()).reduce((sum, item) => sum + item.quantity, 0);
  }

  private _getOrdersWithRemainingItems(): OrderFulfillmentDto[] {
    if (!this._summary) return [];
    return this._summary.orders.filter(
      (order) => !order.isCancelled && order.lineItems.some((li) => li.remainingQuantity > 0)
    );
  }

  private _getOrdersWithSelections(): OrderFulfillmentDto[] {
    return this._getOrdersWithRemainingItems().filter(
      (order) => this._getSelectedCount(order.orderId) > 0
    );
  }

  private _getTotalItemsToShip(): number {
    let total = 0;
    for (const order of this._getOrdersWithSelections()) {
      total += this._getTotalSelectedQuantity(order.orderId);
    }
    return total;
  }

  private _getAllExistingShipments(): { shipment: ShipmentDetailDto; warehouseName: string }[] {
    if (!this._summary) return [];
    const shipments: { shipment: ShipmentDetailDto; warehouseName: string }[] = [];
    for (const order of this._summary.orders) {
      for (const shipment of order.shipments) {
        shipments.push({ shipment, warehouseName: order.warehouseName });
      }
    }
    return shipments;
  }

  private async _createAllShipments(): Promise<void> {
    if (this._isCreating) return;
    const ordersToShip = this._getOrdersWithSelections();
    if (ordersToShip.length === 0) return;

    // Validate tracking URLs before creating any shipments
    for (const order of ordersToShip) {
      const trackingInfo = this._orderTrackingInfo.get(order.orderId);
      const rawUrl = trackingInfo?.trackingUrl?.trim() ?? "";
      if (rawUrl && !getSafeHttpUrl(rawUrl)) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloOrders_trackingUrlErrorWithWarehouse",
          "%0%: Tracking URL must start with http:// or https://",
          order.warehouseName,
        );
        return;
      }
    }

    this._isCreating = true;
    this._errorMessage = null;

    let successCount = 0;
    const errors: string[] = [];

    for (const order of ordersToShip) {
      // Check connection status before each iteration
      if (!this.#isConnected) return;

      const trackingInfo = this._orderTrackingInfo.get(order.orderId);
      const orderSelections = this._selectedItems.get(order.orderId);

      if (!orderSelections || orderSelections.size === 0) continue;

      // Build line items from selections
      const lineItems: Record<string, number> = {};
      for (const [lineItemId, item] of orderSelections) {
        const clamped = Math.max(1, Math.min(item.quantity, item.maxQuantity));
        lineItems[lineItemId] = clamped;
      }

      const request: CreateShipmentDto = order.isLocalPickup
        ? {
            lineItems,
            markAsReadyForPickup: trackingInfo?.markAsReadyForPickup ?? true,
          }
        : {
            lineItems,
            carrier: trackingInfo?.carrier.trim() || undefined,
            trackingNumber: trackingInfo?.trackingNumber.trim() || undefined,
            trackingUrl: trackingInfo?.trackingUrl.trim() || undefined,
            markAsShipped: trackingInfo?.markAsShipped ?? false,
          };

      const { error } = await MerchelloApi.createShipment(order.orderId, request);

      if (error) {
        errors.push(`${order.warehouseName}: ${error.message}`);
      } else {
        successCount++;
      }
    }

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    this._isCreating = false;
    this._shipmentsCreated += successCount;
    if (successCount > 0) {
      this.modalContext?.setValue({
        shipmentsCreated: this._shipmentsCreated,
        hasChanges: true,
      });
    }

    if (successCount > 0) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline:
            successCount === 1
              ? localizeTerm(this, "merchelloOrders_shipmentsCreatedSingular", "%0% shipment created", successCount)
              : localizeTerm(this, "merchelloOrders_shipmentsCreatedPlural", "%0% shipments created", successCount),
          message:
            errors.length > 0
              ? errors.length === 1
                ? localizeTerm(
                    this,
                    "merchelloOrders_shipmentsFailedCountSingular",
                    "%0% shipment could not be created.",
                    errors.length,
                  )
                : localizeTerm(
                    this,
                    "merchelloOrders_shipmentsFailedCountPlural",
                    "%0% shipments could not be created.",
                    errors.length,
                  )
              : localizeTerm(this, "merchelloOrders_shipmentDetailsSaved", "Shipment details have been saved."),
        },
      });
    }

    if (errors.length > 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_someShipmentsFailed",
        "Some shipments failed: %0%",
        errors.join("; "),
      );
    }

    // Reload to show updated state while preserving any creation errors
    await this._loadFulfillmentSummary(errors.length > 0);
  }

  private async _deleteShipment(shipmentId: string): Promise<void> {
    if (this._deletingShipmentId) return;

    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloOrders_deleteConfirmUnavailable",
            "Confirmation modal is unavailable. Please refresh and try again.",
          ),
        },
      });
      return;
    }

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_deleteShipmentHeadline", "Delete Shipment"),
        content: localizeTerm(
          this,
          "merchelloOrders_deleteShipmentConfirm",
          "Delete this shipment? Its items will be released back to unfulfilled.",
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    this._deletingShipmentId = shipmentId;
    const { error } = await MerchelloApi.deleteShipment(shipmentId);

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;
    this._deletingShipmentId = null;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_shipmentDeleted", "Shipment deleted"),
        message: localizeTerm(
          this,
          "merchelloOrders_shipmentDeletedMessage",
          "Items have been released back to unfulfilled.",
        ),
      },
    });

    this.modalContext?.setValue({
      shipmentsCreated: this._shipmentsCreated,
      hasChanges: true,
    });

    // Reload the summary
    await this._loadFulfillmentSummary();
  }

  private _handleClose(): void {
    const existing = this.modalContext?.getValue();
    this.modalContext?.setValue({
      shipmentsCreated: this._shipmentsCreated,
      hasChanges: existing?.hasChanges || this._shipmentsCreated > 0,
    });
    this.modalContext?.submit();
  }


  private _renderShipmentCard(order: OrderFulfillmentDto): unknown {
    const remainingItems = order.lineItems.filter((li) => li.remainingQuantity > 0);
    if (remainingItems.length === 0) return nothing;

    const isExpanded = this._expandedOrders.has(order.orderId);
    const trackingInfo = this._orderTrackingInfo.get(order.orderId);
    const orderSelections = this._selectedItems.get(order.orderId) ?? new Map();
    const selectedCount = this._getSelectedCount(order.orderId);
    const totalSelected = this._getTotalSelectedQuantity(order.orderId);
    const totalRemaining = remainingItems.reduce((sum, li) => sum + li.remainingQuantity, 0);

    const selectAllLabel = localizeTerm(this, "merchelloCommon_selectAll", "Select all");
    const clearLabel = localizeTerm(this, "merchelloCommon_clear", "Clear");
    const carrierLabel = localizeTerm(this, "merchelloOrders_carrier", "Carrier");
    const trackingNumberLabel = localizeTerm(this, "merchelloOrders_trackingNumber", "Tracking Number");
    const trackingUrlLabel = localizeTerm(this, "merchelloOrders_trackingUrl", "Tracking URL");
    const markShippedLabel = localizeTerm(
      this,
      "merchelloOrders_markAsShippedImmediately",
      "Mark as shipped immediately",
    );

    return html`
      <div class="shipment-card ${selectedCount > 0 ? "has-selection" : ""}">
        <button
          type="button"
          class="shipment-header"
          aria-expanded=${isExpanded ? "true" : "false"}
          @click=${() => this._toggleOrderExpanded(order.orderId)}
        >
          <div class="header-info">
            <uui-icon name="${isExpanded ? "icon-navigation-down" : "icon-navigation-right"}"></uui-icon>
            <span class="warehouse-name">
              ${isSimpleMode() ? localizeTerm(this, "merchelloOrders_shipment", "Shipment") : order.warehouseName}
            </span>
            <span class="item-count">
              ${selectedCount > 0
                ? localizeTerm(
                    this,
                    "merchelloOrders_selectedOfRemaining",
                    "%0% of %1% selected",
                    totalSelected,
                    totalRemaining,
                  )
                : order.isLocalPickup
                  ? localizeTerm(
                      this,
                      "merchelloOrders_itemsToPrepareCount",
                      "%0% to prepare",
                      formatItemCount(totalRemaining),
                    )
                  : localizeTerm(
                      this,
                      "merchelloOrders_itemsToShipCount",
                      "%0% to ship",
                      formatItemCount(totalRemaining),
                    )}
            </span>
          </div>
          <div class="header-meta">
            <span class="delivery-method">${order.deliveryMethod}</span>
          </div>
        </button>

        ${isExpanded
          ? html`
              <div class="shipment-content">
                ${order.fulfilmentProviderName
                  ? html`
                      <div class="provider-notice" role="status">
                        <uui-icon name="icon-info"></uui-icon>
                        <span>
                          ${order.fulfilmentProviderReference
                            ? localizeTerm(
                                this,
                                "merchelloOrders_managedByProviderWithRef",
                                "Managed by %0% (Ref: %1%). Create a manual shipment only if fulfilling outside the provider.",
                                order.fulfilmentProviderName,
                                order.fulfilmentProviderReference,
                              )
                            : localizeTerm(
                                this,
                                "merchelloOrders_managedByProvider",
                                "Managed by %0%. Create a manual shipment only if fulfilling outside the provider.",
                                order.fulfilmentProviderName,
                              )}
                        </span>
                      </div>
                    `
                  : nothing}
                <div class="items-section">
                  <div class="items-header">
                    <h4>
                      ${order.isLocalPickup
                        ? localizeTerm(this, "merchelloOrders_itemsForPickupHeading", "Items for pickup")
                        : localizeTerm(this, "merchelloOrders_itemsToShipHeading", "Items to ship")}
                    </h4>
                    <div class="selection-actions">
                      <uui-button
                        look="secondary"
                        compact
                        label=${selectAllLabel}
                        @click=${() => this._selectAllItems(order.orderId)}
                      >
                        ${selectAllLabel}
                      </uui-button>
                      ${selectedCount > 0
                        ? html`
                            <uui-button
                              look="secondary"
                              compact
                              label=${clearLabel}
                              @click=${() => this._clearSelection(order.orderId)}
                            >
                              ${clearLabel}
                            </uui-button>
                          `
                        : nothing}
                    </div>
                  </div>
                  <div class="items-list">
                    ${remainingItems.map((item) => this._renderLineItem(order.orderId, item, orderSelections))}
                  </div>
                </div>

                ${selectedCount > 0
                  ? order.isLocalPickup
                    ? html`
                        <div class="tracking-section">
                          <h4>${localizeTerm(this, "merchelloOrders_localPickupHeading", "Click & Collect (Local Pickup)")}</h4>
                          ${order.pickupAddressSummary
                            ? html`<p class="pickup-summary-note">${order.pickupAddressSummary}</p>`
                            : nothing}
                          <div class="ship-now-option">
                            <uui-checkbox
                              label=${localizeTerm(
                                this,
                                "merchelloOrders_markAsReadyForPickupImmediately",
                                "Mark as ready for pickup immediately (notifies customer)",
                              )}
                              ?checked=${trackingInfo?.markAsReadyForPickup ?? true}
                              @change=${(e: Event) =>
                                this._updateOrderTracking(
                                  order.orderId,
                                  "markAsReadyForPickup",
                                  (e.target as HTMLInputElement).checked,
                                )}
                            >
                              ${localizeTerm(
                                this,
                                "merchelloOrders_markAsReadyForPickupImmediately",
                                "Mark as ready for pickup immediately (notifies customer)",
                              )}
                            </uui-checkbox>
                          </div>
                        </div>
                      `
                    : html`
                      <div class="tracking-section">
                        <h4>${localizeTerm(this, "merchelloOrders_trackingInfoOptionalHeading", "Tracking Information (optional)")}</h4>
                        <div class="tracking-fields">
                          <umb-property-layout label=${carrierLabel}>
                            <uui-input
                              slot="editor"
                              label=${carrierLabel}
                              type="text"
                              placeholder=${localizeTerm(this, "merchelloOrders_carrierPlaceholder", "e.g., UPS, FedEx, DHL")}
                              .value=${trackingInfo?.carrier ?? ""}
                              @input=${(e: Event) =>
                                this._updateOrderTracking(
                                  order.orderId,
                                  "carrier",
                                  (e.target as HTMLInputElement).value
                                )}>
                            </uui-input>
                          </umb-property-layout>
                          <umb-property-layout label=${trackingNumberLabel}>
                            <uui-input
                              slot="editor"
                              label=${localizeTerm(this, "merchelloOrders_trackingNumberLabel", "Tracking number")}
                              type="text"
                              placeholder=${localizeTerm(
                                this,
                                "merchelloOrders_trackingNumberExample",
                                "e.g., 1Z999AA10123456784",
                              )}
                              .value=${trackingInfo?.trackingNumber ?? ""}
                              @input=${(e: Event) =>
                                this._updateOrderTracking(
                                  order.orderId,
                                  "trackingNumber",
                                  (e.target as HTMLInputElement).value
                                )}>
                            </uui-input>
                          </umb-property-layout>
                          <umb-property-layout label=${trackingUrlLabel}>
                            <uui-input
                              slot="editor"
                              label=${trackingUrlLabel}
                              type="url"
                              placeholder="https://..."
                              .value=${trackingInfo?.trackingUrl ?? ""}
                              @input=${(e: Event) =>
                                this._updateOrderTracking(
                                  order.orderId,
                                  "trackingUrl",
                                  (e.target as HTMLInputElement).value
                                )}>
                            </uui-input>
                          </umb-property-layout>
                          <div class="ship-now-option">
                            <uui-checkbox
                              label=${markShippedLabel}
                              ?checked=${trackingInfo?.markAsShipped ?? false}
                              @change=${(e: Event) =>
                                this._updateOrderTracking(
                                  order.orderId,
                                  "markAsShipped",
                                  (e.target as HTMLInputElement).checked
                                )}
                            >
                              ${markShippedLabel}
                            </uui-checkbox>
                          </div>
                        </div>
                      </div>
                    `
                  : nothing}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderLineItem(
    orderId: string,
    item: FulfillmentLineItemDto,
    orderSelections: Map<string, SelectedItem>
  ): unknown {
    const isSelected = orderSelections.has(item.id);
    const selectedItem = orderSelections.get(item.id);
    const addons = item.addons ?? [];

    return html`
      <div class="item-row ${isSelected ? "selected" : ""}">
        <uui-checkbox
          ?checked=${isSelected}
          @change=${() => this._toggleItemSelection(orderId, item)}
          aria-label=${localizeTerm(
            this,
            "merchelloOrders_selectItemLabel",
            "Select %0%",
            getProductDisplayName(item.productRootName, item.name) || localizeTerm(this, "merchelloOrders_itemFallback", "item"),
          )}
        ></uui-checkbox>
        <div class="item-identity-wrap">
          <merchello-line-item-identity
            .mediaKey=${item.imageUrl ?? null}
            name=${item.productRootName || item.name || ""}
            .selectedOptions=${item.selectedOptions ?? []}
            sku=${item.sku || ""}
            size="medium">
          </merchello-line-item-identity>
          ${addons.length > 0
            ? html`
                <div class="item-addons">
                  ${addons.map(
                    (addon) => html`
                      <span class="item-addon-pill">+ ${addon.name}${addon.quantity > 1 ? ` (x${addon.quantity})` : ""}</span>
                    `
                  )}
                </div>
              `
            : nothing}
        </div>
        <div class="item-quantity">
          ${isSelected
            ? html`
                <uui-input
                  type="number"
                  min="1"
                  max="${item.remainingQuantity}"
                  .value=${selectedItem?.quantityInput ?? String(item.remainingQuantity)}
                  @input=${(e: Event) =>
                    this._handleQuantityInput(
                      orderId,
                      item.id,
                      (e.target as HTMLInputElement).value
                    )}
                  @blur=${() => this._handleQuantityBlur(orderId, item.id)}
                  @click=${(e: Event) => e.stopPropagation()}
                  label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
                ></uui-input>
                <span class="qty-label">/ ${item.remainingQuantity}</span>
              `
            : html`<span class="qty-available">
                ${localizeTerm(this, "merchelloOrders_availableCount", "%0% available", item.remainingQuantity)}
              </span>`}
        </div>
      </div>
    `;
  }

  private _renderExistingShipmentsSection(): unknown {
    const existingShipments = this._getAllExistingShipments();
    if (existingShipments.length === 0) return nothing;

    return html`
      <div class="existing-shipments-section">
        <button
          type="button"
          class="section-header"
          aria-expanded=${this._existingShipmentsExpanded ? "true" : "false"}
          @click=${() => (this._existingShipmentsExpanded = !this._existingShipmentsExpanded)}
        >
          <uui-icon
            name="${this._existingShipmentsExpanded ? "icon-navigation-down" : "icon-navigation-right"}"
          ></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloOrders_existingShipmentsCount",
              "Existing Shipments (%0%)",
              existingShipments.length,
            )}
          </span>
        </button>

        ${this._existingShipmentsExpanded
          ? html`
              <div class="existing-shipments-list">
                ${existingShipments.map(({ shipment, warehouseName }) => {
                  const safeTrackingUrl = getSafeHttpUrl(shipment.trackingUrl);
                  const totalQty = shipment.lineItems.reduce((sum, li) => sum + li.quantity, 0);
                  const isDeleting = this._deletingShipmentId === shipment.id;
                  return html`
                    <div class="existing-shipment-card">
                      <div class="existing-shipment-header">
                        <span class="shipment-status-badge ${shipment.statusCssClass}">
                          ${localizeStatusLabel(this, shipment.statusLabel, shipment.statusCssClass)}
                        </span>
                        <span class="carrier">
                          ${shipment.isLocalPickup
                            ? localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup")
                            : shipment.carrier || localizeTerm(this, "merchelloOrders_noCarrier", "No carrier")}
                        </span>
                        ${shipment.trackingNumber
                          ? html`<span class="tracking">${shipment.trackingNumber}</span>`
                          : nothing}
                        <span class="date">${formatShortDate(shipment.dateCreated)}</span>
                      </div>
                      <div class="existing-shipment-meta">
                        ${!isSimpleMode() ? html`<span class="warehouse">${warehouseName}</span>` : nothing}
                        <span class="item-count">${formatItemCount(totalQty)}</span>
                      </div>
                      <div class="existing-shipment-actions">
                        ${safeTrackingUrl
                          ? html`
                              <a href=${safeTrackingUrl} target="_blank" rel="noopener noreferrer" class="track-link">
                                ${localizeTerm(this, "merchelloOrders_track", "Track")}
                              </a>
                            `
                          : nothing}
                        ${shipment.status === ShipmentStatus.Preparing || shipment.status === ShipmentStatus.Cancelled
                          ? html`
                              <uui-button
                                look="secondary"
                                color="danger"
                                compact
                                label=${localizeTerm(this, "merchelloOrders_deleteShipmentLabel", "Delete shipment")}
                                ?disabled=${isDeleting}
                                @click=${() => this._deleteShipment(shipment.id)}
                              >
                                ${isDeleting
                                  ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                                  : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                              </uui-button>
                            `
                          : nothing}
                      </div>
                    </div>
                  `;
                })}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderLoadingState(): unknown {
    return html`
      <div class="loading">
        <uui-loader></uui-loader>
      </div>
    `;
  }

  private _renderErrorState(): unknown {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <div class="error">
        <uui-icon name="icon-alert"></uui-icon>
        ${this._errorMessage}
        <uui-button look="secondary" label=${retryLabel} @click=${this._loadFulfillmentSummary}>
          ${retryLabel}
        </uui-button>
      </div>
    `;
  }

  private _renderAllFulfilledState(): unknown {
    const hasPreparingItems = this._summary?.orders.some((o) =>
      o.lineItems.some((li) => li.preparingQuantity > 0),
    );
    const isAllPickup =
      (this._summary?.orders.length ?? 0) > 0 &&
      (this._summary?.orders.every((o) => o.isLocalPickup) ?? false);

    return html`
      <div class="all-fulfilled">
        <uui-icon name="icon-check"></uui-icon>
        <h3>
          ${hasPreparingItems
            ? isAllPickup
              ? localizeTerm(this, "merchelloOrders_allPickupItemsAssigned", "All items assigned to pickups")
              : localizeTerm(this, "merchelloOrders_allItemsAssigned", "All items assigned to shipments")
            : localizeTerm(this, "merchelloOrders_allItemsFulfilled", "All items fulfilled")}
        </h3>
        <p>
          ${hasPreparingItems
            ? isAllPickup
              ? localizeTerm(
                  this,
                  "merchelloOrders_allPickupItemsAssignedDescription",
                  "All items are being prepared for local pickup. Mark pickups as ready or collected to complete fulfilment.",
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_allItemsAssignedDescription",
                  "All items are in shipments being prepared. Mark shipments as shipped to complete fulfilment.",
                )
            : isAllPickup
              ? localizeTerm(
                  this,
                  "merchelloOrders_allPickupItemsFulfilledDescription",
                  "All items in this order have been prepared or collected for pickup.",
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_allItemsFulfilledDescription",
                  "All items in this order have been shipped.",
                )}
        </p>
      </div>
    `;
  }

  private _renderOutstandingPaymentWarning(): unknown {
    if (this.data?.isRefundedInFull) {
      return html`
        <div class="payment-warning" role="status" aria-live="polite">
          <uui-icon name="icon-alert"></uui-icon>
          <div class="payment-warning-content">
            <strong>${localizeTerm(this, "merchelloOrders_orderRefundedInFull", "This order was refunded in full")}</strong>
            <p>${localizeTerm(this, "merchelloOrders_canStillCreateShipments", "You can still create shipments.")}</p>
          </div>
        </div>
      `;
    }

    if (!this.data?.hasOutstandingBalance) {
      return nothing;
    }

    const paymentStatus = this.data.paymentStatusDisplay?.trim();
    const balanceDue = this.data.balanceDue;
    const hasBalanceDue = typeof balanceDue === "number" && balanceDue > 0;
    const formattedBalanceDue = hasBalanceDue
      ? formatCurrency(
          balanceDue,
          this.data.currencyCode,
          this.data.currencySymbol
        )
      : null;

    return html`
      <div class="payment-warning" role="status" aria-live="polite">
        <uui-icon name="icon-alert"></uui-icon>
        <div class="payment-warning-content">
          <strong>${localizeTerm(this, "merchelloOrders_paymentOutstandingHeading", "Payment outstanding")}</strong>
          <p>
            ${paymentStatus
              ? `${localizeStatusLabel(this, paymentStatus)}.`
              : localizeTerm(this, "merchelloOrders_invoiceNotFullyPaid", "This invoice is not fully paid.")}
            ${localizeTerm(this, "merchelloOrders_canStillCreateShipments", "You can still create shipments.")}
            ${formattedBalanceDue
              ? localizeTerm(
                  this,
                  "merchelloOrders_outstandingBalanceAmount",
                  "Outstanding balance: %0%.",
                  formattedBalanceDue,
                )
              : nothing}
          </p>
        </div>
      </div>
    `;
  }

  private _renderMainContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (!this._summary && this._errorMessage) {
      return this._renderErrorState();
    }
    if (!this._summary) {
      return html`<div class="empty-message">
        ${localizeTerm(this, "merchelloOrders_noOrderDataAvailable", "No order data available")}
      </div>`;
    }

    const ordersWithRemaining = this._getOrdersWithRemainingItems();
    const hasItemsToShip = ordersWithRemaining.length > 0;

    return html`
      ${this._errorMessage
        ? html`
            <div class="error" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._errorMessage}</span>
            </div>
          `
        : nothing}

      <div class="status-bar">
        <span class="status-label">${localizeTerm(this, "merchelloOrders_overallStatusLabel", "Overall Status:")}</span>
        <span class="status-badge ${this._summary.overallStatusCssClass}">
          ${localizeFulfilmentStatusLabel(this, this._summary.overallStatus)}
        </span>
      </div>

      ${this._renderOutstandingPaymentWarning()}

      ${hasItemsToShip
        ? html`
            <div class="shipments-to-create">
              <h3>${localizeTerm(this, "merchelloOrders_shipmentsToCreateHeading", "Shipments to Create")}</h3>
              <p class="description">
                ${localizeTerm(
                  this,
                  "merchelloOrders_shipmentsToCreateDescription",
                  "Select the items to include in each shipment. Items are pre-selected by default.",
                )}
              </p>
              <div class="shipment-cards">
                ${ordersWithRemaining.map((order) => this._renderShipmentCard(order))}
              </div>
            </div>
          `
        : this._renderAllFulfilledState()}

      ${this._renderExistingShipmentsSection()}
    `;
  }

  override render() {
    const ordersWithSelections = this._getOrdersWithSelections();
    const totalItemsToShip = this._getTotalItemsToShip();
    const hasSelections = ordersWithSelections.length > 0;
    const allSelectedPickup = hasSelections && ordersWithSelections.every((o) => o.isLocalPickup);
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    const headline = this._summary?.invoiceNumber
      ? localizeTerm(this, "merchelloOrders_fulfilOrderHeadline", "Fulfil Order %0%", this._summary.invoiceNumber)
      : localizeTerm(this, "merchelloOrders_fulfilOrderHeadlineGeneric", "Fulfil Order");
    const primaryActionLabel = allSelectedPickup
      ? localizeTerm(this, "merchelloOrders_preparePickup", "Prepare Pickup")
      : localizeTerm(this, "merchelloOrders_createShipmentsLabel", "Create Shipments");

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._renderMainContent()}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${closeLabel}
            ?disabled=${this._isCreating}
            @click=${this._handleClose}
            ${!hasSelections ? umbFocus() : nothing}
          >
            ${closeLabel}
          </uui-button>
          ${hasSelections
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${primaryActionLabel}
                  ?disabled=${this._isCreating}
                  @click=${this._createAllShipments}
                  ${umbFocus()}
                >
                  ${this._isCreating
                    ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
                    : allSelectedPickup
                      ? ordersWithSelections.length === 1
                        ? localizeTerm(
                            this,
                            "merchelloOrders_preparePickupCountSingular",
                            "Prepare %0% Pickup (%1%)",
                            ordersWithSelections.length,
                            formatItemCount(totalItemsToShip),
                          )
                        : localizeTerm(
                            this,
                            "merchelloOrders_preparePickupCountPlural",
                            "Prepare %0% Pickups (%1%)",
                            ordersWithSelections.length,
                            formatItemCount(totalItemsToShip),
                          )
                      : ordersWithSelections.length === 1
                        ? localizeTerm(
                            this,
                            "merchelloOrders_createShipmentsCountSingular",
                            "Create %0% Shipment (%1%)",
                            ordersWithSelections.length,
                            formatItemCount(totalItemsToShip),
                          )
                        : localizeTerm(
                            this,
                            "merchelloOrders_createShipmentsCountPlural",
                            "Create %0% Shipments (%1%)",
                            ordersWithSelections.length,
                            formatItemCount(totalItemsToShip),
                          )}
                </uui-button>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-2);
    }

    .error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .status-bar {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-4);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border-radius: var(--uui-border-radius);
    }

    .status-label {
      font-weight: 500;
    }

    .status-badge {
      display: inline-block;
      padding: 2px 8px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 500;
    }

    .status-badge.unfulfilled {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-badge.processing {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-badge.partial {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-badge.fulfilled {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .payment-warning {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: flex-start;
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      --uui-icon-color: var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
    }

    .payment-warning uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      font-size: 1.25rem;
      flex-shrink: 0;
      margin-top: 2px;
    }

    .provider-notice {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: 0.875rem;
      color: var(--uui-color-text);
    }

    .provider-notice uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--uui-color-interactive);
    }

    .pickup-summary-note {
      margin: 0 0 var(--uui-size-space-2);
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      line-height: 1.45;
    }

    .payment-warning-content strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
    }

    .payment-warning-content p {
      margin: 0;
      line-height: 1.4;
    }

    .shipments-to-create h3 {
      margin: 0 0 var(--uui-size-space-2);
      font-size: 1rem;
      font-weight: 600;
    }

    .shipments-to-create .description {
      margin: 0 0 var(--uui-size-space-4);
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .shipment-cards {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .shipment-card {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow: hidden;
    }

    .shipment-card.has-selection {
      border-color: var(--uui-color-positive);
    }

    .shipment-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      width: 100%;
      border: none;
      font: inherit;
      color: inherit;
      text-align: start;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      cursor: pointer;
    }

    .shipment-header:hover {
      background: var(--uui-color-surface-emphasis);
    }

    .shipment-header:focus-visible,
    .existing-shipments-section .section-header:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: -2px;
    }

    .header-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .warehouse-name {
      font-weight: 600;
    }

    .item-count {
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .header-meta {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .delivery-method {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .shipment-content {
      padding: var(--uui-size-space-4);
    }

    .items-section {
      margin-bottom: var(--uui-size-space-4);
    }

    .items-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-2);
    }

    .items-header h4,
    .tracking-section h4 {
      margin: 0;
      font-size: 0.75rem;
      font-weight: 600;
      text-transform: uppercase;
      color: var(--uui-color-text-alt);
    }

    .selection-actions {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .items-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-2);
    }

    .item-row {
      display: grid;
      grid-template-columns: auto 1fr auto;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
    }

    .item-row.selected {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .item-row.selected merchello-line-item-identity {
      --line-item-color: var(--uui-color-selected-contrast, #fff);
      --line-item-secondary-color: var(--uui-color-selected-contrast, #fff);
    }

    .item-row.selected .qty-label {
      color: var(--uui-color-selected-contrast, #fff);
      opacity: 0.8;
    }

    .item-identity-wrap {
      min-width: 0;
    }

    .item-addons {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-1);
      margin-top: var(--uui-size-space-1);
    }

    .item-addon-pill {
      display: inline-block;
      font-size: 0.75rem;
      padding: 1px 6px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text);
    }

    merchello-line-item-identity {
      flex: 1;
      min-width: 0;
    }

    .item-quantity {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .item-quantity uui-input {
      width: 72px;
      text-align: center;
    }

    .ship-now-option {
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
      margin-top: var(--uui-size-space-2);
    }

    .qty-label {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .qty-available {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .tracking-section {
      padding-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
    }

    .tracking-section h4 {
      margin-bottom: var(--uui-size-space-2);
    }

    .tracking-fields {
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
    }

    .tracking-fields umb-property-layout {
      --umb-property-layout-label-width: 140px;
    }

    .tracking-fields umb-property-layout:first-child {
      padding-top: 0;
    }

    .tracking-fields umb-property-layout:last-child {
      padding-bottom: 0;
    }

    .tracking-fields umb-property-layout uui-input {
      width: 100%;
    }

    .all-fulfilled {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-4);
      text-align: center;
      background: var(--uui-color-surface);
      border-radius: var(--uui-border-radius);
    }

    .all-fulfilled uui-icon {
      font-size: 48px;
      color: var(--uui-color-positive);
      margin-bottom: var(--uui-size-space-4);
    }

    .all-fulfilled h3 {
      margin: 0 0 var(--uui-size-space-2);
      font-size: 1.25rem;
      color: var(--uui-color-positive);
    }

    .all-fulfilled p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .existing-shipments-section {
      margin-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
      padding-top: var(--uui-size-space-4);
    }

    .existing-shipments-section .section-header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      width: 100%;
      border: none;
      background: transparent;
      font: inherit;
      color: inherit;
      text-align: start;
      cursor: pointer;
      font-weight: 500;
      padding: var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
    }

    .shipment-status-badge {
      padding: 2px 8px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 600;
      text-transform: capitalize;
    }

    .shipment-status-badge.preparing {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .shipment-status-badge.shipped,
    .shipment-status-badge.ready-for-pickup {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .shipment-status-badge.delivered,
    .shipment-status-badge.picked-up {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .shipment-status-badge.cancelled {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .existing-shipments-section .section-header:hover {
      background: var(--uui-color-surface-alt);
    }

    .existing-shipments-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
    }

    .existing-shipment-card {
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .existing-shipment-header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .existing-shipment-header .carrier {
      font-weight: 600;
    }

    .existing-shipment-header .tracking {
      font-family: monospace;
      font-size: 0.875rem;
      background: var(--uui-color-surface-alt);
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
    }

    .existing-shipment-header .date {
      margin-inline-start: auto;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .existing-shipment-meta {
      display: flex;
      gap: var(--uui-size-space-3);
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
    }

    .existing-shipment-actions {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .track-link {
      font-size: 0.875rem;
      color: var(--uui-color-interactive);
    }

    .empty-message {
      padding: var(--uui-size-space-4);
      text-align: center;
      color: var(--uui-color-text-alt);
      font-style: italic;
    }
  `,
  ];
}

export default MerchelloFulfillmentModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-fulfillment-modal": MerchelloFulfillmentModalElement;
  }
}

