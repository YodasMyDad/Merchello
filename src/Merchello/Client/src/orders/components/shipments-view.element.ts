import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { isSimpleMode } from "@api/store-settings.js";
import { formatCurrency, formatShortDate, getSafeHttpUrl } from "@shared/utils/formatting.js";
import type { FulfillmentSummaryDto, OrderDetailDto, ShipmentDetailDto } from "@orders/types/order.types.js";
import { ShipmentStatus } from "@orders/types/order.types.js";
import type { MerchelloOrdersWorkspaceContext } from "@orders/contexts/orders-workspace.context.js";
import { MERCHELLO_SHIPMENT_EDIT_MODAL } from "@orders/modals/shipment-edit-modal.token.js";
import { MERCHELLO_FULFILLMENT_MODAL } from "@orders/modals/fulfillment-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";
import { getShippingWarningState } from "@orders/utils/shipping-warning.utils.js";

// Import shared components
import "@shared/components/line-item-identity.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";

/** Tracking info for the inline Mark as Shipped form */
interface TrackingFormData {
  carrier: string;
  trackingNumber: string;
  trackingUrl: string;
}

@customElement("merchello-shipments-view")
export class MerchelloShipmentsViewElement extends UmbElementMixin(LitElement) {
  @property({ type: Number }) refreshTrigger: number = 0;

  @state() private _invoiceId: string | null = null;
  @state() private _fulfillmentData: FulfillmentSummaryDto | null = null;
  @state() private _isLoading: boolean = true;
  @state() private _errorMessage: string | null = null;
  /** Shipment ID currently showing the Mark as Shipped inline form */
  @state() private _expandedShipmentId: string | null = null;
  /** Tracking form data for the expanded shipment */
  @state() private _trackingForm: TrackingFormData = { carrier: "", trackingNumber: "", trackingUrl: "" };
  /** Shipment ID currently showing the inline Staff Pickup Confirmation panel */
  @state() private _expandedPickupShipmentId: string | null = null;
  /** Optional collector name for confirming local pickup */
  @state() private _pickedUpByInput: string = "";
  /** Whether a status update is in progress */
  @state() private _isUpdatingStatus: boolean = false;
  @state() private _deletingShipmentId: string | null = null;
  @state() private _hasOutstandingBalance: boolean = false;
  @state() private _isRefundedInFull: boolean = false;
  @state() private _paymentStatusDisplay: string = "";
  @state() private _balanceDue: number = 0;
  @state() private _currencyCode: string = "";
  @state() private _currencySymbol: string = "";
  @state() private _isCancelled: boolean = false;
  @state() private _canFulfill: boolean = false;

  #workspaceContext?: MerchelloOrdersWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;
  #lastOrderSnapshotKey: string | null = null;

  constructor() {
    super();
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloOrdersWorkspaceContext;
      if (!this.#workspaceContext) return;
      this.observe(this.#workspaceContext.order, (order) => {
        this._syncPaymentState(order);
        if (order?.id) {
          const snapshotKey = `${order.id}|${order.isCancelled}|${order.fulfillmentStatus}|${order.orders
            .map((o) => `${o.id}:${o.status}:${o.shipments.length}:${o.lineItems.length}`)
            .join(",")}`;
          if (order.id !== this._invoiceId || snapshotKey !== this.#lastOrderSnapshotKey) {
            this._invoiceId = order.id;
            this.#lastOrderSnapshotKey = snapshotKey;
            this._loadShipments();
          }
        }
      }, "_observeOrder");
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("refreshTrigger") && changedProperties.get("refreshTrigger") !== undefined && this._invoiceId) {
      this._loadShipments();
    }
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadShipments(): Promise<void> {
    if (!this._invoiceId) return;

    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getFulfillmentSummary(this._invoiceId);

    // Prevent state updates if component was disconnected or superseded during async operation
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
    } else {
      this._fulfillmentData = data ?? null;
    }

    this._isLoading = false;
  }

  private _syncPaymentState(order: OrderDetailDto | undefined): void {
    const { hasOutstandingBalance, isRefundedInFull } = getShippingWarningState(order);
    this._hasOutstandingBalance = hasOutstandingBalance;
    this._isRefundedInFull = isRefundedInFull;
    this._paymentStatusDisplay = order?.paymentStatusDisplay ?? "";
    this._balanceDue = order?.balanceDue ?? 0;
    this._currencyCode = order?.currencyCode ?? "";
    this._currencySymbol = order?.currencySymbol ?? "";
    this._isCancelled = order?.isCancelled ?? false;
    this._canFulfill = order?.canFulfill ?? false;
  }

  private async _openFulfillmentModal(): Promise<void> {
    if (!this.#modalManager || !this._invoiceId) return;

    const modal = this.#modalManager.open(this, MERCHELLO_FULFILLMENT_MODAL, {
      data: {
        invoiceId: this._invoiceId,
        hasOutstandingBalance: this._hasOutstandingBalance,
        isRefundedInFull: this._isRefundedInFull,
        paymentStatusDisplay: this._paymentStatusDisplay,
        balanceDue: this._balanceDue,
        currencyCode: this._currencyCode,
        currencySymbol: this._currencySymbol,
      },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result && (result.shipmentsCreated > 0 || result.hasChanges)) {
      await this._loadShipments();
      await this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private async _handleEditShipment(shipment: ShipmentDetailDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SHIPMENT_EDIT_MODAL, {
      data: { shipment },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isUpdated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_shipmentUpdated", "Shipment updated"),
          message: localizeTerm(this, "merchelloOrders_shipmentUpdatedMessage", "Tracking and delivery details saved."),
        },
      });
      await this._loadShipments();
      if (this._invoiceId) {
        await this.#workspaceContext?.load(this._invoiceId);
      }
    }
  }

  private async _handleDeleteShipment(shipment: ShipmentDetailDto): Promise<void> {
    if (this._deletingShipmentId) return;

    const localizedShipmentStatus = localizeStatusLabel(this, shipment.statusLabel, shipment.statusCssClass);
    const isActiveOrCompleted =
      shipment.status === ShipmentStatus.Shipped ||
      shipment.status === ShipmentStatus.Delivered ||
      shipment.status === ShipmentStatus.ReadyForPickup ||
      shipment.status === ShipmentStatus.PickedUp;
    const statusWarning = isActiveOrCompleted
      ? localizeTerm(
          this,
          "merchelloOrders_deleteShippedWarning",
          "This shipment is already marked as %0%. Deleting it will remove the record and release its items back to unfulfilled.",
          localizedShipmentStatus.toLowerCase(),
        )
      : localizeTerm(
          this,
          "merchelloOrders_deleteShipmentConfirm",
          "Delete this shipment? Its items will be released back to unfulfilled.",
        );

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_deleteShipmentHeadline", "Delete Shipment"),
        content: statusWarning,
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

    this._deletingShipmentId = shipment.id;
    const { error } = await MerchelloApi.deleteShipment(shipment.id);

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;
    this._deletingShipmentId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"), message: error.message },
      });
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

    this._loadShipments();
    // Reload the main order data too
    if (this._invoiceId) {
      this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private _toggleMarkAsShippedForm(shipment: ShipmentDetailDto): void {
    if (this._expandedShipmentId === shipment.id) {
      this._expandedShipmentId = null;
      this._trackingForm = { carrier: "", trackingNumber: "", trackingUrl: "" };
    } else {
      this._expandedShipmentId = shipment.id;
      // Pre-populate with existing tracking data
      this._trackingForm = {
        carrier: shipment.carrier ?? "",
        trackingNumber: shipment.trackingNumber ?? "",
        trackingUrl: shipment.trackingUrl ?? "",
      };
    }
  }

  private _handleTrackingFormChange(field: keyof TrackingFormData, value: string): void {
    this._trackingForm = { ...this._trackingForm, [field]: value };
  }

  private async _handleMarkAsShipped(shipment: ShipmentDetailDto): Promise<void> {
    const trimmedTrackingUrl = this._trackingForm.trackingUrl.trim();
    if (trimmedTrackingUrl && !getSafeHttpUrl(trimmedTrackingUrl)) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_invalidTrackingUrl", "Invalid tracking URL"),
          message: localizeTerm(
            this,
            "merchelloOrders_invalidTrackingUrlMessage",
            "Tracking URL must start with http:// or https://",
          ),
        },
      });
      return;
    }

    this._isUpdatingStatus = true;

    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.Shipped,
      carrier: this._trackingForm.carrier.trim(),
      trackingNumber: this._trackingForm.trackingNumber.trim(),
      trackingUrl: trimmedTrackingUrl,
    });

    if (!this.#isConnected) return;

    this._isUpdatingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloOrders_failedToUpdateStatus", "Failed to update status"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_shipmentMarkedShipped", "Shipment marked as shipped"),
        message: localizeTerm(this, "merchelloOrders_statusUpdatedMessage", "Status updated successfully"),
      },
    });

    this._expandedShipmentId = null;
    this._trackingForm = { carrier: "", trackingNumber: "", trackingUrl: "" };
    this._loadShipments();

    if (this._invoiceId) {
      this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private async _handleMarkAsDelivered(shipment: ShipmentDetailDto): Promise<void> {
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_markDeliveredHeadline", "Mark Shipment as Delivered"),
        content: localizeTerm(
          this,
          "merchelloOrders_markDeliveredConfirm",
          "Confirm that this shipment has been delivered? When all shipments are delivered, the order will be marked as completed.",
        ),
        confirmLabel: localizeTerm(this, "merchelloOrders_markAsDelivered", "Mark as Delivered"),
        color: "positive",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return;

    this._isUpdatingStatus = true;

    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.Delivered,
    });

    if (!this.#isConnected) return;

    this._isUpdatingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloOrders_failedToUpdateStatus", "Failed to update status"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_shipmentMarkedDelivered", "Shipment marked as delivered"),
        message: localizeTerm(this, "merchelloOrders_statusUpdatedMessage", "Status updated successfully"),
      },
    });

    this._loadShipments();

    if (this._invoiceId) {
      this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private async _handleMarkReadyForPickup(shipment: ShipmentDetailDto): Promise<void> {
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_markReadyForPickupHeadline", "Mark Ready for Pickup"),
        content: localizeTerm(
          this,
          "merchelloOrders_markReadyForPickupConfirm",
          "Confirm this order is packed and ready at the store? The customer will be notified that their order is ready for collection.",
        ),
        confirmLabel: localizeTerm(this, "merchelloOrders_markReadyForPickup", "Mark Ready for Pickup"),
        color: "positive",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return;

    this._isUpdatingStatus = true;

    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.ReadyForPickup,
    });

    if (!this.#isConnected) return;
    this._isUpdatingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_failedToUpdateStatus", "Failed to update status"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_markedReadyForPickup", "Marked ready for pickup"),
        message: localizeTerm(
          this,
          "merchelloOrders_markedReadyForPickupMessage",
          "Customer can now collect their order in store.",
        ),
      },
    });

    this._loadShipments();
    if (this._invoiceId) {
      this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private _togglePickupConfirmForm(shipment: ShipmentDetailDto): void {
    if (this._expandedPickupShipmentId === shipment.id) {
      this._expandedPickupShipmentId = null;
      this._pickedUpByInput = "";
    } else {
      this._expandedPickupShipmentId = shipment.id;
      this._pickedUpByInput = "";
    }
  }

  private async _handleConfirmPickedUp(shipment: ShipmentDetailDto): Promise<void> {
    this._isUpdatingStatus = true;

    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.PickedUp,
      pickedUpBy: this._pickedUpByInput.trim() || undefined,
    });

    if (!this.#isConnected) return;
    this._isUpdatingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_failedToUpdateStatus", "Failed to update status"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_pickupConfirmed", "Pickup confirmed"),
        message: localizeTerm(
          this,
          "merchelloOrders_pickupConfirmedMessage",
          "Order has been marked as picked up.",
        ),
      },
    });

    this._expandedPickupShipmentId = null;
    this._pickedUpByInput = "";
    this._loadShipments();
    if (this._invoiceId) {
      this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private async _handleCancelShipment(shipment: ShipmentDetailDto): Promise<void> {
    const cancelShipmentLabel = localizeTerm(this, "merchelloOrders_cancelShipmentHeadline", "Cancel Shipment");
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: cancelShipmentLabel,
        content: localizeTerm(
          this,
          "merchelloOrders_cancelShipmentConfirm",
          "Cancel this shipment? Its items will be released back to unfulfilled.",
        ),
        confirmLabel: cancelShipmentLabel,
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return;

    this._isUpdatingStatus = true;

    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.Cancelled,
    });

    if (!this.#isConnected) return;

    this._isUpdatingStatus = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_failedToCancelShipment", "Failed to cancel shipment"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_shipmentCancelled", "Shipment cancelled"),
        message: localizeTerm(
          this,
          "merchelloOrders_itemsReleasedToUnfulfilled",
          "Items released back to unfulfilled",
        ),
      },
    });

    this._loadShipments();

    if (this._invoiceId) {
      this.#workspaceContext?.load(this._invoiceId);
    }
  }

  private _renderShipmentCard(shipment: ShipmentDetailDto, orderWarehouse: string): unknown {
    const carrierBadgeClass = this._getCarrierClass(shipment.carrier);
    const isExpanded = this._expandedShipmentId === shipment.id;
    const isDeleting = this._deletingShipmentId === shipment.id;
    const safeTrackingUrl = getSafeHttpUrl(shipment.trackingUrl);

    const copyTrackingLabel = localizeTerm(this, "merchelloOrders_copyTrackingNumber", "Copy tracking number");

    return html`
      <div class="shipment-card">
        <div class="shipment-header">
          <div class="header-left">
            <span class="shipment-status-badge ${shipment.statusCssClass}">
              ${localizeStatusLabel(this, shipment.statusLabel, shipment.statusCssClass)}
            </span>
            ${shipment.isLocalPickup
              ? html`<span class="pickup-type-badge">${localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup")}</span>`
              : nothing}
            ${shipment.carrier
              ? html`<span class="carrier-badge ${carrierBadgeClass}">${shipment.carrier}</span>`
              : nothing}
            <span class="shipment-date">
              ${localizeTerm(this, "merchelloOrders_createdDate", "Created %0%", formatShortDate(shipment.dateCreated))}
            </span>
          </div>
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil)
            ? html`
                <div class="header-right">
                  ${!shipment.isLocalPickup && shipment.status !== ShipmentStatus.Cancelled
                    ? html`
                        <uui-button
                          look="secondary"
                          compact
                          label=${localizeTerm(this, "merchelloOrders_editShipmentLabel", "Edit shipment")}
                          ?disabled=${this._isUpdatingStatus || isDeleting}
                          @click=${() => this._handleEditShipment(shipment)}
                        >
                          <uui-icon name="icon-edit"></uui-icon>
                          ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                        </uui-button>
                      `
                    : nothing}
                  ${shipment.status === ShipmentStatus.Preparing || shipment.status === ShipmentStatus.Cancelled
                    ? html`
                        <uui-button
                          look="secondary"
                          compact
                          label=${localizeTerm(this, "merchelloOrders_deleteShipmentLabel", "Delete shipment")}
                          title=${localizeTerm(this, "merchelloOrders_deleteShipmentTooltip", "Permanently remove shipment record")}
                          color="danger"
                          ?disabled=${this._isUpdatingStatus || isDeleting}
                          @click=${() => this._handleDeleteShipment(shipment)}
                        >
                          ${isDeleting
                            ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                            : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                        </uui-button>
                      `
                    : nothing}
                </div>
              `
            : nothing}
        </div>

        ${this._renderStatusActions(shipment, isExpanded)}

        <div class="shipment-details">
          ${!isSimpleMode()
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_warehouseLabel", "Warehouse")}:</span>
                  <span class="value">${orderWarehouse}</span>
                </div>
              `
            : nothing}
          ${shipment.shippedDate
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_shippedLabel", "Shipped")}:</span>
                  <span class="value">${formatShortDate(shipment.shippedDate)}</span>
                </div>
              `
            : nothing}
          ${shipment.trackingNumber
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_trackingLabel", "Tracking")}:</span>
                  <span class="value tracking-value">
                    ${safeTrackingUrl
                      ? html`<a href=${safeTrackingUrl} target="_blank" rel="noopener noreferrer"
                          >${shipment.trackingNumber}</a
                        >`
                      : shipment.trackingNumber}
                    <uui-button
                      look="secondary"
                      compact
                      label=${copyTrackingLabel}
                      title=${copyTrackingLabel}
                      @click=${() => this._copyToClipboard(shipment.trackingNumber!)}
                    >
                      <uui-icon name="icon-documents"></uui-icon>
                    </uui-button>
                  </span>
                </div>
              `
            : nothing}
          ${shipment.readyForPickupDate
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_readyForPickupLabel", "Ready for Pickup")}:</span>
                  <span class="value">${formatShortDate(shipment.readyForPickupDate)}</span>
                </div>
              `
            : nothing}
          ${shipment.pickedUpDate
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_pickedUpLabel", "Picked Up")}:</span>
                  <span class="value delivered">${formatShortDate(shipment.pickedUpDate)}</span>
                </div>
              `
            : nothing}
          ${shipment.pickedUpBy
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_collectedByLabel", "Collected By")}:</span>
                  <span class="value">${shipment.pickedUpBy}</span>
                </div>
              `
            : nothing}
          ${shipment.pickupConfirmedByUser
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_confirmedByStaffLabel", "Confirmed By")}:</span>
                  <span class="value">${shipment.pickupConfirmedByUser}</span>
                </div>
              `
            : nothing}
          ${shipment.actualDeliveryDate && !shipment.pickedUpDate
            ? html`
                <div class="detail-row">
                  <span class="label">${localizeTerm(this, "merchelloOrders_deliveredLabel", "Delivered")}:</span>
                  <span class="value delivered">${formatShortDate(shipment.actualDeliveryDate)}</span>
                </div>
              `
            : nothing}
        </div>

        <div class="shipment-items">
          <h4>${localizeTerm(this, "merchelloOrders_itemsInShipment", "Items in shipment")}</h4>
          ${shipment.lineItems.map(
            (item) => html`
              <div class="item-row">
                <merchello-line-item-identity
                  .mediaKey=${item.imageUrl ?? null}
                  name=${item.productRootName || item.name || ""}
                  .selectedOptions=${item.selectedOptions ?? []}
                  sku=${item.sku || ""}
                  size="medium">
                </merchello-line-item-identity>
                <div class="item-qty">x${item.quantity}</div>
              </div>
            `
          )}
        </div>
      </div>
    `;
  }

  private _renderStatusActions(shipment: ShipmentDetailDto, isExpanded: boolean): unknown {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil)) {
      return nothing;
    }
    const isPickupConfirmExpanded = this._expandedPickupShipmentId === shipment.id;
    // Don't show actions for terminal states
    if (
      !shipment.canMarkAsShipped &&
      !shipment.canMarkAsDelivered &&
      !shipment.canMarkAsReadyForPickup &&
      !shipment.canMarkAsPickedUp &&
      !shipment.canCancel
    ) {
      return nothing;
    }

    const markAsShippedLabel = localizeTerm(this, "merchelloOrders_markAsShipped", "Mark as Shipped");
    const markAsDeliveredLabel = localizeTerm(this, "merchelloOrders_markAsDelivered", "Mark as Delivered");
    const markReadyForPickupLabel = localizeTerm(
      this,
      "merchelloOrders_markReadyForPickup",
      "Mark Ready for Pickup",
    );
    const confirmPickupLabel = localizeTerm(this, "merchelloOrders_confirmPickup", "Confirm Pickup");

    return html`
      <div class="status-actions">
        ${shipment.canMarkAsReadyForPickup && !this._isCancelled
          ? html`
              <uui-button
                look="primary"
                color="positive"
                compact
                label=${markReadyForPickupLabel}
                ?disabled=${this._isUpdatingStatus}
                @click=${() => this._handleMarkReadyForPickup(shipment)}
              >
                <uui-icon name="icon-box"></uui-icon>
                ${markReadyForPickupLabel}
              </uui-button>
            `
          : nothing}
        ${shipment.canMarkAsPickedUp && !this._isCancelled
          ? html`
              <uui-button
                look="primary"
                color="positive"
                compact
                label=${confirmPickupLabel}
                aria-expanded=${isPickupConfirmExpanded ? "true" : "false"}
                ?disabled=${this._isUpdatingStatus}
                @click=${() => this._togglePickupConfirmForm(shipment)}
              >
                <uui-icon name="icon-check"></uui-icon>
                ${confirmPickupLabel}
              </uui-button>
            `
          : nothing}
        ${shipment.canMarkAsShipped && !this._isCancelled
          ? html`
              <uui-button
                look="primary"
                color="positive"
                compact
                label=${markAsShippedLabel}
                aria-expanded=${isExpanded ? "true" : "false"}
                ?disabled=${this._isUpdatingStatus}
                @click=${() => this._toggleMarkAsShippedForm(shipment)}
              >
                <uui-icon name="icon-truck"></uui-icon>
                ${markAsShippedLabel}
              </uui-button>
            `
          : nothing}
        ${shipment.canMarkAsDelivered && !this._isCancelled
          ? html`
              <uui-button
                look="primary"
                color="positive"
                compact
                label=${markAsDeliveredLabel}
                ?disabled=${this._isUpdatingStatus}
                @click=${() => this._handleMarkAsDelivered(shipment)}
              >
                <uui-icon name="icon-check"></uui-icon>
                ${markAsDeliveredLabel}
              </uui-button>
            `
          : nothing}
        ${shipment.canCancel
          ? html`
              <uui-button
                look="secondary"
                color="danger"
                compact
                label=${localizeTerm(this, "merchelloOrders_cancelShipmentHeadline", "Cancel Shipment")}
                ?disabled=${this._isUpdatingStatus}
                @click=${() => this._handleCancelShipment(shipment)}
              >
                ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
              </uui-button>
            `
          : nothing}
      </div>

      ${isExpanded ? this._renderTrackingForm(shipment) : nothing}
      ${isPickupConfirmExpanded ? this._renderPickupConfirmForm(shipment) : nothing}
    `;
  }

  private _renderPickupConfirmForm(shipment: ShipmentDetailDto): unknown {
    const collectedById = `collected-by-${shipment.id}`;
    const collectedByLabel = localizeTerm(this, "merchelloOrders_collectedByOptional", "Collected by (optional)");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const confirmLabel = localizeTerm(this, "merchelloOrders_confirmPickupAction", "Confirm Handed Over");

    return html`
      <div class="tracking-form">
        <h4>${localizeTerm(this, "merchelloOrders_confirmPickupHeading", "Confirm In-Store Pickup")}</h4>
        <div class="form-row form-row--single">
          <uui-form-layout-item>
            <uui-label slot="label" for=${collectedById}>${collectedByLabel}</uui-label>
            <uui-input
              id=${collectedById}
              label=${collectedByLabel}
              placeholder=${localizeTerm(
                this,
                "merchelloOrders_collectedByPlaceholder",
                "Customer or collector name (optional)",
              )}
              .value=${this._pickedUpByInput}
              @input=${(e: InputEvent) => {
                this._pickedUpByInput = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </uui-form-layout-item>
        </div>
        <div class="form-actions">
          <uui-button
            look="secondary"
            label=${cancelLabel}
            ?disabled=${this._isUpdatingStatus}
            @click=${() => this._togglePickupConfirmForm(shipment)}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${confirmLabel}
            ?disabled=${this._isUpdatingStatus}
            @click=${() => this._handleConfirmPickedUp(shipment)}
          >
            ${this._isUpdatingStatus ? html`<uui-loader-circle></uui-loader-circle>` : confirmLabel}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderTrackingForm(shipment: ShipmentDetailDto): unknown {
    const carrierId = `carrier-${shipment.id}`;
    const trackingId = `tracking-${shipment.id}`;
    const trackingUrlId = `tracking-url-${shipment.id}`;
    const carrierLabel = localizeTerm(this, "merchelloOrders_carrier", "Carrier");
    const trackingNumberLabel = localizeTerm(this, "merchelloOrders_trackingNumber", "Tracking Number");
    const trackingUrlLabel = localizeTerm(this, "merchelloOrders_trackingUrl", "Tracking URL");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const confirmShippedLabel = localizeTerm(this, "merchelloOrders_confirmShipped", "Confirm Shipped");

    return html`
      <div class="tracking-form">
        <h4>${localizeTerm(this, "merchelloOrders_addTrackingInfoHeading", "Add tracking information (optional)")}</h4>
        <div class="form-row">
          <uui-form-layout-item>
            <uui-label slot="label" for=${carrierId}>${carrierLabel}</uui-label>
            <uui-input
              id=${carrierId}
              label=${carrierLabel}
              placeholder=${localizeTerm(this, "merchelloOrders_carrierPlaceholder", "e.g., UPS, FedEx, DHL")}
              .value=${this._trackingForm.carrier}
              @input=${(e: InputEvent) =>
                this._handleTrackingFormChange("carrier", (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>
          <uui-form-layout-item>
            <uui-label slot="label" for=${trackingId}>${trackingNumberLabel}</uui-label>
            <uui-input
              id=${trackingId}
              label=${trackingNumberLabel}
              placeholder=${localizeTerm(this, "merchelloOrders_trackingNumberPlaceholder", "Tracking number")}
              .value=${this._trackingForm.trackingNumber}
              @input=${(e: InputEvent) =>
                this._handleTrackingFormChange("trackingNumber", (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>
          <uui-form-layout-item>
            <uui-label slot="label" for=${trackingUrlId}>${trackingUrlLabel}</uui-label>
            <uui-input
              id=${trackingUrlId}
              type="url"
              label=${trackingUrlLabel}
              placeholder="https://..."
              .value=${this._trackingForm.trackingUrl}
              @input=${(e: InputEvent) =>
                this._handleTrackingFormChange("trackingUrl", (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>
        </div>
        <div class="form-actions">
          <uui-button
            look="secondary"
            label=${cancelLabel}
            ?disabled=${this._isUpdatingStatus}
            @click=${() => this._toggleMarkAsShippedForm(shipment)}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${confirmShippedLabel}
            ?disabled=${this._isUpdatingStatus}
            @click=${() => this._handleMarkAsShipped(shipment)}
          >
            ${this._isUpdatingStatus ? html`<uui-loader-circle></uui-loader-circle>` : confirmShippedLabel}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _getCarrierClass(carrier: string | null): string {
    if (!carrier) return "";
    const lower = carrier.toLowerCase();
    if (lower.includes("ups")) return "ups";
    if (lower.includes("fedex")) return "fedex";
    if (lower.includes("dhl")) return "dhl";
    if (lower.includes("usps")) return "usps";
    if (lower.includes("royal mail")) return "royalmail";
    return "";
  }

  private async _copyToClipboard(text: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloOrders_trackingCopiedMessage", "Tracking number copied to clipboard"),
        },
      });
    } catch {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_copyFailed", "Copy failed"),
          message: localizeTerm(this, "merchelloOrders_unableToCopyTracking", "Unable to copy tracking number"),
        },
      });
    }
  }

  private _renderOutstandingPaymentWarning(): unknown {
    if (this._isRefundedInFull) {
      return html`
        <div class="payment-warning" role="status" aria-live="polite">
          <uui-icon name="icon-alert"></uui-icon>
          <div class="payment-warning-content">
            <strong>${localizeTerm(this, "merchelloOrders_orderRefundedInFull", "This order was refunded in full")}</strong>
            <p>${localizeTerm(this, "merchelloOrders_shippingActionsAvailable", "Shipping actions are available for this order.")}</p>
          </div>
        </div>
      `;
    }

    if (!this._hasOutstandingBalance) {
      return nothing;
    }

    const paymentStatus = this._paymentStatusDisplay?.trim();
    const formattedBalanceDue = formatCurrency(this._balanceDue, this._currencyCode, this._currencySymbol);

    return html`
      <div class="payment-warning" role="status" aria-live="polite">
        <uui-icon name="icon-alert"></uui-icon>
        <div class="payment-warning-content">
          <strong>${localizeTerm(this, "merchelloOrders_paymentOutstandingHeading", "Payment outstanding")}</strong>
          <p>
            ${paymentStatus
              ? `${localizeStatusLabel(this, paymentStatus)}.`
              : localizeTerm(this, "merchelloOrders_invoiceNotFullyPaid", "This invoice is not fully paid.")}
            ${localizeTerm(this, "merchelloOrders_shippingActionsAvailable", "Shipping actions are available for this order.")}
            ${localizeTerm(
              this,
              "merchelloOrders_outstandingBalanceAmount",
              "Outstanding balance: %0%.",
              formattedBalanceDue,
            )}
          </p>
        </div>
      </div>
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
      return html`
        <div class="error" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button look="secondary" compact label=${retryLabel} @click=${this._loadShipments}>
            ${retryLabel}
          </uui-button>
        </div>
      `;
    }

    if (!this._fulfillmentData) {
      return html`<div class="empty">${localizeTerm(this, "merchelloOrders_noOrderDataAvailable", "No order data available")}</div>`;
    }

    const allShipments: { shipment: ShipmentDetailDto; warehouseName: string }[] = [];
    let hasRemainingItems = false;
    for (const order of this._fulfillmentData.orders) {
      if (!order.isCancelled && order.lineItems.some((li) => li.remainingQuantity > 0)) {
        hasRemainingItems = true;
      }
      for (const shipment of order.shipments) {
        allShipments.push({ shipment, warehouseName: order.warehouseName });
      }
    }

    const canCreateShipment =
      this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil) &&
      !this._isCancelled &&
      (this._canFulfill || hasRemainingItems);
    const createShipmentLabel = localizeTerm(this, "merchelloOrders_createShipment", "Create Shipment");

    const allPickupOrders =
      this._fulfillmentData.orders.length > 0 &&
      this._fulfillmentData.orders.every((o) => o.isLocalPickup);
    const remainingOrders = this._fulfillmentData.orders.filter((o) =>
      o.lineItems.some((li) => li.remainingQuantity > 0),
    );
    const allRemainingPickup =
      remainingOrders.length > 0 && remainingOrders.every((o) => o.isLocalPickup);
    const primaryFulfilActionLabel =
      allPickupOrders || allRemainingPickup
        ? localizeTerm(this, "merchelloOrders_preparePickup", "Prepare Pickup")
        : createShipmentLabel;

    if (allShipments.length === 0) {
      const emptyHeadline = allPickupOrders
        ? localizeTerm(this, "merchelloOrders_noPickupsPreparedYet", "No pickups prepared yet")
        : localizeTerm(this, "merchelloOrders_noShipmentsYet", "No shipments yet");
      const emptyMessage = canCreateShipment
        ? allPickupOrders
          ? localizeTerm(
              this,
              "merchelloOrders_noPickupsCreatePrompt",
              "Prepare a pickup to pack items and notify the customer when ready for collection.",
            )
          : localizeTerm(
              this,
              "merchelloOrders_noShipmentsCreatePrompt",
              "Create a shipment to pack and dispatch items for this order.",
            )
        : this._isCancelled
          ? localizeTerm(this, "merchelloOrders_orderHasBeenCancelled", "This order has been cancelled.")
          : localizeTerm(
              this,
              "merchelloOrders_noShippableItemsRemaining",
              "There are no shippable physical items remaining on this order.",
            );
      const emptyActionLabel = primaryFulfilActionLabel;

      return html`
        <div class="shipments-view">
          ${this._renderOutstandingPaymentWarning()}
          <merchello-empty-state
            icon=${allPickupOrders ? "icon-store" : "icon-box"}
            headline=${emptyHeadline}
            message=${emptyMessage}
          >
            ${canCreateShipment
              ? html`
                  <uui-button
                    slot="action"
                    look="primary"
                    color="positive"
                    label=${emptyActionLabel}
                    @click=${this._openFulfillmentModal}
                  >
                    ${emptyActionLabel}
                  </uui-button>
                `
              : nothing}
          </merchello-empty-state>
        </div>
      `;
    }

    return html`
      <div class="shipments-view">
        ${this._renderOutstandingPaymentWarning()}
        <div class="header">
          <h2>
            ${allPickupOrders
              ? localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup")
              : localizeTerm(this, "merchelloOrders_shipments", "Shipments")}
          </h2>
          <div class="summary">
            <span class="status-badge ${this._fulfillmentData.overallStatusCssClass}">
              ${localizeFulfilmentStatusLabel(this, this._fulfillmentData.overallStatus)}
            </span>
            <span class="count">
              ${allShipments.length === 1
                ? localizeTerm(this, "merchelloOrders_shipmentSingular", "%0% shipment", allShipments.length)
                : localizeTerm(this, "merchelloOrders_shipmentPlural", "%0% shipments", allShipments.length)}
            </span>
            ${canCreateShipment
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    compact
                    label=${primaryFulfilActionLabel}
                    @click=${this._openFulfillmentModal}
                  >
                    ${primaryFulfilActionLabel}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        <div class="shipments-list">
          ${allShipments.map(({ shipment, warehouseName }) => this._renderShipmentCard(shipment, warehouseName))}
        </div>
      </div>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
    :host {
      display: block;
      padding: 0;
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
      font-size: 1.25rem;
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .payment-warning-content strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
      color: inherit;
    }

    .payment-warning-content p {
      margin: 0;
      line-height: 1.4;
      color: inherit;
    }

    .empty-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-4);
      text-align: center;
      color: var(--uui-color-text-alt);
    }

    .empty-state uui-icon {
      font-size: 48px;
      margin-bottom: var(--uui-size-space-4);
      opacity: 0.5;
    }

    .empty-state h3 {
      margin: 0 0 var(--uui-size-space-2);
      font-size: 1.25rem;
    }

    .empty-state p {
      margin: 0 0 var(--uui-size-space-4);
      max-width: 400px;
    }

    .header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-4);
    }

    .header h2 {
      margin: 0;
      font-size: 1.25rem;
      font-weight: 600;
    }

    .summary {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .status-badge {
      padding: 4px 12px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 500;
      text-transform: capitalize;
    }

    .status-badge.fulfilled {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .status-badge.unfulfilled,
    .status-badge.partial,
    .status-badge.processing {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .count {
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .shipments-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .shipment-card {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .shipment-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-3);
      padding-bottom: var(--uui-size-space-3);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .header-left {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .header-right {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    /* Shipment status badge styles */
    .shipment-status-badge {
      padding: 4px 12px;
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
      color: var(--uui-color-selected-contrast);
    }

    .shipment-status-badge.delivered,
    .shipment-status-badge.picked-up {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .pickup-type-badge {
      padding: 4px 10px;
      border-radius: 4px;
      font-size: 0.75rem;
      font-weight: 600;
      background: var(--uui-color-surface-emphasis);
      color: var(--uui-color-text);
      border: 1px solid var(--uui-color-border);
    }

    .shipment-status-badge.cancelled {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .carrier-badge {
      padding: 4px 12px;
      border-radius: 4px;
      font-size: 0.75rem;
      font-weight: 600;
      text-transform: uppercase;
      background: var(--uui-color-text-alt);
      color: #fff;
    }

    .carrier-badge.ups {
      background: #351c15;
      color: #ffb500;
    }

    .carrier-badge.fedex {
      background: #4d148c;
      color: #fff;
    }

    .carrier-badge.dhl {
      background: #b5040e;
      color: #fff;
    }

    .carrier-badge.usps {
      background: #004b87;
      color: white;
    }

    .carrier-badge.royalmail {
      background: #e4002b;
      color: white;
    }

    .shipment-date {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    /* Status actions section */
    .status-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    /* Tracking form styles */
    .tracking-form {
      margin-bottom: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
    }

    .tracking-form h4 {
      margin: 0 0 var(--uui-size-space-3);
      font-size: 0.875rem;
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .tracking-form .form-row {
      display: grid;
      grid-template-columns: 1fr 1fr 1fr;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
    }

    .tracking-form .form-row--single {
      grid-template-columns: minmax(0, 420px);
    }

    .tracking-form .form-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    .shipment-details {
      margin-bottom: var(--uui-size-space-3);
    }

    .detail-row {
      display: flex;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-1) 0;
      font-size: 0.875rem;
    }

    .detail-row .label {
      color: var(--uui-color-text-alt);
      min-width: 80px;
    }

    .detail-row .value {
      font-weight: 500;
    }

    .tracking-value {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .tracking-value a {
      color: var(--uui-color-interactive);
    }

    .delivered {
      color: var(--uui-color-positive);
    }

    .shipment-items {
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
    }

    .shipment-items h4 {
      margin: 0 0 var(--uui-size-space-2);
      font-size: 0.75rem;
      font-weight: 600;
      text-transform: uppercase;
      color: var(--uui-color-text-alt);
    }

    .item-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) 0;
    }

    .item-row:not(:last-child) {
      border-bottom: 1px solid var(--uui-color-border);
    }

    merchello-line-item-identity {
      flex: 1;
      min-width: 0;
    }

    .item-qty {
      font-weight: 600;
      font-size: 0.875rem;
    }

    @media (max-width: 768px) {
      .tracking-form .form-row,
      .tracking-form .form-row--single {
        grid-template-columns: 1fr;
      }
    }
  `,
  ];
}

export default MerchelloShipmentsViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipments-view": MerchelloShipmentsViewElement;
  }
}
