import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import type { TemplateResult } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { renderSafeMarkdownFragment } from "@shared/utils/sanitize-markdown.js";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL, type UmbConfirmModalData } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CURRENT_USER_CONTEXT, type UmbCurrentUserModel } from "@umbraco-cms/backoffice/current-user";
import type {
  OrderDetailDto,
  AddressDto,
  FulfillmentOrderDto,
  InvoiceNoteDto,
  LineItemDto,
  ShipmentDto,
  CustomOrderStatusDto,
  OrderEmailDeliveryDto,
  ResendOrderEmailType,
} from "@orders/types/order.types.js";
import { InvoicePaymentStatus, OrderStatus, ShipmentStatus } from "@orders/types/order.types.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { isSimpleMode } from "@api/store-settings.js";
import type { MerchelloOrdersWorkspaceContext } from "@orders/contexts/orders-workspace.context.js";
import { MERCHELLO_FULFILLMENT_MODAL } from "@orders/modals/fulfillment-modal.token.js";
import { MERCHELLO_EDIT_ORDER_MODAL } from "@orders/modals/edit-order-modal.token.js";
import { MERCHELLO_CUSTOMER_ORDERS_MODAL } from "@orders/modals/customer-orders-modal.token.js";
import {
  MERCHELLO_CANCEL_INVOICE_MODAL,
  type CancelInvoiceModalValue,
  type CancelInvoiceResponse,
} from "@orders/modals/cancel-invoice-modal.token.js";
import {
  MERCHELLO_ORDER_HOLD_MODAL,
  type OrderHoldModalValue,
  type OrderHoldResponse,
} from "@orders/modals/order-hold-modal.token.js";
import {
  MERCHELLO_CUSTOM_STATUS_MODAL,
  type CustomStatusModalValue,
  type CustomStatusResponse,
} from "@orders/modals/custom-status-modal.token.js";
import { followModal } from "@orders/utils/follow-modal.js";
import { describeRefusals } from "@orders/utils/delete-refusals.utils.js";
import { getShippingWarningState } from "@orders/utils/shipping-warning.utils.js";
import { MerchelloFollowedModalController } from "@orders/utils/followed-modal.controller.js";
import {
  MERCHELLO_MANUAL_PAYMENT_MODAL,
  type ManualPaymentModalValue,
  type ManualPaymentResponse,
} from "@orders/modals/manual-payment-modal.token.js";
import { MERCHELLO_CREATE_RETURN_MODAL } from "@returns/modals/create-return-modal.token.js";
import { ReturnType, type ReturnListItemDto } from "@returns/types/return.types.js";
import { formatCalendarDay, formatCurrency, formatDateTime, formatItemCount, formatNumber, formatShortDate, getSafeHttpUrl } from "@shared/utils/formatting.js";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import type { SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import {
  getAuditTrailHref,
  getCustomerDetailHref,
  getOrdersListHref,
  getReturnDetailHref,
  navigateToDraftOrder,
  navigateToOrdersList,
  navigateToReturnDetail,
} from "@shared/utils/navigation.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";

// Import the shipments view component
import "@orders/components/shipments-view.element.js";

// Import the payment panel component
import "@orders/components/payment-panel.element.js";

// Import the hold panel component
import "@orders/components/order-hold-panel.element.js";
import "@orders/components/subscription-set-up-panel.element.js";
import "@orders/components/waiting-gift-cards-panel.element.js";

// Import the payment link panel component
import "@orders/components/payment-link-panel.element.js";

// Import shared components
import "@shared/components/line-item-identity.element.js";
import "@shared/components/actions-dropdown.element.js";
import "@shared/components/tag-input.element.js";
import "@shared/presence/editing-presence.element.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { getActiveBackofficeLocale, localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { getIdChanges, hasIdChanges } from "@stores/utils/store-changes.js";
import { localizeBalanceStatusLabel, localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";

// Not empty: uui-select shows nothing at all when it is set back to an empty value.
const NO_CUSTOM_STATUS_VALUE = "none";

@customElement("merchello-order-detail")
export class MerchelloOrderDetailElement extends UmbElementMixin(LitElement) {
  @state() private _order: OrderDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _refreshTrigger: number = 0;

  // Tab routing state
  @state() private _routes: UmbRoute[] = [];
  @state() private _routerPath?: string;
  @state() private _activePath = "";
  @state() private _newNoteText: string = "";
  @state() private _isVisibleToCustomer: boolean = false;
  @state() private _timelineFilter: "all" | "staff" | "customer" | "emails" = "all";
  @state() private _isPostingNote: boolean = false;
  @state() private _noteError: string | null = null;
  @state() private _currentUser: UmbCurrentUserModel | undefined;

  // Order Ops state (tags, archive, duplicate, resend email)
  @state() private _tagSuggestions: string[] = [];
  @state() private _isSavingTags: boolean = false;
  @state() private _isUpdatingArchive: boolean = false;
  @state() private _isDuplicatingOrder: boolean = false;
  @state() private _showResendEmailPanel: boolean = false;
  @state() private _resendEmailType: ResendOrderEmailType = "orderConfirmation";
  @state() private _resendShipmentId: string = "";
  @state() private _resendRecipientEmail: string = "";
  @state() private _isResendingEmail: boolean = false;

  // Inline editing state
  @state() private _editingSection: "contact" | "shipping" | "billing" | null = null;
  #permissions = new MerchelloPermissionsController(this);
  @state() private _editFormData: Partial<AddressDto> = {};
  @state() private _isSavingAddress: boolean = false;
  @state() private _validationErrors: Record<string, string> = {};
  @state() private _countries: CountryDto[] = [];
  @state() private _regions: SubdivisionInfo[] = [];
  @state() private _isLoadingRegions: boolean = false;

  // Purchase order editing state
  @state() private _isEditingPurchaseOrder: boolean = false;
  @state() private _purchaseOrderValue: string = "";
  @state() private _isSavingPurchaseOrder: boolean = false;

  // Action loading states
  @state() private _releasingOrderId: string | null = null;
  @state() private _retryingOrderId: string | null = null;
  @state() private _isDeletingInvoice: boolean = false;
  @state() private _customStatuses: CustomOrderStatusDto[] = [];
  @state() private _updatingCustomStatusOrderId: string | null = null;
  @state() private _isDownloadingDocument: boolean = false;
  @state() private _returns: ReturnListItemDto[] = [];
  @state() private _isLoadingReturns = false;
  @state() private _returnsError: string | null = null;
  @state() private _updatingPickupShipmentId: string | null = null;
  @state() private _confirmingPickupShipmentId: string | null = null;
  @state() private _pickupCollectedByInput: string = "";

  #workspaceContext?: MerchelloOrdersWorkspaceContext;
  #paymentDialog = new MerchelloFollowedModalController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #lastOrderId: string | null = null;
  #regionsRequestId = 0;
  #returnsRequestId = 0;
  #customStatusesRequestId = 0;
  #tagSuggestionsRequestId = 0;

  #handleStoreChanged = (): void => {
    this._customStatuses = [];
    this._tagSuggestions = [];
    this._returnsError = null;
    this._confirmingPickupShipmentId = null;
    this._pickupCollectedByInput = "";
    void this._loadCustomStatuses();
    void this._loadTagSuggestions();
  };

  constructor() {
    super();
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloOrdersWorkspaceContext;
      if (this.#workspaceContext) {
        this.observe(this.#workspaceContext.order, (order) => {
          const nextId = order?.id ?? null;
          if (nextId !== this.#lastOrderId) {
            this.#lastOrderId = nextId;
            this._resetLocalEditState();
          }
          this._order = order ?? null;
          if (nextId) {
            void this._loadReturns(nextId);
          } else {
            this._returns = [];
          }
        }, "_order");
        this.observe(this.#workspaceContext.isLoading, (isLoading) => {
          this._isLoading = isLoading;
        }, "_isLoading");
        this.observe(this.#workspaceContext.loadError, (loadError) => {
          this._loadError = loadError ?? null;
        }, "_loadError");
      }
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_CURRENT_USER_CONTEXT, (context) => {
      this.observe(context?.currentUser, (currentUser) => {
        this._currentUser = currentUser;
      }, "_currentUser");
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  private _resetLocalEditState(): void {
    this._editingSection = null;
    this._editFormData = {};
    this._validationErrors = {};
    this._isSavingAddress = false;
    this._isEditingPurchaseOrder = false;
    this._purchaseOrderValue = "";
    this._isSavingPurchaseOrder = false;
    this._newNoteText = "";
    this._isVisibleToCustomer = false;
    this._noteError = null;
    this._releasingOrderId = null;
    this._retryingOrderId = null;
    this._isSavingTags = false;
    this._isUpdatingArchive = false;
    this._isDuplicatingOrder = false;
    this._showResendEmailPanel = false;
    this._resendEmailType = "orderConfirmation";
    this._resendShipmentId = "";
    this._resendRecipientEmail = "";
    this._isResendingEmail = false;
    this._returnsError = null;
    this._updatingPickupShipmentId = null;
    this._confirmingPickupShipmentId = null;
    this._pickupCollectedByInput = "";
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._createRoutes();
    this._loadCountries();
    void this._loadCustomStatuses();
  }

  private async _loadCustomStatuses(): Promise<void> {
    const reqId = ++this.#customStatusesRequestId;
    const { data } = await MerchelloApi.getCustomOrderStatuses();
    if (!this.#isConnected || reqId !== this.#customStatusesRequestId) return;
    this._customStatuses = data ? data.filter((s) => s.isActive) : [];
  }

  private _localizeReturnType(type: ReturnType, fallback?: string): string {
    switch (type) {
      case ReturnType.Refund:
        return localizeTerm(this, "merchelloReturns_typeRefundShort", "Refund");
      case ReturnType.Exchange:
        return localizeTerm(this, "merchelloReturns_typeExchange", "Exchange");
      case ReturnType.StoreCredit:
        return localizeTerm(this, "merchelloReturns_typeStoreCreditShort", "Store Credit");
      default:
        return fallback || "";
    }
  }

  private async _loadReturns(invoiceId: string): Promise<void> {
    const reqId = ++this.#returnsRequestId;
    this._isLoadingReturns = true;
    this._returnsError = null;
    const { data, error } = await MerchelloApi.getInvoiceReturns(invoiceId);
    if (!this.#isConnected || reqId !== this.#returnsRequestId) return;
    if (error) {
      this._returnsError =
        error.message || localizeTerm(this, "merchelloReturns_failedToLoadReturns", "Failed to load returns.");
      this._returns = [];
    } else {
      this._returnsError = null;
      this._returns = data ?? [];
    }
    this._isLoadingReturns = false;
  }

  private async _openCreateReturnModal(): Promise<void> {
    if (!this._order || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_CREATE_RETURN_MODAL, {
      data: {
        invoiceId: this._order.id,
        invoiceNumber: this._order.invoiceNumber,
      },
    });
    try {
      const value = await modal.onSubmit();
      if (value?.created) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloReturns_createdHeadline", "Return Created"),
            message: value.returnData?.rmaNumber
              ? localizeTerm(
                  this,
                  "merchelloReturns_createdMessage",
                  "Return %0% has been created.",
                  value.returnData.rmaNumber,
                )
              : localizeTerm(this, "merchelloReturns_createdFallback", "Return has been created."),
          },
        });
        await this.#workspaceContext?.reload();
        if (this._order?.id) {
          await this._loadReturns(this._order.id);
        }
        if (value.returnData?.id) {
          navigateToReturnDetail(value.returnData.id);
        }
      }
    } catch {
      // Cancelled
    }
  }

  private async _handleCustomStatusChange(fulfillmentOrder: FulfillmentOrderDto, select: HTMLSelectElement): Promise<void> {
    const customStatus = this._customStatuses.find((status) => status.id === select.value);
    if (!customStatus || customStatus.mappedOrderStatus === fulfillmentOrder.status) {
      await this._handleAssignCustomStatus(fulfillmentOrder.id, customStatus?.id ?? "");
      return;
    }

    const { value, response, isAnswerUnseen } = await followModal<CustomStatusModalValue, CustomStatusResponse>(
      (onRequest) =>
        this.#modalManager
          ?.open(this, MERCHELLO_CUSTOM_STATUS_MODAL, { data: { order: fulfillmentOrder, customStatus, onRequest } })
          .onSubmit(),
    );
    if (!this.#isConnected) return;
    const customStatusSelect = `[data-custom-status="${fulfillmentOrder.id}"]`;
    if (!response || response.error) {
      select.value = fulfillmentOrder.customOrderStatusId ?? NO_CUSTOM_STATUS_VALUE;
      if (!response) return;

      // Refused, for example because the order changed. The page shows it as it is now.
      if (isAnswerUnseen) this._notifyError(response.error?.message);
      await this.#workspaceContext?.reload();
      await this._focusAfterDialog(customStatusSelect);
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_customStatusUpdatedHeadline", "Updated"),
        message: !value
          ? localizeTerm(this, "merchelloOrders_customStatusUpdatedMessage", "Custom order status updated.")
          : value.isOrderStatusChanged
          ? localizeTerm(
              this,
              "merchelloOrders_orderStatusIsNow",
              "The order status is now: %0%.",
              localizeFulfilmentStatusLabel(this, customStatus.mappedOrderStatusLabel),
            )
          : localizeTerm(
              this,
              "merchelloOrders_customStatusLabelOnlyMessage",
              "Only the label changed. The order status is still: %0%.",
              localizeFulfilmentStatusLabel(this, fulfillmentOrder.statusLabel),
            ),
      },
    });
    await this.#workspaceContext?.reload();
    await this._focusAfterDialog(customStatusSelect);
  }

  private async _openOrderHoldModal(fulfillmentOrder: FulfillmentOrderDto, action: "place" | "release"): Promise<void> {
    if (!this._order || !this.#modalManager) return;

    const invoiceId = this._order.id;
    const { response, isAnswerUnseen } = await followModal<OrderHoldModalValue, OrderHoldResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_ORDER_HOLD_MODAL, { data: { action, order: fulfillmentOrder, onRequest } })
        .onSubmit(),
    );
    if (!this.#isConnected || !response) return;

    if (response.data) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_customStatusUpdatedHeadline", "Updated"),
          message: localizeTerm(
            this,
            "merchelloOrders_orderStatusIsNow",
            "The order status is now: %0%.",
            localizeFulfilmentStatusLabel(this, response.data.statusLabel),
          ),
        },
      });
    } else if (isAnswerUnseen) {
      this._notifyError(
        response.statusCode === 409
          ? localizeTerm(
              this,
              "merchelloOrders_holdChanged",
              "This order changed since you opened it, so nothing was done. Reload it and check it again.",
            )
          : response.error?.message,
      );
    }

    await this._reloadOrderAndPanels(invoiceId);
    await this._focusAfterDialog(`[data-hold-control="${fulfillmentOrder.id}"]`);
  }

  /**
   * The control that opened the dialog may be gone, so the focus goes to the one that took its place. The page cannot
   * take the focus until the dialog has slid away, and nothing announces that moment.
   */
  private async _focusAfterDialog(selector: string): Promise<void> {
    for (let attempt = 0; attempt < 10 && this.#isConnected; attempt++) {
      await new Promise((resolve) => setTimeout(resolve, 100));
      const control = this.renderRoot.querySelector<HTMLElement>(selector);
      control?.focus();
      await this.updateComplete;
      if (control?.matches(":focus-within")) return;
    }
  }

  private _notifyError(message?: string): void {
    this.#notificationContext?.peek("danger", {
      data: {
        headline: localizeTerm(this, "merchelloStatus_error", "Error"),
        message: message ?? localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."),
      },
    });
  }

  private async _handleAssignCustomStatus(orderId: string, statusId: string): Promise<void> {
    if (this._updatingCustomStatusOrderId) return;
    this._updatingCustomStatusOrderId = orderId;
    const { error } = await MerchelloApi.assignOrderCustomStatus(orderId, {
      customOrderStatusId: statusId || null,
    });
    this._updatingCustomStatusOrderId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_customStatusUpdatedHeadline", "Updated"),
        message: localizeTerm(this, "merchelloOrders_customStatusUpdatedMessage", "Custom order status updated."),
      },
    });
    await this.#workspaceContext?.reload();
  }

  private async _handleDownloadInvoicePdf(): Promise<void> {
    if (!this._order || this._isDownloadingDocument) return;
    this._isDownloadingDocument = true;
    const { data, error } = await MerchelloApi.downloadOrderInvoicePdf(this._order.id);
    this._isDownloadingDocument = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_printFailed", "Print failed"),
          message:
            error?.message ??
            localizeTerm(this, "merchelloOrders_unableToGenerateInvoicePdf", "Unable to generate invoice PDF."),
        },
      });
      return;
    }
    triggerBlobDownload(data.blob, data.filename);
  }

  private async _handleDownloadPackingSlipPdf(orderId: string): Promise<void> {
    if (this._isDownloadingDocument) return;
    this._isDownloadingDocument = true;
    const { data, error } = await MerchelloApi.downloadOrderPackingSlipPdf(orderId, true);
    this._isDownloadingDocument = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_printFailed", "Print failed"),
          message:
            error?.message ??
            localizeTerm(
              this,
              "merchelloOrders_unableToGeneratePackingSlipPdf",
              "Unable to generate packing slip PDF.",
            ),
        },
      });
      return;
    }
    triggerBlobDownload(data.blob, data.filename);
  }

  private async _handleExportSingleOrder(alias: string): Promise<void> {
    if (!this._order || this._isDownloadingDocument) return;
    this._isDownloadingDocument = true;
    const { data, error } = await MerchelloApi.batchExportOrders({
      invoiceIds: [this._order.id],
      templateAlias: alias,
    });
    this._isDownloadingDocument = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_exportFailed", "Export failed"),
          message:
            error?.message ?? localizeTerm(this, "merchelloOrders_unableToExportOrder", "Unable to export order."),
        },
      });
      return;
    }
    triggerBlobDownload(data.blob, data.filename);
  }

  private _createRoutes(): void {
    const stubComponent = (): HTMLElement => document.createElement("div");
    this._routes = [
      { path: "tab/details", component: stubComponent },
      { path: "tab/shipments", component: stubComponent },
      { path: "tab/payments", component: stubComponent },
      { path: "", redirectTo: "tab/details" },
      { path: "**", redirectTo: "tab/details" },
    ];
  }

  private _getActiveTab(): "details" | "shipments" | "payments" {
    if (this._activePath.includes("tab/shipments")) return "shipments";
    if (this._activePath.includes("tab/payments")) return "payments";
    return "details";
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath;
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
  }

  private _getTabHref(tabName: "details" | "shipments" | "payments"): string | undefined {
    if (!this._routerPath) return undefined;
    return `${this._routerPath}/tab/${tabName}`;
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadCountries(): Promise<void> {
    const { data, error } = await MerchelloApi.getCountries();
    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;
    if (error) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_countriesUnavailable", "Countries unavailable"),
          message: localizeTerm(
            this,
            "merchelloOrders_countriesUnavailableMessage",
            "Could not load country list for address editing.",
          ),
        },
      });
      return;
    }
    if (data) {
      this._countries = data;
    }
  }

  private _getCurrentUserInitials(): string {
    const name = this._currentUser?.name?.trim() || this._currentUser?.email?.trim() || "";
    if (!name) return "?";
    const parts = name.split(/\s+/).filter(Boolean);
    if (parts.length >= 2) {
      return `${parts[0][0]}${parts[parts.length - 1][0]}`.toUpperCase();
    }
    return name.slice(0, 2).toUpperCase();
  }

  private async _copyValue(value: string, label: string): Promise<void> {
    if (!value) return;
    try {
      await navigator.clipboard.writeText(value);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloOrders_copiedMessage", "%0% copied to clipboard.", label),
        },
      });
    } catch {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_copyFailed", "Copy failed"),
          message: localizeTerm(
            this,
            "merchelloOrders_unableToCopyMessage",
            "Unable to copy %0%.",
            label.toLowerCase(),
          ),
        },
      });
    }
  }

  private async _reloadOrderAndPanels(orderId: string): Promise<void> {
    await this.#workspaceContext?.load(orderId);
    if (!this.#isConnected) return;
    this._refreshTrigger++;
  }

  private async _openFulfillmentModal(): Promise<void> {
    if (!this._order || !this.#modalManager) return;

    const orderId = this._order.id;
    const modal = this.#modalManager.open(this, MERCHELLO_FULFILLMENT_MODAL, {
      data: {
        invoiceId: orderId,
        ...getShippingWarningState(this._order),
        paymentStatusDisplay: this._order.paymentStatusDisplay,
        balanceDue: this._order.balanceDue,
        currencyCode: this._order.currencyCode,
        currencySymbol: this._order.currencySymbol,
      },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    if (result && (result.shipmentsCreated > 0 || result.hasChanges)) {
      await this._reloadOrderAndPanels(orderId);
    }
  }

  private async _confirm(data: UmbConfirmModalData): Promise<boolean> {
    if (!this.#modalManager) return false;
    try {
      await this.#modalManager.open(this, UMB_CONFIRM_MODAL, { data }).onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  /** Staff say that the provider does not have the order, so that sending it again cannot ship it twice. */
  private _confirmNotReceived(): Promise<boolean> {
    return this._confirm({
      headline: localizeTerm(this, "merchelloOrders_mayAlreadyBeSent", "The provider may already have this order"),
      content: localizeTerm(
        this,
        "merchelloOrders_mayAlreadyBeSentConfirm",
        "The last attempt was interrupted, so it is not certain whether the order arrived. Ask the provider or check their system first. Send it again only when they do not have it, or it may be shipped twice.",
      ),
      confirmLabel: localizeTerm(this, "merchelloOrders_sendAgainNotReceived", "They do not have it, send again"),
      color: "warning",
    });
  }

  private async _releaseSupplierDirectOrder(fulfillmentOrder: FulfillmentOrderDto): Promise<void> {
    if (!this._order || !this.#modalManager || this._releasingOrderId) return;

    const mayHaveArrived = fulfillmentOrder.fulfilmentNeedsConfirmation === true;
    const isConfirmed = mayHaveArrived
      ? await this._confirmNotReceived()
      : await this._confirm({
          headline: localizeTerm(this, "merchelloOrders_releaseToSupplier", "Release to Supplier"),
          content: localizeTerm(
            this,
            "merchelloOrders_releaseToSupplierConfirm",
            "Submit this order to Supplier Direct immediately? If no shipment exists yet, a Preparing shipment will be created automatically.",
          ),
          confirmLabel: localizeTerm(this, "merchelloOrders_release", "Release"),
          color: "positive",
        });
    if (!isConfirmed || !this.#isConnected || !this._order) return;

    this._releasingOrderId = fulfillmentOrder.id;
    const { data, error } = await MerchelloApi.releaseOrderFulfillment(fulfillmentOrder.id, mayHaveArrived);

    if (!this.#isConnected) return;
    this._releasingOrderId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_releaseFailed", "Release failed"),
          message: error.message,
        },
      });
      await this._reloadOrderAndPanels(this._order.id);
      return;
    }

    const message =
      data?.message?.trim() ||
      localizeTerm(this, "merchelloOrders_orderReleasedToSupplier", "Order released to supplier.");
    this.#notificationContext?.peek(data?.alreadyReleased ? "warning" : "positive", {
      data: {
        headline: data?.alreadyReleased
          ? localizeTerm(this, "merchelloOrders_alreadyReleased", "Already Released")
          : localizeTerm(this, "merchelloOrders_releasedToSupplier", "Released to Supplier"),
        message,
      },
    });

    await this._reloadOrderAndPanels(this._order.id);
  }

  private async _retryFulfilmentOrder(fulfillmentOrder: FulfillmentOrderDto): Promise<void> {
    if (!this._order || this._retryingOrderId) return;

    const mayHaveArrived = fulfillmentOrder.fulfilmentNeedsConfirmation === true;
    if (mayHaveArrived && !(await this._confirmNotReceived())) return;
    if (!this.#isConnected || !this._order) return;

    this._retryingOrderId = fulfillmentOrder.id;
    const { data, error } = await MerchelloApi.retryOrderFulfillment(fulfillmentOrder.id, mayHaveArrived);

    if (!this.#isConnected) return;
    this._retryingOrderId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_retryFailed", "Retry failed"),
          message: error.message,
        },
      });
      await this._reloadOrderAndPanels(this._order.id);
      return;
    }

    const message =
      data?.message?.trim() ||
      localizeTerm(this, "merchelloOrders_orderSubmittedToFulfilment", "Order submitted to fulfilment provider.");
    this.#notificationContext?.peek(data?.alreadySubmitted ? "warning" : "positive", {
      data: {
        headline: data?.alreadySubmitted
          ? localizeTerm(this, "merchelloOrders_alreadySubmitted", "Already Submitted")
          : localizeTerm(this, "merchelloOrders_fulfilmentResubmitted", "Fulfilment Resubmitted"),
        message,
      },
    });

    await this._reloadOrderAndPanels(this._order.id);
  }

  private _canEditInvoice(): boolean {
    if (!this._order || this._order.isCancelled) return false;
    if (typeof this._order.canEdit === "boolean") {
      return this._order.canEdit;
    }
    if (this._order.orders.length === 0) return true;
    return this._order.orders.some(
      (o) =>
        o.status !== OrderStatus.Shipped &&
        o.status !== OrderStatus.Completed &&
        o.status !== OrderStatus.Cancelled,
    );
  }

  private async _loadTagSuggestions(search?: string): Promise<void> {
    const reqId = ++this.#tagSuggestionsRequestId;
    const { data } = await MerchelloApi.getOrderTags(search, 30);
    if (!this.#isConnected || reqId !== this.#tagSuggestionsRequestId || !data) return;
    this._tagSuggestions = data;
  }

  private async _saveOrderTags(tags: string[]): Promise<void> {
    if (!this._order || this._isSavingTags) return;
    const orderId = this._order.id;
    const changes = getIdChanges(this._order.tags, tags);
    if (!hasIdChanges(changes)) return;

    this._isSavingTags = true;
    const { data, error: requestError } = await MerchelloApi.bulkUpdateOrderTags({
      invoiceIds: [orderId],
      addTags: changes.added,
      removeTags: changes.removed,
    });
    if (!this.#isConnected) return;
    this._isSavingTags = false;

    const error =
      requestError ??
      (data && data.failedCount > 0
        ? new Error(data.items[0]?.message ?? localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."))
        : undefined);
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_tagsUpdateFailed", "Failed to update tags"),
          message: error.message,
        },
      });
      return;
    }

    await this._reloadOrderAndPanels(orderId);
    void this._loadTagSuggestions();
  }

  private async _handleToggleArchive(): Promise<void> {
    if (!this._order || this._isUpdatingArchive) return;
    const orderId = this._order.id;
    const targetArchived = !this._order.isArchived;
    this._isUpdatingArchive = true;
    const { data, error } = await MerchelloApi.archiveOrder(orderId, targetArchived);
    if (!this.#isConnected) return;
    this._isUpdatingArchive = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: targetArchived
          ? localizeTerm(this, "merchelloOrders_orderArchivedHeadline", "Order archived")
          : localizeTerm(this, "merchelloOrders_orderUnarchivedHeadline", "Order unarchived"),
        message: targetArchived
          ? localizeTerm(this, "merchelloOrders_orderArchivedMessage", "Order has been moved to archived orders.")
          : localizeTerm(this, "merchelloOrders_orderUnarchivedMessage", "Order has been restored to active orders."),
      },
    });

    if (this._order && data) {
      this._order = {
        ...this._order,
        isArchived: data.isArchived,
        archivedAtUtc: data.archivedAtUtc ?? null,
      };
    }
    await this._reloadOrderAndPanels(orderId);
  }

  private async _handleDuplicateOrder(): Promise<void> {
    if (!this._order || this._isDuplicatingOrder) return;
    const orderId = this._order.id;
    this._isDuplicatingOrder = true;
    const { data, error } = await MerchelloApi.duplicateOrder(orderId);
    if (!this.#isConnected) return;
    this._isDuplicatingOrder = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_duplicateFailed", "Failed to duplicate order"),
          message: error?.message ?? localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."),
        },
      });
      return;
    }

    const warningSuffix = data.warnings?.length ? ` (${data.warnings.join(" ")})` : "";
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_orderDuplicatedHeadline", "Draft order created"),
        message:
          localizeTerm(
            this,
            "merchelloOrders_orderDuplicatedMessage",
            "Created draft order %0% with %1% line items.",
            data.draftNumber,
            data.lineItemCount,
          ) + warningSuffix,
      },
    });
    navigateToDraftOrder(data.draftOrderId);
  }

  private _getResendableShipments(): Array<{ id: string; label: string }> {
    if (!this._order) return [];
    const results: Array<{ id: string; label: string }> = [];
    for (const o of this._order.orders) {
      for (const s of o.shipments ?? []) {
        // Only Shipped (10), Delivered (20), ReadyForPickup (15), PickedUp (25) can be resent
        if (
          s.status !== ShipmentStatus.Shipped &&
          s.status !== ShipmentStatus.Delivered &&
          s.status !== ShipmentStatus.ReadyForPickup &&
          s.status !== ShipmentStatus.PickedUp
        ) {
          continue;
        }
        const localizedStatus = localizeStatusLabel(this, s.statusLabel, s.statusCssClass);
        if (s.isLocalPickup) {
          const pickupLabel = o.warehouseName || localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup");
          results.push({
            id: s.id,
            label: `${pickupLabel} (${localizedStatus})`,
          });
        } else {
          const parts = [s.carrier, s.trackingNumber].filter(Boolean);
          results.push({
            id: s.id,
            label: parts.length > 0 ? `${parts.join(" · ")} (${localizedStatus})` : `${s.id.slice(0, 8)} (${localizedStatus})`,
          });
        }
      }
    }
    return results;
  }

  private _closeFooterMorePopover(): void {
    const popover = this.shadowRoot?.querySelector<HTMLElement & { hidePopover?: () => void }>(
      "#order-detail-more-actions",
    );
    popover?.hidePopover?.();
  }

  private _openResendEmailPanel(): void {
    const shipments = this._getResendableShipments();
    if (!shipments.some((s) => s.id === this._resendShipmentId)) {
      this._resendShipmentId = shipments[0]?.id ?? "";
    }
    this._showResendEmailPanel = !this._showResendEmailPanel;
  }

  private async _handleResendEmail(): Promise<void> {
    if (!this._order || this._isResendingEmail) return;
    const orderId = this._order.id;
    this._isResendingEmail = true;

    const { data, error } = await MerchelloApi.resendOrderEmail(orderId, {
      emailType: this._resendEmailType,
      shipmentId:
        this._resendEmailType === "shippingConfirmation" && this._resendShipmentId
          ? this._resendShipmentId
          : null,
      recipientEmail: this._resendRecipientEmail.trim() || null,
    });

    if (!this.#isConnected) return;
    this._isResendingEmail = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_resendEmailFailed", "Failed to resend email"),
          message: error?.message ?? localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."),
        },
      });
      return;
    }

    if (data.deliveredCount === 0 && data.queuedCount === 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_resendEmailNoneSentHeadline", "No email sent"),
          message: localizeTerm(
            this,
            "merchelloOrders_resendEmailNoneSentMessage",
            "No enabled email template matched topic %0%.",
            data.topic,
          ),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_resendEmailSuccess", "Email sent"),
          message:
            data.deliveredCount > 0
              ? localizeTerm(
                  this,
                  "merchelloOrders_resendEmailDeliveredMessage",
                  "Delivered %0% email(s) for topic %1%.",
                  data.deliveredCount,
                  data.topic,
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_resendEmailQueuedMessage",
                  "Queued %0% email(s) for delivery (%1%).",
                  data.queuedCount,
                  data.topic,
                ),
        },
      });
    }
    this._showResendEmailPanel = false;
    this._resendRecipientEmail = "";
    await this._reloadOrderAndPanels(orderId);
  }

  private async _openEditOrderModal(): Promise<void> {
    if (!this._order || !this.#modalManager || !this._canEditInvoice()) return;

    const orderId = this._order.id;
    const modal = this.#modalManager.open(this, MERCHELLO_EDIT_ORDER_MODAL, {
      data: { invoiceId: orderId, isRefundedInFull: getShippingWarningState(this._order).isRefundedInFull },
    });

    const result = await modal.onSubmit().catch(() => undefined);

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    if (result?.isSaved) {
      await this._reloadOrderAndPanels(orderId);
    }
  }

  private async _openCancelInvoiceModal(): Promise<void> {
    if (!this._order) return;

    const { id: invoiceId, invoiceNumber } = this._order;
    const followed = await this.#paymentDialog.open<CancelInvoiceModalValue, CancelInvoiceResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_CANCEL_INVOICE_MODAL, { data: { invoiceId, invoiceNumber, onRequest } })
        .onSubmit(),
    );

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected || !followed?.response) return;

    const { cancelledOrderCount, errorMessage } = followed.response;
    if (errorMessage !== undefined) {
      if (followed.isAnswerUnseen) this._notifyError(errorMessage);
    } else {
      // Show success notification
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_invoiceCancelledHeadline", "Invoice Cancelled"),
          message: cancelledOrderCount
            ? cancelledOrderCount === 1
              ? localizeTerm(
                  this,
                  "merchelloOrders_cancelledOrdersCountSingular",
                  "%0% order cancelled and stock released.",
                  cancelledOrderCount,
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_cancelledOrdersCountPlural",
                  "%0% orders cancelled and stock released.",
                  cancelledOrderCount,
                )
            : localizeTerm(this, "merchelloOrders_invoiceHasBeenCancelledPeriod", "Invoice has been cancelled."),
        },
      });
    }

    await this._reloadOrderAndPanels(invoiceId);
  }

  private async _handleDeleteInvoice(): Promise<void> {
    if (!this._order || !this.#modalManager || this._isDeletingInvoice) return;

    const invoiceNumber =
      this._order.invoiceNumber || localizeTerm(this, "merchelloOrders_thisInvoice", "this invoice");
    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_deleteInvoice", "Delete Invoice"),
        content: localizeTerm(
          this,
          "merchelloOrders_deleteInvoiceConfirm",
          "Delete %0%? Reserved stock on unfulfilled orders will be released and this invoice will be archived.",
          invoiceNumber,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected || !this._order) return;

    this._isDeletingInvoice = true;
    const { data, error } = await MerchelloApi.deleteOrders([this._order.id]);

    if (!this.#isConnected) return;
    this._isDeletingInvoice = false;

    if (data?.refused?.length) {
      this.#notificationContext?.stay("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_orderNotDeleted", "Order not deleted"),
          message: describeRefusals(data.refused),
        },
      });
      await this._reloadOrderAndPanels(this._order.id);
      return;
    }

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloOrders_deleteFailed", "Delete failed"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_invoiceDeleted", "Invoice deleted"),
        message: localizeTerm(this, "merchelloOrders_invoiceDeletedMessage", "%0% has been deleted.", invoiceNumber),
      },
    });
    navigateToOrdersList();
  }

  private _hasValidCustomerId(): boolean {
    const id = this._order?.customerId?.trim();
    return Boolean(id && id !== "00000000-0000-0000-0000-000000000000");
  }

  private _hasOrderAttribution(order: OrderDetailDto): boolean {
    return Boolean(
      order.utmSource ||
        order.utmMedium ||
        order.utmCampaign ||
        order.utmTerm ||
        order.utmContent ||
        order.clickId ||
        order.referringSite ||
        order.landingPage,
    );
  }

  private _isSafeHttpUrl(url: string | null | undefined): boolean {
    if (!url) return false;
    try {
      const parsed = new URL(url);
      return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
      return false;
    }
  }

  private async _openCustomerOrdersModal(): Promise<void> {
    if (!this._order || !this.#modalManager) return;

    const email = this._order.billingAddress?.email;
    if (!email) return;

    this.#modalManager.open(this, MERCHELLO_CUSTOMER_ORDERS_MODAL, {
      data: {
        email,
        customerName:
          this._order.billingAddress?.name || localizeTerm(this, "merchelloOrders_customer", "Customer"),
        customerId: this._hasValidCustomerId() ? this._order.customerId : undefined,
        hasAccountTerms: this._order.hasAccountTerms,
      },
    });
  }

  private _formatAddress(address: AddressDto | null): string[] {
    if (!address) return [localizeTerm(this, "merchelloOrders_noAddress", "No address")];
    const lines: string[] = [];
    if (address.name) lines.push(address.name);
    if (address.company) lines.push(address.company);
    if (address.addressOne) lines.push(address.addressOne);
    if (address.addressTwo) lines.push(address.addressTwo);
    const cityState = [address.townCity, address.countyState].filter(Boolean).join(", ");
    if (cityState) lines.push(cityState);
    if (address.postalCode) lines.push(address.postalCode);
    if (address.country) lines.push(address.country);
    if (address.phone) lines.push(address.phone);
    return lines;
  }

  private _areAddressesEquivalent(addressA: AddressDto | null, addressB: AddressDto | null): boolean {
    if (!addressA || !addressB) return false;
    const fields: Array<keyof AddressDto> = [
      "name",
      "company",
      "addressOne",
      "addressTwo",
      "townCity",
      "countyState",
      "postalCode",
      "countryCode",
      "country",
      "phone",
      "email",
    ];

    return fields.every(
      (field) => ((addressA[field] as string | null) ?? "").trim() === ((addressB[field] as string | null) ?? "").trim()
    );
  }

  private _renderMarkdown(text: string): DocumentFragment {
    return renderSafeMarkdownFragment(text, { openLinksInNewTab: true });
  }

  private _getGoogleMapsUrl(address: AddressDto | null): string {
    if (!address) return "";
    const parts = [
      address.addressOne,
      address.townCity,
      address.countyState,
      address.postalCode,
      address.country,
    ].filter(Boolean);
    if (parts.length === 0) return "";
    const query = encodeURIComponent(parts.join(", "));
    return `https://www.google.com/maps/search/?api=1&query=${query}`;
  }

  private _startEditing(section: 'contact' | 'shipping' | 'billing'): void {
    if (!this._order) return;

    if (section === 'contact') {
      this._editFormData = { email: this._order.billingAddress?.email || '' };
      this._regions = [];
    } else if (section === 'shipping') {
      this._editFormData = this._order.shippingAddress ? { ...this._order.shippingAddress } : {};
      void this._loadRegionsForCountry(this._editFormData.countryCode);
    } else if (section === 'billing') {
      this._editFormData = this._order.billingAddress ? { ...this._order.billingAddress } : {};
      void this._loadRegionsForCountry(this._editFormData.countryCode);
    }
    this._editingSection = section;
    this._validationErrors = {};
  }

  private async _loadRegionsForCountry(countryCode: string | null | undefined): Promise<void> {
    const requestId = ++this.#regionsRequestId;
    if (!countryCode) {
      this._regions = [];
      this._isLoadingRegions = false;
      return;
    }

    this._isLoadingRegions = true;
    const { data, error } = await MerchelloApi.getLocalityRegions(countryCode);
    if (!this.#isConnected || requestId !== this.#regionsRequestId) return;
    this._isLoadingRegions = false;
    this._regions = !error && data ? data : [];
  }

  private _cancelEditing(): void {
    this._editingSection = null;
    this._editFormData = {};
    this._validationErrors = {};
    this._regions = [];
  }

  private _validateEmail(email: string | null | undefined): boolean {
    if (!email) return true; // Email is optional
    const emailRegex = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
    return emailRegex.test(email);
  }

  private _validateAddress(): boolean {
    const errors: Record<string, string> = {};
    const data = this._editFormData;

    if (this._editingSection === 'contact') {
      if (data.email && !this._validateEmail(data.email)) {
        errors.email = localizeTerm(
          this,
          "merchelloOrders_validEmailRequired",
          "Please enter a valid email address",
        );
      }
    } else {
      // Address validation for shipping/billing
      if (!data.name?.trim()) {
        errors.name = localizeTerm(this, "merchelloOrders_nameRequired", "Name is required");
      }
      if (!data.addressOne?.trim()) {
        errors.addressOne = localizeTerm(this, "merchelloOrders_addressRequired", "Address is required");
      }
      if (!data.townCity?.trim()) {
        errors.townCity = localizeTerm(this, "merchelloOrders_cityRequired", "Town / City is required");
      }
      if (!data.postalCode?.trim()) {
        errors.postalCode = localizeTerm(this, "merchelloOrders_postcodeRequired", "Postcode is required");
      }
      if (!data.countryCode) {
        errors.countryCode = localizeTerm(this, "merchelloOrders_countryRequired", "Country is required");
      }
    }

    this._validationErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _saveEditing(): Promise<void> {
    if (!this._order || !this._editingSection) return;

    if (!this._validateAddress()) {
      return;
    }

    this._isSavingAddress = true;

    let result: { data?: AddressDto; error?: Error };

    if (this._editingSection === 'contact') {
      // Update only email on billing address
      const updatedAddress: AddressDto = {
        ...this._order.billingAddress,
        email: this._editFormData.email || null,
      } as AddressDto;
      result = await MerchelloApi.updateBillingAddress(this._order.id, updatedAddress);
    } else if (this._editingSection === 'shipping') {
      // Merge form data with existing address to ensure complete data is sent
      const completeAddress: AddressDto = {
        ...this._order.shippingAddress,
        ...this._editFormData
      } as AddressDto;
      result = await MerchelloApi.updateShippingAddress(this._order.id, completeAddress);
    } else {
      // Merge form data with existing billing address
      const completeAddress: AddressDto = {
        ...this._order.billingAddress,
        ...this._editFormData
      } as AddressDto;
      result = await MerchelloApi.updateBillingAddress(this._order.id, completeAddress);
    }

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    this._isSavingAddress = false;

    if (result.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
          message:
            result.error.message ||
            localizeTerm(this, "merchelloOrders_couldNotSaveAddress", "Could not save address changes"),
        },
      });
      return;
    }

    // Show success notification
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_addressUpdated", "Address updated"),
        message: localizeTerm(this, "merchelloOrders_changesSavedMessage", "Changes have been saved successfully"),
      },
    });

    // Reload order data and close edit mode
    this._editingSection = null;
    this._editFormData = {};
    this._validationErrors = {};
    this.#workspaceContext?.load(this._order.id);
  }

  private _startEditingPurchaseOrder(): void {
    if (!this._order) return;
    this._purchaseOrderValue = this._order.purchaseOrder || "";
    this._isEditingPurchaseOrder = true;
  }

  private _cancelEditingPurchaseOrder(): void {
    this._isEditingPurchaseOrder = false;
    this._purchaseOrderValue = "";
  }

  private async _savePurchaseOrder(): Promise<void> {
    if (!this._order) return;

    this._isSavingPurchaseOrder = true;

    const { error } = await MerchelloApi.updatePurchaseOrder(
      this._order.id,
      this._purchaseOrderValue.trim() || null
    );

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    this._isSavingPurchaseOrder = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
          message: error.message || localizeTerm(this, "merchelloOrders_couldNotSavePo", "Could not save purchase order"),
        },
      });
      return;
    }

    // Show success notification
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_poUpdated", "Purchase order updated"),
        message: localizeTerm(this, "merchelloOrders_changesSavedMessage", "Changes have been saved successfully"),
      },
    });

    // Reload order data and close edit mode
    this._isEditingPurchaseOrder = false;
    this._purchaseOrderValue = "";
    this.#workspaceContext?.load(this._order.id);
  }

  private _updateFormField(field: keyof AddressDto, value: string): void {
    const nextData: Partial<AddressDto> = { ...this._editFormData, [field]: value || null };
    if (field === "countyState") {
      // Clear stale regionCode when free-text county/state changes
      nextData.regionCode = null;
    }
    this._editFormData = nextData;
    // Clear validation error for this field when user types
    if (this._validationErrors[field]) {
      const { [field]: _, ...rest } = this._validationErrors;
      this._validationErrors = rest;
    }
  }

  private _handleInlineFormKeydown(e: KeyboardEvent, onSave: () => void, onCancel: () => void): void {
    if (e.key === "Escape") {
      e.preventDefault();
      onCancel();
    } else if (e.key === "Enter") {
      e.preventDefault();
      onSave();
    }
  }

  private _renderInput(field: keyof AddressDto, label: string, placeholder: string, type: string = "text"): TemplateResult {
    const hasError = !!this._validationErrors[field];
    const inputId = `inline-${this._editingSection}-${String(field)}`;
    const submitOnEnter = this._editingSection === "contact";
    return html`
      <div class="form-field ${hasError ? "has-error" : ""}">
        <label class="inline-field-label" for=${inputId}>${label}</label>
        <uui-input
          id=${inputId}
          type=${type}
          label=${label}
          placeholder=${placeholder}
          .value=${(this._editFormData[field] as string) || ""}
          @input=${(e: Event) => this._updateFormField(field, (e.target as HTMLInputElement).value)}
          @keydown=${(e: KeyboardEvent) => {
            if (e.key === "Escape") {
              e.preventDefault();
              this._cancelEditing();
            } else if (submitOnEnter && e.key === "Enter") {
              e.preventDefault();
              void this._saveEditing();
            }
          }}
        ></uui-input>
        ${hasError ? html`<span class="field-error">${this._validationErrors[field]}</span>` : nothing}
      </div>
    `;
  }

  private _renderRegionField(): TemplateResult {
    const hasError = !!this._validationErrors.countyState;
    const fieldId = `inline-${this._editingSection}-region`;
    const regionLabel = localizeTerm(this, "merchelloCommon_region", "County / State");
    if (this._isLoadingRegions) {
      return html`
        <div class="form-field">
          <label class="inline-field-label" for=${fieldId}>${regionLabel}</label>
          <uui-loader-bar></uui-loader-bar>
        </div>
      `;
    }

    if (this._regions.length > 0) {
      const currentCode = this._editFormData.regionCode ?? "";
      const currentName = this._editFormData.countyState ?? "";
      const options = [
        {
          name: localizeTerm(this, "merchelloOrders_selectStateRegionPlaceholder", "Select state / region..."),
          value: "",
          selected: !currentCode && !currentName,
        },
        ...this._regions.map((r) => ({
          name: r.name,
          value: r.regionCode,
          selected:
            (!!currentCode && r.regionCode.toLowerCase() === currentCode.toLowerCase()) ||
            (!currentCode && !!currentName && r.name.toLowerCase() === currentName.toLowerCase()),
        })),
      ];

      return html`
        <div class="form-field ${hasError ? "has-error" : ""}">
          <label class="inline-field-label" for=${fieldId}>${regionLabel}</label>
          <uui-select
            id=${fieldId}
            label=${regionLabel}
            .options=${options}
            @change=${(e: Event) => {
              const code = (e.target as HTMLSelectElement).value;
              const match = this._regions.find((r) => r.regionCode === code);
              this._editFormData = {
                ...this._editFormData,
                regionCode: match?.regionCode || null,
                countyState: match?.name || null,
              };
            }}
          ></uui-select>
          ${hasError ? html`<span class="field-error">${this._validationErrors.countyState}</span>` : nothing}
        </div>
      `;
    }

    return this._renderInput("countyState", regionLabel, regionLabel);
  }

  private _getCountryOptions(): Array<{ name: string; value: string; selected: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloOrders_selectCountryPlaceholder", "Select country..."),
        value: "",
        selected: !this._editFormData.countryCode,
      },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: this._editFormData.countryCode === c.code,
      })),
    ];
  }

  private _renderCountrySelect(): TemplateResult {
    const hasError = !!this._validationErrors.countryCode;
    const selectId = `inline-${this._editingSection}-country`;
    const countryLabel = localizeTerm(this, "merchelloCommon_country", "Country");
    return html`
      <div class="form-field ${hasError ? "has-error" : ""}">
        <label class="inline-field-label" for=${selectId}>${countryLabel}</label>
        <uui-select
          id=${selectId}
          label=${countryLabel}
          placeholder=${localizeTerm(this, "merchelloOrders_selectCountryPlaceholder", "Select country...")}
          .options=${this._getCountryOptions()}
          @change=${(e: Event) => {
            const select = e.target as HTMLSelectElement;
            const selectedCountry = this._countries.find((c) => c.code === select.value);
            this._editFormData = {
              ...this._editFormData,
              countryCode: select.value || null,
              country: selectedCountry?.name || null,
              countyState: null,
              regionCode: null,
            };
            void this._loadRegionsForCountry(select.value || null);
            if (this._validationErrors.countryCode) {
              const { countryCode: _, ...rest } = this._validationErrors;
              this._validationErrors = rest;
            }
          }}
        ></uui-select>
        ${hasError ? html`<span class="field-error">${this._validationErrors.countryCode}</span>` : nothing}
      </div>
    `;
  }

  private async _handleQuickMarkReadyForPickup(shipment: ShipmentDto): Promise<void> {
    if (!this._order || this._updatingPickupShipmentId) return;
    const orderId = this._order.id;
    this._updatingPickupShipmentId = shipment.id;
    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.ReadyForPickup,
    });
    if (!this.#isConnected) return;
    this._updatingPickupShipmentId = null;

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
    await this._reloadOrderAndPanels(orderId);
  }

  private async _handleQuickConfirmPickedUp(shipment: ShipmentDto): Promise<void> {
    if (!this._order || this._updatingPickupShipmentId) return;
    const orderId = this._order.id;
    this._updatingPickupShipmentId = shipment.id;
    const { error } = await MerchelloApi.updateShipmentStatus(shipment.id, {
      newStatus: ShipmentStatus.PickedUp,
      pickedUpBy: this._pickupCollectedByInput.trim() || undefined,
    });
    if (!this.#isConnected) return;
    this._updatingPickupShipmentId = null;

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
    this._confirmingPickupShipmentId = null;
    this._pickupCollectedByInput = "";
    await this._reloadOrderAndPanels(orderId);
  }

  private _renderFulfillmentShipmentsSummary(shipments: ShipmentDto[], isOrderCancelled: boolean): unknown {
    if (!shipments || shipments.length === 0) return nothing;
    const copyTrackingLabel = localizeTerm(this, "merchelloOrders_copyTrackingNumber", "Copy tracking number");
    const trackingNumberLabel = localizeTerm(this, "merchelloOrders_trackingNumberLabel", "Tracking number");
    const canFulfil = !isOrderCancelled && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil);
    const markReadyLabel = localizeTerm(this, "merchelloOrders_markReadyForPickup", "Mark Ready for Pickup");
    const confirmPickedUpLabel = localizeTerm(this, "merchelloOrders_confirmPickedUp", "Confirm Picked Up");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    return html`
      <div class="fulfillment-shipments-summary">
        ${shipments.map((shipment) => {
          const safeUrl = getSafeHttpUrl(shipment.trackingUrl);
          const canMarkReady = canFulfil && Boolean(shipment.isLocalPickup) && shipment.status === ShipmentStatus.Preparing;
          const canConfirmPickup = canFulfil && Boolean(shipment.isLocalPickup) && shipment.status === ShipmentStatus.ReadyForPickup;
          const isUpdatingThis = this._updatingPickupShipmentId === shipment.id;
          const isConfirmExpanded = this._confirmingPickupShipmentId === shipment.id;
          return html`
            <div class="fulfillment-shipment-item">
              <div class="fulfillment-shipment-pill">
                <span class="shipment-mini-badge ${shipment.statusCssClass}">
                  ${localizeStatusLabel(this, shipment.statusLabel, shipment.statusCssClass)}
                </span>
                ${shipment.isLocalPickup
                  ? html`
                      <span class="shipment-mini-carrier">
                        <uui-icon name="icon-store"></uui-icon>
                        ${shipment.pickedUpBy
                          ? localizeTerm(this, "merchelloOrders_pickedUpBy", "Picked up by %0%", shipment.pickedUpBy)
                          : localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup")}
                      </span>
                      ${canMarkReady
                        ? html`
                            <uui-button
                              look="primary"
                              color="positive"
                              compact
                              label=${markReadyLabel}
                              ?disabled=${this._updatingPickupShipmentId !== null}
                              @click=${() => void this._handleQuickMarkReadyForPickup(shipment)}
                            >
                              ${isUpdatingThis ? html`<uui-loader-circle></uui-loader-circle>` : markReadyLabel}
                            </uui-button>
                          `
                        : nothing}
                      ${canConfirmPickup
                        ? html`
                            <uui-button
                              look="primary"
                              color="positive"
                              compact
                              label=${confirmPickedUpLabel}
                              ?disabled=${this._updatingPickupShipmentId !== null}
                              @click=${() => {
                                if (isConfirmExpanded) {
                                  this._confirmingPickupShipmentId = null;
                                  this._pickupCollectedByInput = "";
                                } else {
                                  this._confirmingPickupShipmentId = shipment.id;
                                  this._pickupCollectedByInput = "";
                                }
                              }}
                            >
                              ${confirmPickedUpLabel}
                            </uui-button>
                          `
                        : nothing}
                    `
                  : html`
                      ${shipment.carrier ? html`<span class="shipment-mini-carrier">${shipment.carrier}</span>` : nothing}
                      ${shipment.trackingNumber
                        ? html`
                            ${safeUrl
                              ? html`<a href=${safeUrl} target="_blank" rel="noopener noreferrer" class="shipment-mini-tracking">${shipment.trackingNumber}</a>`
                              : html`<span class="shipment-mini-tracking">${shipment.trackingNumber}</span>`}
                            <uui-button
                              look="secondary"
                              compact
                              label=${copyTrackingLabel}
                              title=${copyTrackingLabel}
                              @click=${() => this._copyValue(shipment.trackingNumber!, trackingNumberLabel)}
                            >
                              <uui-icon name="icon-documents"></uui-icon>
                            </uui-button>
                          `
                        : html`<span class="muted">${localizeTerm(this, "merchelloOrders_noTrackingNumber", "No tracking number")}</span>`}
                    `}
              </div>
              ${canConfirmPickup && isConfirmExpanded
                ? html`
                    <div class="quick-pickup-confirm-row">
                      <uui-input
                        label=${localizeTerm(this, "merchelloOrders_collectedByPlaceholder", "Customer or collector name (optional)")}
                        placeholder=${localizeTerm(this, "merchelloOrders_collectedByPlaceholder", "Customer or collector name (optional)")}
                        .value=${this._pickupCollectedByInput}
                        @input=${(e: Event) => (this._pickupCollectedByInput = (e.target as HTMLInputElement).value)}
                      ></uui-input>
                      <uui-button
                        look="secondary"
                        compact
                        label=${cancelLabel}
                        ?disabled=${isUpdatingThis}
                        @click=${() => {
                          this._confirmingPickupShipmentId = null;
                          this._pickupCollectedByInput = "";
                        }}
                      >
                        ${cancelLabel}
                      </uui-button>
                      <uui-button
                        look="primary"
                        color="positive"
                        compact
                        label=${confirmPickedUpLabel}
                        ?disabled=${isUpdatingThis}
                        @click=${() => void this._handleQuickConfirmPickedUp(shipment)}
                      >
                        ${isUpdatingThis ? html`<uui-loader-circle></uui-loader-circle>` : confirmPickedUpLabel}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </div>
          `;
        })}
      </div>
    `;
  }

  private async _openQuickManualPaymentModal(): Promise<void> {
    if (!this._order || this._order.isCancelled) return;

    const order = this._order;
    const followed = await this.#paymentDialog.open<ManualPaymentModalValue, ManualPaymentResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_MANUAL_PAYMENT_MODAL, {
          data: {
            invoiceId: order.id,
            balanceDue: order.balanceDue,
            currencyCode: order.currencyCode,
            currencySymbol: order.currencySymbol,
            storeCurrencyCode: order.storeCurrencyCode,
            storeCurrencySymbol: order.storeCurrencySymbol,
            balanceDueInStoreCurrency: order.balanceDueInStoreCurrency,
            onRequest,
          },
        })
        .onSubmit(),
    );
    if (!this.#isConnected || !followed?.response) return;

    if (followed.response.error) {
      if (followed.isAnswerUnseen) this._notifyError(followed.response.error.message);
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_paymentRecorded", "Payment Recorded"),
          message: localizeTerm(
            this,
            "merchelloOrders_manualPaymentRecordedMessage",
            "Manual payment recorded successfully.",
          ),
        },
      });
    }
    this._handlePaymentChange();
  }

  private _renderFulfillmentCard(fulfillmentOrder: FulfillmentOrderDto): unknown {
    const isOrderCancelled = this._order?.isCancelled || fulfillmentOrder.status === OrderStatus.Cancelled;
    const canFulfill = !isOrderCancelled && (fulfillmentOrder.canFulfill ?? (this._order?.canFulfill ?? false));
    const isReleasing = this._releasingOrderId === fulfillmentOrder.id;
    const isRetrying = this._retryingOrderId === fulfillmentOrder.id;
    const awaitingExplicitReleasePayment =
      !isSimpleMode() &&
      !isOrderCancelled &&
      fulfillmentOrder.supplierDirectSubmissionTrigger === "ExplicitRelease" &&
      !fulfillmentOrder.fulfilmentProviderReference &&
      !fulfillmentOrder.canReleaseSupplierDirect &&
      (this._order?.balanceDue ?? 0) > 0;
    const currencyCode = this._order?.currencyCode;
    const currencySymbol = this._order?.currencySymbol;
    const lineItemRows = this._getFulfillmentLineItemRows(fulfillmentOrder.lineItems ?? []);
    const copyProviderRefLabel = localizeTerm(
      this,
      "merchelloOrders_copyProviderReference",
      "Copy provider reference",
    );
    const providerRefLabel = localizeTerm(this, "merchelloOrders_providerReference", "Provider reference");
    const fulfilLabel = fulfillmentOrder.isLocalPickup
      ? localizeTerm(this, "merchelloOrders_preparePickup", "Prepare Pickup")
      : localizeTerm(this, "merchelloOrders_fulfil", "Fulfil");
    const releaseToSupplierLabel = localizeTerm(this, "merchelloOrders_releaseToSupplier", "Release to Supplier");
    const canEditOrder = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
    const canPlaceHold = canEditOrder && (fulfillmentOrder.canPlaceHold ?? false);
    const placeHoldLabel = fulfillmentOrder.hold
      ? localizeTerm(this, "merchelloOrders_keepOnHold", "Keep on hold")
      : localizeTerm(this, "merchelloOrders_putOnHold", "Put on hold");

    const disabledFulfillLabel =
      fulfillmentOrder.status === OrderStatus.Shipped || fulfillmentOrder.status === OrderStatus.Completed
        ? localizeTerm(this, "merchelloStatus_fulfilled", "Fulfilled")
        : fulfillmentOrder.status === OrderStatus.Processing
          ? localizeTerm(this, "merchelloOrders_statusAssigned", "Assigned")
          : localizeFulfilmentStatusLabel(this, fulfillmentOrder.statusLabel);

    return html`
      <div class="card fulfillment-card">
        <div class="fulfillment-header">
          <span class="fulfillment-status-badge ${fulfillmentOrder.statusCssClass}">
            <uui-icon name="icon-box"></uui-icon>
            ${localizeFulfilmentStatusLabel(this, fulfillmentOrder.statusLabel)}
          </span>
          ${this._customStatuses.length > 0 && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
            ? html`
                <div class="custom-status-control">
                  ${fulfillmentOrder.customOrderStatusName
                    ? html`<span
                        class="custom-status-dot"
                        style="background:${fulfillmentOrder.customOrderStatusColorHex || '#3544B1'}"
                        aria-hidden="true"
                      ></span>`
                    : nothing}
                  <uui-select
                    class="custom-status-select"
                    data-custom-status=${fulfillmentOrder.id}
                    label=${localizeTerm(this, "merchelloOrders_customOrderStageLabel", "Custom order stage")}
                    ?disabled=${this._updatingCustomStatusOrderId === fulfillmentOrder.id}
                    .options=${[
                      {
                        name: localizeTerm(this, "merchelloOrders_noCustomStage", "No custom stage"),
                        value: NO_CUSTOM_STATUS_VALUE,
                        selected: !fulfillmentOrder.customOrderStatusId,
                      },
                      ...this._customStatuses.map((cs) => ({
                        name: cs.name,
                        value: cs.id,
                        selected: cs.id === fulfillmentOrder.customOrderStatusId,
                      })),
                    ]}
                    @change=${(e: Event) =>
                      void this._handleCustomStatusChange(fulfillmentOrder, e.target as HTMLSelectElement)}
                  ></uui-select>
                </div>
              `
            : fulfillmentOrder.customOrderStatusName
              ? html`
                  <span
                    class="custom-status-pill"
                    style="--custom-status-color: ${fulfillmentOrder.customOrderStatusColorHex || '#3544B1'}"
                  >
                    <span class="custom-status-dot"></span>
                    ${fulfillmentOrder.customOrderStatusName}
                  </span>
                `
              : nothing}
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead)
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloOrders_printPackingSlipLabel", "Print Packing Slip")}
                  ?disabled=${this._isDownloadingDocument}
                  @click=${() => void this._handleDownloadPackingSlipPdf(fulfillmentOrder.id)}
                >
                  ${localizeTerm(this, "merchelloOrders_packingSlip", "Packing Slip")}
                </uui-button>
              `
            : nothing}
          ${fulfillmentOrder.isLocalPickup ? html`
            <uui-tag color="default" look="secondary">
              ${localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup")}
            </uui-tag>
          ` : nothing}
          ${!isSimpleMode() && fulfillmentOrder.warehouseName ? html`
            <span class="fulfillment-warehouse-badge">
              <uui-icon name="icon-home"></uui-icon>
              ${fulfillmentOrder.warehouseName}
            </span>
          ` : nothing}
          ${!isSimpleMode() && fulfillmentOrder.fulfilmentProviderName ? html`
            <span class="fulfillment-provider-badge">
              <uui-icon name="icon-server"></uui-icon>
              ${fulfillmentOrder.fulfilmentProviderName}
              ${fulfillmentOrder.fulfilmentProviderReference ? html`
                <span class="fulfillment-provider-ref">#${fulfillmentOrder.fulfilmentProviderReference}</span>
                <uui-button
                  look="secondary"
                  compact
                  label=${copyProviderRefLabel}
                  title=${copyProviderRefLabel}
                  @click=${() => this._copyValue(fulfillmentOrder.fulfilmentProviderReference!, providerRefLabel)}
                >
                  <uui-icon name="icon-documents"></uui-icon>
                </uui-button>
              ` : nothing}
              ${fulfillmentOrder.fulfilmentProviderStatus ? html`
                <span class="fulfillment-provider-status">· ${fulfillmentOrder.fulfilmentProviderStatus}</span>
              ` : nothing}
            </span>
          ` : nothing}
          ${!isSimpleMode() && fulfillmentOrder.fulfilmentSubmittedAt ? html`
            <span class="fulfillment-submitted-at" title=${formatDateTime(fulfillmentOrder.fulfilmentSubmittedAt)}>
              ${localizeTerm(
                this,
                "merchelloOrders_submittedDate",
                "Submitted %0%",
                formatShortDate(fulfillmentOrder.fulfilmentSubmittedAt),
              )}
            </span>
          ` : nothing}
        </div>
        ${fulfillmentOrder.hold
          ? html`
              <merchello-order-hold-panel
                data-hold-control=${canPlaceHold ? nothing : fulfillmentOrder.id}
                .hold=${fulfillmentOrder.hold}
                ?canRelease=${canEditOrder}
                @release-hold=${() => void this._openOrderHoldModal(fulfillmentOrder, "release")}
              ></merchello-order-hold-panel>
            `
          : nothing}
        ${!isSimpleMode() && fulfillmentOrder.fulfilmentErrorMessage ? html`
          <div class="fulfillment-error" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <span class="fulfillment-error-text">${fulfillmentOrder.fulfilmentErrorMessage}</span>
            ${fulfillmentOrder.fulfilmentRetryCount > 0 ? html`
              <span class="fulfillment-retry-count">
                (${fulfillmentOrder.fulfilmentRetryCount === 1
                  ? localizeTerm(this, "merchelloOrders_attemptSingular", "%0% attempt", fulfillmentOrder.fulfilmentRetryCount)
                  : localizeTerm(this, "merchelloOrders_attemptPlural", "%0% attempts", fulfillmentOrder.fulfilmentRetryCount)})
              </span>
            ` : nothing}
            ${fulfillmentOrder.canRetryFulfilment && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil) ? html`
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(this, "merchelloOrders_retryFulfilmentLabel", "Retry fulfilment")}
                ?disabled=${isRetrying}
                @click=${() => this._retryFulfilmentOrder(fulfillmentOrder)}
              >
                ${isRetrying
                  ? localizeTerm(this, "merchelloOrders_retrying", "Retrying...")
                  : localizeTerm(this, "merchelloOrders_retryFulfilment", "Retry Fulfilment")}
              </uui-button>
            ` : nothing}
          </div>
        ` : nothing}
        ${awaitingExplicitReleasePayment ? html`
          <div class="fulfillment-release-hint">
            <uui-icon name="icon-info"></uui-icon>
            <span>
              ${localizeTerm(
                this,
                "merchelloOrders_supplierDirectReleaseHint",
                "Supplier Direct release will be available once this invoice is paid in full.",
              )}
            </span>
          </div>
        ` : nothing}
        <div class="fulfillment-shipping-method">
          <uui-icon name=${fulfillmentOrder.isLocalPickup ? "icon-store" : "icon-truck"}></uui-icon>
          <div class="fulfillment-shipping-details">
            <span class="fulfillment-shipping-name">${fulfillmentOrder.deliveryMethod}</span>
            <span class="fulfillment-shipping-cost ${fulfillmentOrder.shippingCost === 0 ? "free-shipping" : ""}">
              ${fulfillmentOrder.shippingCost === 0
                ? localizeTerm(this, "merchelloOrders_free", "FREE")
                : formatCurrency(fulfillmentOrder.shippingCost, currencyCode, currencySymbol)}
            </span>
          </div>
        </div>
        ${this._renderFulfillmentShipmentsSummary(fulfillmentOrder.shipments, isOrderCancelled)}
        <div class="fulfillment-line-items">
          ${lineItemRows.map((lineItemRow) =>
            this._renderFulfillmentLineItem(
              lineItemRow.item,
              lineItemRow.isChild,
              currencyCode,
              currencySymbol,
              fulfillmentOrder.id
            ))}
        </div>
        <div class="fulfillment-footer">
          <div class="fulfillment-actions">
            <merchello-actions-dropdown
              category="order"
              .invoiceId=${this._order?.id}
              .orderId=${fulfillmentOrder.id}
              @action-completed=${this._handleActionCompleted}
            ></merchello-actions-dropdown>
            ${canPlaceHold
              ? html`
                  <uui-button
                    look="secondary"
                    data-hold-control=${fulfillmentOrder.id}
                    label=${placeHoldLabel}
                    @click=${() => void this._openOrderHoldModal(fulfillmentOrder, "place")}
                  >
                    ${placeHoldLabel}
                  </uui-button>
                `
              : nothing}
            ${!isSimpleMode() && fulfillmentOrder.canReleaseSupplierDirect && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil)
              ? html`
                  <uui-button
                    look="secondary"
                    label=${releaseToSupplierLabel}
                    ?disabled=${isReleasing}
                    @click=${() => this._releaseSupplierDirectOrder(fulfillmentOrder)}
                  >
                    ${isReleasing
                      ? localizeTerm(this, "merchelloOrders_releasing", "Releasing...")
                      : releaseToSupplierLabel}
                  </uui-button>
                `
              : nothing}
            ${!isOrderCancelled && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil)
              ? html`
                  <uui-button
                    look="${canFulfill ? "primary" : "secondary"}"
                    color="${canFulfill ? "positive" : "default"}"
                    label="${canFulfill ? fulfilLabel : disabledFulfillLabel}"
                    ?disabled=${!canFulfill}
                    @click=${canFulfill ? this._openFulfillmentModal : nothing}
                  >
                    ${canFulfill ? fulfilLabel : disabledFulfillLabel}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
      </div>
    `;
  }

  private _isAddonLineItem(lineItem: LineItemDto): boolean {
    return lineItem.isAddon || lineItem.lineItemType === "Addon" || Boolean(lineItem.parentLineItemId) || Boolean(lineItem.parentLineItemSku);
  }

  private _isCustomLineItem(lineItem: LineItemDto): boolean {
    return lineItem.lineItemType === "Custom";
  }

  private _getFulfillmentLineItemRows(lineItems: LineItemDto[]): Array<{ item: LineItemDto; isChild: boolean }> {
    const addonItems = lineItems.filter((lineItem) => this._isAddonLineItem(lineItem));
    const parentItems = lineItems.filter((lineItem) => !this._isAddonLineItem(lineItem));

    const addonsByParentId = new Map<string, LineItemDto[]>();
    const addonsByParentSku = new Map<string, LineItemDto[]>();
    addonItems.forEach((addon) => {
      const parentId = addon.parentLineItemId?.trim();
      if (parentId) {
        const currentItemsById = addonsByParentId.get(parentId);
        if (currentItemsById) {
          currentItemsById.push(addon);
        } else {
          addonsByParentId.set(parentId, [addon]);
        }
        return;
      }

      const parentSku = addon.parentLineItemSku?.trim();
      if (!parentSku) return;

      const currentItems = addonsByParentSku.get(parentSku);
      if (currentItems) {
        currentItems.push(addon);
      } else {
        addonsByParentSku.set(parentSku, [addon]);
      }
    });

    const rows: Array<{ item: LineItemDto; isChild: boolean }> = [];
    const renderedAddonIds = new Set<string>();

    parentItems.forEach((parent) => {
      rows.push({ item: parent, isChild: false });

      const inlineChildren = (parent.childLineItems ?? []).filter((child) => this._isAddonLineItem(child));
      const parentId = parent.id?.trim();
      const parentSku = parent.sku?.trim();
      const childrenById = parentId ? (addonsByParentId.get(parentId) ?? []) : [];
      const childrenBySku = parentSku ? (addonsByParentSku.get(parentSku) ?? []) : [];
      const children = [...inlineChildren, ...childrenById, ...childrenBySku]
        .filter((child, index, allChildren) => allChildren.findIndex((x) => x.id === child.id) === index);

      children.forEach((child) => {
        rows.push({ item: child, isChild: true });
        renderedAddonIds.add(child.id);
      });
    });

    addonItems.forEach((addon) => {
      if (!renderedAddonIds.has(addon.id)) {
        rows.push({ item: addon, isChild: false });
      }
    });

    return rows;
  }

  private _resolveFulfillmentMediaKey(lineItem: LineItemDto, isChild: boolean): string | null {
    if (isChild || this._isAddonLineItem(lineItem) || this._isCustomLineItem(lineItem)) {
      return null;
    }

    const mediaKey = lineItem.imageUrl?.trim();
    return mediaKey ? mediaKey : null;
  }

  private _renderFulfillmentLineItem(
    lineItem: LineItemDto,
    isChild: boolean,
    currencyCode: string | undefined,
    currencySymbol: string | undefined,
    orderId?: string
  ): unknown {
    const isAddon = isChild || this._isAddonLineItem(lineItem);
    const mediaKey = this._resolveFulfillmentMediaKey(lineItem, isChild);
    const selectedOptions = isAddon ? [] : (lineItem.selectedOptions ?? []);
    const addonLabel = localizeTerm(this, "merchelloOrders_addon", "Add-on");
    const lineItemName = isAddon
      ? lineItem.name || lineItem.productRootName || addonLabel
      : lineItem.productRootName || lineItem.name || localizeTerm(this, "merchelloOrders_unknownItem", "Unknown item");
    const amountPrefix = isAddon ? "+" : "";

    return html`
      <div class="fulfillment-line-item ${isAddon ? "is-addon" : ""}">
        <div class="fulfillment-item-main">
          ${isAddon ? html`
            <div class="addon-indicator">
              <span class="addon-connector"></span>
              <span class="addon-badge">${addonLabel}</span>
            </div>
          ` : nothing}
          <merchello-line-item-identity
            .mediaKey=${mediaKey ?? null}
            name=${lineItemName}
            .selectedOptions=${selectedOptions}
            sku=${lineItem.sku || ""}
            ?hide-placeholder=${isAddon || lineItem.lineItemType === "Custom"}
            size="large">
          </merchello-line-item-identity>
        </div>
        <div class="fulfillment-item-pricing">
          <span class="fulfillment-item-price">${amountPrefix}${formatCurrency(lineItem.amount, currencyCode, currencySymbol)}</span>
          <span class="fulfillment-item-multiply">x</span>
          <span class="fulfillment-item-qty">${lineItem.quantity}</span>
        </div>
        <div class="fulfillment-item-total">${amountPrefix}${formatCurrency(lineItem.calculatedTotal, currencyCode, currencySymbol)}</div>
        <merchello-order-line-actions-slot
          invoiceId=${this._order?.id ?? ""}
          orderId=${orderId ?? ""}
          lineItemId=${lineItem.id}
          sku=${lineItem.sku || ""}
          name=${lineItemName}
          .quantity=${lineItem.quantity}>
        </merchello-order-line-actions-slot>
      </div>
    `;
  }

  private async _handleOrderPropertyChange(
    e: CustomEvent<{ invoiceId: string; alias: string; value: string }>,
  ): Promise<void> {
    if (!this._order) return;
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_permissionDenied", "Permission denied"),
          message: localizeTerm(
            this,
            "merchelloOrders_permissionDeniedOrderProperties",
            "You do not have permission to edit order properties.",
          ),
        },
      });
      return;
    }

    const { invoiceId, alias, value } = e.detail;
    const { data, error } = await MerchelloApi.updateOrderExtendedDataProperty(invoiceId, alias, value);
    if (!this.#isConnected) return;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_failedToSaveProperty", "Failed to save property"),
          message: error.message,
        },
      });
      return;
    }

    this._order = {
      ...this._order,
      extendedData: data ?? { ...(this._order.extendedData ?? {}), [alias]: value },
    };
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_saved", "Saved"),
        message: localizeTerm(this, "merchelloOrders_updatedPropertyMessage", "Updated %0%.", alias),
      },
    });
  }

  private _getDateGroupLabel(date: Date): string {
    const today = new Date();
    const yesterday = new Date(today);
    yesterday.setDate(yesterday.getDate() - 1);

    const isToday = date.toDateString() === today.toDateString();
    const isYesterday = date.toDateString() === yesterday.toDateString();

    if (isToday) return localizeTerm(this, "merchelloOrders_today", "Today");
    if (isYesterday) return localizeTerm(this, "merchelloOrders_yesterday", "Yesterday");

    const sameYear = date.getFullYear() === today.getFullYear();
    return date.toLocaleDateString(getActiveBackofficeLocale(this), {
      weekday: "long",
      month: "long",
      day: "numeric",
      ...(sameYear ? {} : { year: "numeric" }),
    });
  }

  private _formatTimeOnly(dateStr: string): string {
    const date = new Date(dateStr);
    return date.toLocaleTimeString(getActiveBackofficeLocale(this), { hour: '2-digit', minute: '2-digit' });
  }

  private _groupTimelineEntriesByDate(
    entries: Array<
      | { kind: "note"; date: string; note: InvoiceNoteDto }
      | { kind: "email"; date: string; delivery: OrderEmailDeliveryDto }
    >,
  ): Map<
    string,
    Array<
      | { kind: "note"; date: string; note: InvoiceNoteDto }
      | { kind: "email"; date: string; delivery: OrderEmailDeliveryDto }
    >
  > {
    const groups = new Map<
      string,
      Array<
        | { kind: "note"; date: string; note: InvoiceNoteDto }
        | { kind: "email"; date: string; delivery: OrderEmailDeliveryDto }
      >
    >();

    const sorted = [...entries].sort((a, b) => new Date(b.date).getTime() - new Date(a.date).getTime());

    for (const entry of sorted) {
      const date = new Date(entry.date);
      const groupKey = this._getDateGroupLabel(date);

      if (!groups.has(groupKey)) {
        groups.set(groupKey, []);
      }
      groups.get(groupKey)!.push(entry);
    }

    return groups;
  }

  private _handlePaymentChange(): void {
    // Reload order data and refresh sibling panels when payment changes
    if (this._order) {
      void this._reloadOrderAndPanels(this._order.id);
    }
  }

  private _handleActionCompleted(): void {
    if (this._order) {
      void this._reloadOrderAndPanels(this._order.id);
    }
  }

  private async _handlePostNote(): Promise<void> {
    if (!this._order || !this._newNoteText.trim() || this._isPostingNote) return;

    const orderId = this._order.id;
    this._isPostingNote = true;
    this._noteError = null;

    const { error } = await MerchelloApi.addInvoiceNote(orderId, {
      text: this._newNoteText.trim(),
      isVisibleToCustomer: this._isVisibleToCustomer,
    });

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    this._isPostingNote = false;

    if (error) {
      const failedToPostNote = localizeTerm(this, "merchelloOrders_failedToPostNote", "Failed to post note");
      this._noteError = error.message || failedToPostNote;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: failedToPostNote,
          message: error.message || localizeTerm(this, "merchelloOrders_couldNotSaveNote", "Could not save the note"),
        },
      });
      return;
    }

    // Show success notification
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_noteAdded", "Note added"),
        message: localizeTerm(this, "merchelloOrders_notePostedMessage", "Your note has been posted"),
      },
    });

    // Clear form and reload order
    this._newNoteText = "";
    this._isVisibleToCustomer = false;
    await this._reloadOrderAndPanels(orderId);
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    const backToOrdersLabel = localizeTerm(this, "merchelloOrders_backToOrdersLabel", "Back to orders");
    const backToOrdersText = localizeTerm(this, "merchelloOrders_backToOrders", "Back to Orders");
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <div class="error-state-container">
        <div class="error" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._loadError || localizeTerm(this, "merchelloOrders_failedToLoadOrderPeriod", "Failed to load order.")}</span>
        </div>
        <div class="error-state-actions">
          <uui-button look="secondary" href=${getOrdersListHref()} label=${backToOrdersLabel}>
            ${backToOrdersText}
          </uui-button>
          <uui-button look="primary" label=${retryLabel} @click=${() => this.#workspaceContext?.reload()}>
            ${retryLabel}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderNotFoundState(): unknown {
    return html`
      <div class="error-state-container">
        <div class="error" role="alert">${localizeTerm(this, "merchelloOrders_orderNotFound", "Order not found")}</div>
        <div class="error-state-actions">
          <uui-button
            look="secondary"
            href=${getOrdersListHref()}
            label=${localizeTerm(this, "merchelloOrders_backToOrdersLabel", "Back to orders")}
          >
            ${localizeTerm(this, "merchelloOrders_backToOrders", "Back to Orders")}
          </uui-button>
        </div>
      </div>
    `;
  }

  /**
   * Renders a source badge for non-web orders (UCP, API, POS, etc.)
   */
  private _renderSourceBadge(order: OrderDetailDto): unknown {
    // Don't show badge for standard web orders
    if (!order.source || order.source.type === "web") {
      return nothing;
    }

    const sourceLabel = order.source.displayName || order.source.sourceName || order.source.type.toUpperCase();
    const sourceClass = `source-${order.source.type}`;

    return html`<span class="badge source ${sourceClass}" title="${this._getSourceTooltip(order)}">${sourceLabel}</span>`;
  }

  /**
   * Gets tooltip text for source badge showing full details
   */
  private _getSourceTooltip(order: OrderDetailDto): string {
    if (!order.source) return "";

    const parts: string[] = [];
    parts.push(
      localizeTerm(this, "merchelloOrders_sourceTooltipName", "Source: %0%", order.source.displayName || order.source.type),
    );

    if (order.source.sourceId) {
      parts.push(localizeTerm(this, "merchelloOrders_sourceTooltipId", "ID: %0%", order.source.sourceId));
    }
    if (order.source.protocolVersion) {
      parts.push(localizeTerm(this, "merchelloOrders_sourceTooltipVersion", "Version: %0%", order.source.protocolVersion));
    }

    return parts.join("\n");
  }

  override render() {
    if (this._isLoading) {
      return this._renderLoadingState();
    }

    if (this._loadError && !this._order) {
      return this._renderErrorState();
    }

    if (!this._order) {
      return this._renderNotFoundState();
    }

    const order = this._order;
    const activeTab = this._getActiveTab();
    const totalShipmentCount = order.orders.reduce((sum, o) => sum + (o.shipments?.length ?? 0), 0);
    const canEdit = this._canEditInvoice();
    const hasRiskAlert =
      order.maxRiskScore != null && (order.riskLevel === "high" || order.riskLevel === "medium");
    const shippingMethodLabel =
      order.orders.length > 1
        ? localizeTerm(this, "merchelloOrders_orderCountSummary", "%0% orders", order.orders.length)
        : order.orders[0]?.deliveryMethod || localizeTerm(this, "merchelloOrders_standard", "Standard");

    const copyInvoiceNumberLabel = localizeTerm(this, "merchelloOrders_copyInvoiceNumber", "Copy invoice number");
    const invoiceNumberLabel = localizeTerm(this, "merchelloOrders_invoiceNumber", "Invoice number");
    const tabDetailsLabel = localizeTerm(this, "merchelloOrders_tabDetails", "Details");
    const tabShipmentsLabel = localizeTerm(this, "merchelloOrders_tabShipments", "Shipments");
    const tabPaymentsLabel = localizeTerm(this, "merchelloOrders_tabPayments", "Payments");
    const recordPaymentLabel = localizeTerm(this, "merchelloOrders_recordPayment", "Record Payment");
    const issueRefundLabel = localizeTerm(this, "merchelloOrders_issueRefund", "Issue Refund");
    const managePaymentsLabel = localizeTerm(this, "merchelloOrders_managePayments", "Manage Payments");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const saveLabel = localizeTerm(this, "merchelloCommon_save", "Save");
    const savingLabel = localizeTerm(this, "merchelloCommon_saving", "Saving...");
    const nameLabel = localizeTerm(this, "merchelloCommon_name", "Name");
    const companyLabel = localizeTerm(this, "merchelloOrders_company", "Company");
    const addressLine1Label = localizeTerm(this, "merchelloOrders_addressLine1", "Address Line 1");
    const addressLine2Label = localizeTerm(this, "merchelloOrders_addressLine2", "Address Line 2");
    const cityLabel = localizeTerm(this, "merchelloCommon_city", "Town / City");
    const postcodeLabel = localizeTerm(this, "merchelloCommon_postcode", "Postcode");
    const phoneLabel = localizeTerm(this, "merchelloCommon_phone", "Phone");
    const emailLabel = localizeTerm(this, "merchelloCommon_email", "Email");
    const emailAddressLabel = localizeTerm(this, "merchelloOrders_emailAddress", "Email address");
    const copyEmailLabel = localizeTerm(this, "merchelloOrders_copyEmail", "Copy email");
    const copyPoLabel = localizeTerm(this, "merchelloOrders_copyPoNumber", "Copy PO number");
    const poNumberLabel = localizeTerm(this, "merchelloOrders_poNumber", "PO number");
    const copyShippingAddressLabel = localizeTerm(this, "merchelloOrders_copyShippingAddress", "Copy shipping address");
    const shippingAddressLabel = localizeTerm(this, "merchelloOrders_shippingAddress", "Shipping address");
    const visibleToCustomerLabel = localizeTerm(this, "merchelloOrders_visibleToCustomer", "Visible to customer");
    const postToCustomerLabel = localizeTerm(this, "merchelloOrders_postToCustomer", "Post to Customer");
    const postLabel = localizeTerm(this, "merchelloOrders_post", "Post");
    const exportCsvLabel = localizeTerm(this, "merchelloOrders_exportCsv", "Export CSV");
    const deleteInvoiceLabel = localizeTerm(this, "merchelloOrders_deleteInvoice", "Delete Invoice");
    const cancelInvoiceLabel = localizeTerm(this, "merchelloOrders_cancelInvoice", "Cancel Invoice");
    const editOrderLabel = localizeTerm(this, "merchelloOrders_editOrder", "Edit Order");
    const localizedBalanceLabel = localizeBalanceStatusLabel(this, order.balanceStatusLabel);

    const cancelledSummary = order.dateCancelled
      ? order.cancelledBy
        ? localizeTerm(
            this,
            "merchelloOrders_cancelledOnBy",
            "Cancelled on %0% by %1%",
            formatDateTime(order.dateCancelled),
            order.cancelledBy,
          )
        : localizeTerm(this, "merchelloOrders_cancelledOn", "Cancelled on %0%", formatDateTime(order.dateCancelled))
      : order.cancelledBy
        ? localizeTerm(
            this,
            "merchelloOrders_invoiceHasBeenCancelledBy",
            "This invoice has been cancelled by %0%",
            order.cancelledBy,
          )
        : localizeTerm(this, "merchelloOrders_invoiceHasBeenCancelled", "This invoice has been cancelled");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <!-- Back button -->
        <uui-button
          slot="header"
          compact
          href=${getOrdersListHref()}
          label=${localizeTerm(this, "merchelloOrders_backToOrdersLabel", "Back to orders")}
          class="back-button"
        >
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <!-- Header with order info -->
        <div id="header" slot="header">
          <umb-icon name="icon-receipt-dollar"></umb-icon>
          <div class="header-title">
            <div class="header-title-row">
              <h1>${order.invoiceNumber || localizeTerm(this, "merchelloOrders_orderSingular", "Order")}</h1>
              ${order.invoiceNumber ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${copyInvoiceNumberLabel}
                  title=${copyInvoiceNumberLabel}
                  @click=${() => this._copyValue(order.invoiceNumber, invoiceNumberLabel)}
                >
                  <uui-icon name="icon-documents"></uui-icon>
                </uui-button>
              ` : nothing}
            </div>
            <span class="order-meta">
              ${localizeTerm(
                this,
                "merchelloOrders_orderMetaFromChannel",
                "%0% from %1%",
                formatDateTime(order.dateCreated),
                order.channel,
              )}
            </span>
          </div>
          <span class="badge ${order.paymentStatusCssClass}">
            ${localizeStatusLabel(this, order.paymentStatusDisplay, order.paymentStatusCssClass)}
          </span>
          <span class="badge ${order.fulfillmentStatusCssClass}">
            ${localizeFulfilmentStatusLabel(this, order.fulfillmentStatus)}
          </span>
          ${order.storeCurrencyCode && order.currencyCode !== order.storeCurrencyCode
            ? html`<span
                class="badge currency-badge"
                title=${order.pricingExchangeRate
                  ? localizeTerm(
                      this,
                      "merchelloOrders_multiCurrencyTooltipRate",
                      "Multi-currency order: 1 %0% = %1% %2%",
                      order.currencyCode,
                      formatNumber(order.pricingExchangeRate, 4),
                      order.storeCurrencyCode,
                    )
                  : localizeTerm(
                      this,
                      "merchelloOrders_multiCurrencyTooltipStore",
                      "Customer currency: %0% (Store: %1%)",
                      order.currencyCode,
                      order.storeCurrencyCode,
                    )}
              >${order.currencyCode}</span>`
            : nothing}
          ${order.isCancelled ? html`<span class="badge cancelled">${localizeTerm(this, "merchelloStatus_cancelled", "Cancelled")}</span>` : nothing}
          ${order.isArchived ? html`<span class="badge archived-badge">${localizeTerm(this, "merchelloOrders_archivedBadge", "Archived")}</span>` : nothing}
          ${order.isGift
            ? html`<span class="badge gift-badge" title=${localizeTerm(this, "merchelloOrders_giftOrderTooltip", "Gift order (prices hidden on packing slip)")}>
                <uui-icon name="icon-gift"></uui-icon>
                ${localizeTerm(this, "merchelloOrders_giftBadge", "Gift")}
              </span>`
            : nothing}
          ${order.isOverdue ? html`<span class="badge cancelled">${localizeTerm(this, "merchelloStatus_overdue", "Overdue")}</span>` : nothing}
          ${hasRiskAlert
            ? html`<span
                class="badge ${order.riskLevel === "high" ? "cancelled" : "partial"}"
                title=${order.maxRiskScoreSource
                  ? localizeTerm(
                      this,
                      "merchelloOrders_fraudRiskTooltipWithSource",
                      "Fraud risk score: %0%/100 (%1%)",
                      order.maxRiskScore,
                      order.maxRiskScoreSource,
                    )
                  : localizeTerm(
                      this,
                      "merchelloOrders_fraudRiskTooltip",
                      "Fraud risk score: %0%/100",
                      order.maxRiskScore,
                    )}
              >
                ${order.riskLevel === "high"
                  ? localizeTerm(this, "merchelloOrders_highRisk", "High Risk")
                  : localizeTerm(this, "merchelloOrders_mediumRisk", "Medium Risk")} (${order.maxRiskScore})
              </span>`
            : nothing}
          ${this._renderSourceBadge(order)}
          <merchello-editing-presence
            entity-key=${"invoice:" + order.id}
          ></merchello-editing-presence>
          <merchello-actions-dropdown
            category="invoice"
            .invoiceId=${order.id}
            @action-completed=${this._handleActionCompleted}
          ></merchello-actions-dropdown>
        </div>

        <!-- Inner layout with tabs -->
        <umb-body-layout header-fit-height header-no-padding>
          <!-- Tabs in header slot -->
          <uui-tab-group slot="header">
            <uui-tab
              label=${tabDetailsLabel}
              href=${this._getTabHref("details") ?? nothing}
              ?active=${activeTab === "details"}
            >
              ${tabDetailsLabel}
            </uui-tab>
            <uui-tab
              label=${tabShipmentsLabel}
              href=${this._getTabHref("shipments") ?? nothing}
              ?active=${activeTab === "shipments"}
            >
              ${totalShipmentCount > 0
                ? localizeTerm(this, "merchelloOrders_tabShipmentsCount", "Shipments (%0%)", totalShipmentCount)
                : tabShipmentsLabel}
            </uui-tab>
            <uui-tab
              label=${tabPaymentsLabel}
              href=${this._getTabHref("payments") ?? nothing}
              ?active=${activeTab === "payments"}
            >
              ${tabPaymentsLabel}
            </uui-tab>
          </uui-tab-group>

          <!-- Hidden router slot for URL tracking -->
          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}
          ></umb-router-slot>

          <!-- Tab Content -->
          <div class="tab-content">
        ${activeTab === "shipments"
          ? html`<merchello-shipments-view .refreshTrigger=${this._refreshTrigger}></merchello-shipments-view>`
          : activeTab === "payments"
          ? html`
              <div class="payments-content">
                <merchello-payment-link-panel
                  invoiceId=${order.id}
                  currencyCode=${order.currencyCode}
                  currencySymbol=${order.currencySymbol}
                  .balanceDue=${order.balanceDue}
                  .isCancelled=${order.isCancelled}
                  .isChargedBack=${order.paymentStatus === InvoicePaymentStatus.ChargedBack}
                  .isRefunded=${order.paymentStatus === InvoicePaymentStatus.Refunded}
                  .refreshTrigger=${this._refreshTrigger}
                  @payment-hold-changed=${this._handlePaymentChange}
                ></merchello-payment-link-panel>
                <merchello-payment-panel
                  invoiceId=${order.id}
                  .refreshTrigger=${this._refreshTrigger}
                  .dialogs=${this.#paymentDialog}
                  @payment-recorded=${this._handlePaymentChange}
                  @refund-processed=${this._handlePaymentChange}
                ></merchello-payment-panel>
              </div>
            `
          : html`
        <merchello-subscription-set-up-panel
          invoiceId=${order.id}
          ?canSetUp=${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)}
          .refreshTrigger=${this._refreshTrigger}
          @subscription-set-up=${() => void this._reloadOrderAndPanels(order.id)}
        ></merchello-subscription-set-up-panel>

        <!-- Top Status Banners -->
        ${order.isCancelled ? html`
          <div class="status-banner status-banner--danger" role="status">
            <uui-icon name="icon-wrong"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloOrders_invoiceCancelledHeadline", "Invoice Cancelled")}</strong>
              <p>
                ${cancelledSummary}.
                ${order.cancellationReason
                  ? ` ${localizeTerm(this, "merchelloOrders_reasonPrefix", "Reason: %0%", order.cancellationReason)}`
                  : ""}
              </p>
            </div>
          </div>
        ` : nothing}

        ${order.paymentStatus === InvoicePaymentStatus.ChargedBack ? html`
          <div class="status-banner status-banner--danger" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <div class="status-banner-body">
              <strong>${localizeTerm(this, "merchelloOrders_chargedBackBannerHeadline", "Payment Charged Back")}</strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloOrders_chargedBackBannerDescription",
                  "%0% was reversed due to a lost payment dispute. Further payment collection, payment links, and returns are disabled on this order.",
                  formatCurrency(order.totalChargedBack ?? 0, order.currencyCode, order.currencySymbol),
                )}
                ${this._getTabHref("payments")
                  ? html`<a class="status-banner-link" href=${this._getTabHref("payments")!}>
                      ${localizeTerm(this, "merchelloOrders_viewPaymentsTab", "View payments")}
                    </a>`
                  : nothing}
              </p>
            </div>
          </div>
        ` : order.hasActiveDispute ? html`
          <div class="status-banner status-banner--danger" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <div class="status-banner-body">
              <strong>${localizeTerm(this, "merchelloOrders_activeDisputeBannerHeadline", "Active Payment Dispute")}</strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloOrders_activeDisputeBannerDescription",
                  "A payment dispute is currently open on this order. Unshipped items have been placed on hold pending review.",
                )}
                ${this._getTabHref("payments")
                  ? html`<a class="status-banner-link" href=${this._getTabHref("payments")!}>
                      ${localizeTerm(this, "merchelloOrders_viewPaymentsTab", "View payments")}
                    </a>`
                  : nothing}
              </p>
            </div>
          </div>
        ` : nothing}

        ${order.testModePaymentReferences?.length ? html`
          <div class="status-banner status-banner--danger" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <div class="status-banner-body">
              <strong>${localizeTerm(this, "merchelloOrders_testModePaymentBannerHeadline", "Payment Taken in Test Mode")}</strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloOrders_testModePaymentBannerDescription",
                  "The payment provider was in test mode for %0%. Check that you received real money before you ship.",
                  order.testModePaymentReferences.join(", "),
                )}
                ${this._getTabHref("payments")
                  ? html`<a class="status-banner-link" href=${this._getTabHref("payments")!}>
                      ${localizeTerm(this, "merchelloOrders_viewPaymentsTab", "View payments")}
                    </a>`
                  : nothing}
              </p>
            </div>
          </div>
        ` : nothing}

        ${order.isOverdue && order.dueDate ? html`
          <div class="status-banner status-banner--danger" role="status">
            <uui-icon name="icon-alert"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloOrders_invoiceOverdueHeadline", "Invoice Overdue")}</strong>
              <p>
                ${localizeTerm(this, "merchelloOrders_paymentWasDueOn", "Payment was due on %0%", formatCalendarDay(order.dueDate))}${order.daysUntilDue != null
                  ? ` (${Math.abs(order.daysUntilDue) === 1
                      ? localizeTerm(this, "merchelloOrders_dayOverdueSingular", "%0% day overdue", Math.abs(order.daysUntilDue))
                      : localizeTerm(this, "merchelloOrders_daysOverduePlural", "%0% days overdue", Math.abs(order.daysUntilDue))})`
                  : ""}.
                ${localizeTerm(
                  this,
                  "merchelloOrders_outstandingBalanceAmount",
                  "Outstanding balance: %0%.",
                  formatCurrency(order.balanceDue, order.currencyCode, order.currencySymbol),
                )}
              </p>
            </div>
          </div>
        ` : order.dueDate && order.balanceStatusCssClass === "underpaid" ? html`
          <div class="status-banner status-banner--info" role="status">
            <uui-icon name="icon-calendar"></uui-icon>
            <div>
              <strong>
                ${localizeTerm(this, "merchelloOrders_paymentDueHeadline", "Payment Due %0%", formatCalendarDay(order.dueDate))}
              </strong>
              <p>
                ${order.daysUntilDue === 0
                  ? localizeTerm(this, "merchelloOrders_paymentDueToday", "Payment is due today.")
                  : order.daysUntilDue != null && order.daysUntilDue > 0
                    ? order.daysUntilDue === 1
                      ? localizeTerm(this, "merchelloOrders_dueInDaySingular", "Due in %0% day.", order.daysUntilDue)
                      : localizeTerm(this, "merchelloOrders_dueInDaysPlural", "Due in %0% days.", order.daysUntilDue)
                    : ""}
                ${localizeTerm(
                  this,
                  "merchelloOrders_balanceDueSentence",
                  "Balance due: %0%.",
                  formatCurrency(order.balanceDue, order.currencyCode, order.currencySymbol),
                )}
              </p>
            </div>
          </div>
        ` : nothing}

        ${this.#permissions.has(MERCHELLO_PERMISSIONS.giftCardsManage)
          ? html`
              <merchello-waiting-gift-cards-panel
                invoiceId=${order.id}
                .refreshTrigger=${this._refreshTrigger}
                @gift-card-issued=${this._handleActionCompleted}
              ></merchello-waiting-gift-cards-panel>
            `
          : nothing}

        <!-- Main Content -->
        <div class="order-content">
          <!-- Left Column -->
          <div class="main-column">
            <!-- Fulfillment Cards -->
            ${order.orders.map((fo) => this._renderFulfillmentCard(fo))}

            <!-- Payment Summary -->
            <div class="card payment-card">
              <div class="card-header payment-card-header">
                <div class="payment-card-title">
                  <span class="badge ${order.paymentStatusCssClass}">
                    ${localizeStatusLabel(this, order.paymentStatusDisplay, order.paymentStatusCssClass)}
                  </span>
                  <h3>${localizeTerm(this, "merchelloOrders_paymentSummary", "Payment Summary")}</h3>
                </div>
                <div class="payment-card-actions">
                  ${order.canRecordPayment &&
                    this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                    ? html`
                        <uui-button
                          look="primary"
                          color="positive"
                          compact
                          label=${recordPaymentLabel}
                          ?disabled=${this.#paymentDialog.isOpen}
                          @click=${this._openQuickManualPaymentModal}
                        >
                          ${recordPaymentLabel}
                        </uui-button>
                      `
                    : nothing}
                  ${this._getTabHref("payments")
                    ? html`
                        <uui-button
                          look="secondary"
                          compact
                          label=${order.creditDue > 0 ? issueRefundLabel : managePaymentsLabel}
                          href=${this._getTabHref("payments")!}
                        >
                          ${order.creditDue > 0 ? issueRefundLabel : tabPaymentsLabel}
                        </uui-button>
                      `
                    : nothing}
                </div>
              </div>
              <div class="payment-summary">
                ${order.storeCurrencyCode && order.currencyCode !== order.storeCurrencyCode ? html`
                  <div class="fx-rate-banner">
                    <uui-icon name="icon-globe"></uui-icon>
                    <div class="fx-rate-details">
                      <strong>
                        ${localizeTerm(
                          this,
                          "merchelloOrders_multiCurrencyBannerTitle",
                          "Multi-currency order (%0% → %1%)",
                          order.currencyCode,
                          order.storeCurrencyCode,
                        )}
                      </strong>
                      ${order.pricingExchangeRate != null
                        ? html`<span class="fx-rate-meta">
                            ${localizeTerm(
                              this,
                              "merchelloOrders_lockedRateMeta",
                              "Locked rate: 1 %0% = %1% %2%",
                              order.currencyCode,
                              formatNumber(order.pricingExchangeRate, 4),
                              order.storeCurrencyCode,
                            )}
                            ${order.pricingExchangeRateSource ? ` (${order.pricingExchangeRateSource})` : ""}
                            ${order.pricingExchangeRateTimestampUtc ? ` · ${formatDateTime(order.pricingExchangeRateTimestampUtc)}` : ""}
                          </span>`
                        : nothing}
                    </div>
                  </div>
                ` : nothing}
                <div class="summary-row">
                  <span>${localizeTerm(this, "merchelloCommon_subtotal", "Subtotal")}</span>
                  <span>${formatItemCount(order.itemCount)}</span>
                  <span>
                    ${formatCurrency(order.subTotal, order.currencyCode, order.currencySymbol)}
                    ${order.subTotalInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode
                      ? html`<small class="store-equiv-inline">(${formatCurrency(order.subTotalInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                      : nothing}
                  </span>
                </div>
                ${order.discountTotal > 0 ? html`
                  <div class="summary-row discount">
                    <span>${localizeTerm(this, "merchello_discounts", "Discounts")}</span>
                    <span></span>
                    <span>
                      -${formatCurrency(order.discountTotal, order.currencyCode, order.currencySymbol)}
                      ${order.discountTotalInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode
                        ? html`<small class="store-equiv-inline">(-${formatCurrency(order.discountTotalInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                        : nothing}
                    </span>
                  </div>
                  ${order.discounts?.map(d => html`
                    <div class="summary-row discount-detail">
                      <span>${d.name || localizeTerm(this, "merchelloCommon_discount", "Discount")} (-${formatCurrency(d.amount, order.currencyCode, order.currencySymbol)})</span>
                      <span></span>
                      <span></span>
                    </div>
                  `)}
                ` : nothing}
                <div class="summary-row">
                  <span>
                    ${order.orders.length > 0 && order.orders.every((o) => o.isLocalPickup)
                      ? localizeTerm(this, "merchelloOrders_localPickupBadge", "Local Pickup")
                      : localizeTerm(this, "merchelloCommon_shipping", "Shipping")}
                  </span>
                  <span>${shippingMethodLabel}</span>
                  <span class="${order.shippingCost === 0 ? "free-shipping" : ""}">
                    ${order.shippingCost === 0
                      ? localizeTerm(this, "merchelloOrders_free", "FREE")
                      : formatCurrency(order.shippingCost, order.currencyCode, order.currencySymbol)}
                    ${order.shippingCost > 0 && order.shippingCostInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode
                      ? html`<small class="store-equiv-inline">(${formatCurrency(order.shippingCostInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                      : nothing}
                  </span>
                </div>
                ${(order.paymentFee ?? 0) > 0 ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloOrders_paymentFee", "Payment Fee")}</span>
                    <span></span>
                    <span>
                      ${formatCurrency(order.paymentFee!, order.currencyCode, order.currencySymbol)}
                      ${order.paymentFeeInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode
                        ? html`<small class="store-equiv-inline">(${formatCurrency(order.paymentFeeInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                        : nothing}
                    </span>
                  </div>
                ` : nothing}
                ${order.tax > 0 ? html`
                  <div class="summary-row">
                    <span>${order.pricesIncludeTax
                      ? localizeTerm(this, "merchelloOrders_taxIncluded", "Tax (included)")
                      : localizeTerm(this, "merchelloCommon_tax", "Tax")}</span>
                    <span></span>
                    <span>
                      ${formatCurrency(order.tax, order.currencyCode, order.currencySymbol)}
                      ${order.taxInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode
                        ? html`<small class="store-equiv-inline">(${formatCurrency(order.taxInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                        : nothing}
                    </span>
                  </div>
                ` : nothing}
                ${order.adjustmentsAfterTax ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloOrders_adjustments", "Adjustments")}</span>
                    <span></span>
                    <span>
                      ${formatCurrency(order.adjustmentsAfterTax, order.currencyCode, order.currencySymbol)}
                      ${order.adjustmentsAfterTaxInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode
                        ? html`<small class="store-equiv-inline">(${formatCurrency(order.adjustmentsAfterTaxInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                        : nothing}
                    </span>
                  </div>
                ` : nothing}
                <div class="summary-row total">
                  <span>${localizeTerm(this, "merchelloCommon_total", "Total")}</span>
                  <span></span>
                  <span>${formatCurrency(order.total, order.currencyCode, order.currencySymbol)}</span>
                </div>
                ${order.totalInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloOrders_totalStore", "Total (Store)")}</span>
                    <span></span>
                    <span>${formatCurrency(order.totalInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)}</span>
                  </div>
                ` : nothing}
                <div class="summary-row ${order.balanceStatusCssClass}">
                  <span>${localizeTerm(this, "merchelloOrders_paidNet", "Paid (Net)")}</span>
                  <span></span>
                  <span>${formatCurrency(order.amountPaid, order.currencyCode, order.currencySymbol)}</span>
                </div>
                ${(order.totalRefunded ?? 0) > 0 ? html`
                  <div class="summary-row refunded-row">
                    <span>${localizeTerm(this, "merchelloStatus_refunded", "Refunded")}</span>
                    <span></span>
                    <span>-${formatCurrency(order.totalRefunded!, order.currencyCode, order.currencySymbol)}</span>
                  </div>
                ` : nothing}
                ${(order.totalChargedBack ?? 0) > 0 ? html`
                  <div class="summary-row charged-back-row">
                    <span>${localizeTerm(this, "merchelloOrders_totalChargedBack", "Total Charged Back")}</span>
                    <span></span>
                    <span>
                      -${formatCurrency(order.totalChargedBack!, order.currencyCode, order.currencySymbol)}
                      ${order.totalChargedBackInStoreCurrency != null && order.storeCurrencyCode && order.storeCurrencyCode !== order.currencyCode
                        ? html`<small class="store-equiv-inline">(-${formatCurrency(order.totalChargedBackInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)})</small>`
                        : nothing}
                    </span>
                  </div>
                ` : nothing}
                ${order.amountPaidInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloOrders_paidStore", "Paid (Store)")}</span>
                    <span></span>
                    <span>${formatCurrency(order.amountPaidInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)}</span>
                  </div>
                ` : nothing}
                ${order.creditDue > 0 ? html`
                  <div class="summary-row balance ${order.balanceStatusCssClass}">
                    <span>${localizedBalanceLabel}</span>
                    <span></span>
                    <span>${formatCurrency(order.creditDue, order.currencyCode, order.currencySymbol)}</span>
                  </div>
                ` : order.balanceStatusLabel ? html`
                  <div class="summary-row balance ${order.balanceStatusCssClass}">
                    <span>${localizedBalanceLabel}</span>
                    <span></span>
                    <span>${formatCurrency(Math.abs(order.balanceDue), order.currencyCode, order.currencySymbol)}</span>
                  </div>
                ` : nothing}
                ${order.creditDue > 0 && order.creditDueInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloOrders_balanceStatusStore", "%0% (Store)", localizedBalanceLabel)}</span>
                    <span></span>
                    <span>${formatCurrency(order.creditDueInStoreCurrency ?? 0, order.storeCurrencyCode, order.storeCurrencySymbol)}</span>
                  </div>
                ` : order.balanceDueInStoreCurrency != null && order.storeCurrencyCode !== order.currencyCode && order.balanceStatusLabel ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloOrders_balanceStatusStore", "%0% (Store)", localizedBalanceLabel)}</span>
                    <span></span>
                    <span>${formatCurrency(Math.abs(order.balanceDueInStoreCurrency ?? 0), order.storeCurrencyCode, order.storeCurrencySymbol)}</span>
                  </div>
                ` : nothing}
              </div>
            </div>

            <!-- Returns (RMA) -->
            <div class="card returns-card">
              <div class="card-header-with-action">
                <h3>${localizeTerm(this, "merchelloReturns_orderReturnsHeadline", "Returns (RMA)")}</h3>
                ${!order.isCancelled &&
                  order.paymentStatus !== InvoicePaymentStatus.ChargedBack &&
                  this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${localizeTerm(this, "merchelloReturns_createReturnItemRefundButton", "Create Return / Item Refund")}
                        @click=${() => void this._openCreateReturnModal()}
                      >
                        <uui-icon name="icon-undo"></uui-icon>
                        ${localizeTerm(this, "merchelloReturns_createReturnItemRefundButton", "Create Return / Item Refund")}
                      </uui-button>
                    `
                  : nothing}
              </div>
              ${this._isLoadingReturns
                ? html`<div class="muted">${localizeTerm(this, "merchelloCommon_loading", "Loading...")}</div>`
                : this._returnsError
                  ? html`
                      <div class="inline-error-row" role="alert">
                        <uui-icon name="icon-alert"></uui-icon>
                        <span>${this._returnsError}</span>
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                          @click=${() => void this._loadReturns(order.id)}
                        >
                          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                        </uui-button>
                      </div>
                    `
                  : this._returns.length === 0
                  ? html`
                      <div class="muted">
                        ${order.paymentStatus === InvoicePaymentStatus.ChargedBack
                          ? localizeTerm(
                              this,
                              "merchelloOrders_returnsUnavailableChargedBack",
                              "Returns cannot be created for orders with a lost chargeback.",
                            )
                          : localizeTerm(this, "merchelloReturns_noOrderReturns", "No returns recorded for this order.")}
                      </div>
                    `
                  : html`
                      <div class="returns-list">
                        ${this._returns.map(
                          (ret) => html`
                            <div class="return-row">
                              <div class="return-row-main">
                                <a class="return-rma-link" href=${getReturnDetailHref(ret.id)}>${ret.rmaNumber}</a>
                                <span class="badge ${ret.statusCssClass}">${localizeStatusLabel(this, ret.statusLabel)}</span>
                                <span class="muted">${this._localizeReturnType(ret.returnType, ret.returnTypeLabel)}</span>
                              </div>
                              <div class="return-row-meta">
                                <span>${formatItemCount(ret.itemCount)}</span>
                                <strong>${ret.formattedRefundAmount}</strong>
                              </div>
                            </div>
                          `,
                        )}
                      </div>
                    `}
            </div>

            <!-- Timeline -->
            <div class="card timeline-card">
              <div class="timeline-header">
                <h3>${localizeTerm(this, "merchelloOrders_timeline", "Timeline")}</h3>
                <div class="timeline-header-controls">
                  <div
                    class="timeline-filters"
                    role="group"
                    aria-label=${localizeTerm(this, "merchelloOrders_filterTimelineNotes", "Filter timeline notes")}
                  >
                    <uui-button
                      compact
                      look=${this._timelineFilter === "all" ? "primary" : "secondary"}
                      label=${localizeTerm(this, "merchelloOrders_showAllNotes", "Show all notes")}
                      @click=${() => {
                        this._timelineFilter = "all";
                      }}
                    >
                      ${localizeTerm(
                        this,
                        "merchelloOrders_allNotesCount",
                        "All (%0%)",
                        order.notes.length + (order.emailDeliveries?.length ?? 0),
                      )}
                    </uui-button>
                    <uui-button
                      compact
                      look=${this._timelineFilter === "staff" ? "primary" : "secondary"}
                      label=${localizeTerm(this, "merchelloOrders_showStaffNotesOnly", "Show staff notes only")}
                      @click=${() => {
                        this._timelineFilter = "staff";
                      }}
                    >
                      ${localizeTerm(this, "merchelloOrders_staff", "Staff")}
                    </uui-button>
                    <uui-button
                      compact
                      look=${this._timelineFilter === "customer" ? "primary" : "secondary"}
                      label=${localizeTerm(this, "merchelloOrders_showCustomerVisibleNotes", "Show customer visible notes")}
                      @click=${() => {
                        this._timelineFilter = "customer";
                      }}
                    >
                      ${localizeTerm(this, "merchelloOrders_customer", "Customer")}
                    </uui-button>
                    <uui-button
                      compact
                      look=${this._timelineFilter === "emails" ? "primary" : "secondary"}
                      label=${localizeTerm(this, "merchelloOrders_showEmailsOnly", "Show email deliveries")}
                      @click=${() => {
                        this._timelineFilter = "emails";
                      }}
                    >
                      ${localizeTerm(
                        this,
                        "merchelloOrders_emailsCount",
                        "Emails (%0%)",
                        order.emailDeliveries?.length ?? 0,
                      )}
                    </uui-button>
                  </div>
                  ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsRead)
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          href=${getAuditTrailHref({ searchTerm: order.invoiceNumber, entityType: "Invoice" })}
                          label=${localizeTerm(this, "merchelloOrders_viewAuditTrail", "View Audit Trail")}
                        >
                          <uui-icon name="icon-activity"></uui-icon>
                          ${localizeTerm(this, "merchelloOrders_viewAuditTrail", "View Audit Trail")}
                        </uui-button>
                      `
                    : nothing}
                  ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                    ? html`
                        <uui-button
                          class="resend-email-trigger"
                          compact
                          look=${this._showResendEmailPanel ? "primary" : "secondary"}
                          label=${localizeTerm(this, "merchelloOrders_resendEmail", "Resend Email")}
                          @click=${this._openResendEmailPanel}
                        >
                          <uui-icon name="icon-mailbox"></uui-icon>
                          ${localizeTerm(this, "merchelloOrders_resendEmail", "Resend Email")}
                        </uui-button>
                      `
                    : nothing}
                </div>
              </div>
              ${this._showResendEmailPanel && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                ? (() => {
                    const resendShipments = this._getResendableShipments();
                    return html`
                      <div class="resend-email-panel">
                        <div class="resend-email-row">
                          <uui-select
                            label=${localizeTerm(this, "merchelloOrders_resendEmailTypeLabel", "Email type")}
                            .options=${[
                              {
                                name: localizeTerm(this, "merchelloOrders_emailTypeOrderConfirmation", "Order Confirmation"),
                                value: "orderConfirmation",
                                selected: this._resendEmailType === "orderConfirmation",
                              },
                              {
                                name: localizeTerm(this, "merchelloOrders_emailTypeInvoice", "Invoice / Payment Receipt"),
                                value: "invoice",
                                selected: this._resendEmailType === "invoice",
                              },
                              ...(resendShipments.length > 0
                                ? [
                                    {
                                      name: localizeTerm(this, "merchelloOrders_emailTypeShippingConfirmation", "Shipping Confirmation"),
                                      value: "shippingConfirmation",
                                      selected: this._resendEmailType === "shippingConfirmation",
                                    },
                                  ]
                                : []),
                            ]}
                            @change=${(e: Event) => {
                              this._resendEmailType = (e.target as HTMLSelectElement).value as ResendOrderEmailType;
                            }}
                          ></uui-select>
                          ${this._resendEmailType === "shippingConfirmation" && resendShipments.length > 1
                            ? html`
                                <uui-select
                                  label=${localizeTerm(this, "merchelloOrders_selectShipmentLabel", "Shipment")}
                                  .options=${resendShipments.map((s) => ({
                                    name: s.label,
                                    value: s.id,
                                    selected: this._resendShipmentId === s.id,
                                  }))}
                                  @change=${(e: Event) => {
                                    this._resendShipmentId = (e.target as HTMLSelectElement).value;
                                  }}
                                ></uui-select>
                              `
                            : nothing}
                          <uui-input
                            type="email"
                            label=${localizeTerm(this, "merchelloOrders_recipientOverrideLabel", "Recipient email (optional)")}
                            placeholder=${order.billingAddress?.email ||
                            localizeTerm(this, "merchelloOrders_recipientOverridePlaceholder", "Optional override email...")}
                            .value=${this._resendRecipientEmail}
                            @input=${(e: Event) => (this._resendRecipientEmail = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                          <div class="resend-email-actions">
                            <uui-button
                              compact
                              look="secondary"
                              label=${cancelLabel}
                              ?disabled=${this._isResendingEmail}
                              @click=${() => (this._showResendEmailPanel = false)}
                            >
                              ${cancelLabel}
                            </uui-button>
                            <uui-button
                              compact
                              look="primary"
                              color="positive"
                              label=${localizeTerm(this, "merchelloOrders_sendNow", "Send")}
                              ?disabled=${this._isResendingEmail}
                              @click=${() => void this._handleResendEmail()}
                            >
                              ${this._isResendingEmail
                                ? localizeTerm(this, "merchelloOrders_sending", "Sending...")
                                : localizeTerm(this, "merchelloOrders_sendNow", "Send")}
                            </uui-button>
                          </div>
                        </div>
                      </div>
                    `;
                  })()
                : nothing}
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                ? html`
                    <div class="timeline-comment-box">
                      <div class="timeline-avatar" aria-hidden="true">
                        <span class="timeline-avatar-initials">${this._getCurrentUserInitials()}</span>
                      </div>
                      <div class="timeline-input-wrapper">
                        <uui-textarea
                          label=${localizeTerm(this, "merchelloOrders_commentLabel", "Comment")}
                          placeholder=${localizeTerm(
                            this,
                            "merchelloOrders_commentPlaceholder",
                            "Leave a comment... (Ctrl+Enter to post)",
                          )}
                          .value=${this._newNoteText}
                          @input=${(e: Event) => {
                            this._newNoteText = (e.target as HTMLTextAreaElement).value;
                            this._noteError = null;
                          }}
                          @keydown=${(e: KeyboardEvent) => {
                            if ((e.ctrlKey || e.metaKey) && e.key === "Enter" && this._newNoteText.trim() && !this._isPostingNote) {
                              e.preventDefault();
                              void this._handlePostNote();
                            }
                          }}
                        ></uui-textarea>
                        <div class="timeline-toolbar">
                          <uui-button
                            look="primary"
                            color=${this._isVisibleToCustomer ? "warning" : "positive"}
                            label=${this._isVisibleToCustomer ? postToCustomerLabel : postLabel}
                            ?disabled=${!this._newNoteText.trim() || this._isPostingNote}
                            @click=${this._handlePostNote}
                          >
                            ${this._isPostingNote
                              ? localizeTerm(this, "merchelloOrders_posting", "Posting...")
                              : this._isVisibleToCustomer
                                ? postToCustomerLabel
                                : postLabel}
                          </uui-button>
                        </div>
                        ${this._noteError ? html`<div class="note-error" role="alert">${this._noteError}</div>` : nothing}
                      </div>
                    </div>
                    <div class="timeline-visibility-note ${this._isVisibleToCustomer ? "is-customer-visible" : ""}">
                      <uui-checkbox
                        label=${visibleToCustomerLabel}
                        ?checked=${this._isVisibleToCustomer}
                        @change=${(e: CustomEvent) => (this._isVisibleToCustomer = (e.target as HTMLInputElement).checked)}
                      >
                        ${visibleToCustomerLabel}
                      </uui-checkbox>
                      <span class="visibility-hint">
                        ${this._isVisibleToCustomer
                          ? localizeTerm(
                              this,
                              "merchelloOrders_visibleToCustomerWarning",
                              "Warning: Customers will see this comment.",
                            )
                          : localizeTerm(
                              this,
                              "merchelloOrders_visibleToStaffOnly",
                              "Only staff can see this new comment.",
                            )}
                      </span>
                    </div>
                  `
                : nothing}
              <div class="timeline-events-container">
                ${(() => {
                  const emailDeliveries = order.emailDeliveries ?? [];
                  const noteEntries =
                    this._timelineFilter === "emails"
                      ? []
                      : (this._timelineFilter === "all"
                          ? order.notes
                          : this._timelineFilter === "customer"
                            ? order.notes.filter((n) => n.isVisibleToCustomer)
                            : order.notes.filter((n) => !n.isVisibleToCustomer)
                        ).map((note) => ({ kind: "note" as const, date: note.date, note }));

                  const emailEntries =
                    this._timelineFilter === "all" || this._timelineFilter === "emails"
                      ? emailDeliveries.map((delivery) => ({
                          kind: "email" as const,
                          date: delivery.dateSent ?? delivery.dateCreated,
                          delivery,
                        }))
                      : [];

                  const combined = [...noteEntries, ...emailEntries];

                  if (combined.length === 0) {
                    return html`<div class="no-notes">
                      ${order.notes.length === 0 && emailDeliveries.length === 0
                        ? localizeTerm(this, "merchelloOrders_noTimelineEvents", "No timeline events yet")
                        : localizeTerm(this, "merchelloOrders_noMatchingTimelineNotes", "No matching timeline notes")}
                    </div>`;
                  }

                  return Array.from(this._groupTimelineEntriesByDate(combined).entries()).map(
                    ([dateGroup, entries]) => html`
                      <div class="timeline-date-group">
                        <div class="timeline-date-header">${dateGroup}</div>
                        <div class="timeline-events">
                          ${entries.map((entry) =>
                            entry.kind === "note"
                              ? html`
                                  <div class="timeline-event ${entry.note.isVisibleToCustomer ? "customer-visible" : ""}">
                                    <div class="timeline-event-dot"></div>
                                    <div class="timeline-event-content">
                                      ${entry.note.isVisibleToCustomer
                                        ? html`<span class="customer-badge">${localizeTerm(this, "merchelloOrders_customerVisibleBadge", "Customer visible")}</span>`
                                        : nothing}
                                      <div class="event-text markdown-content">${this._renderMarkdown(entry.note.text)}</div>
                                      ${entry.note.author
                                        ? html`<span class="event-author">${localizeTerm(this, "merchelloOrders_byAuthor", "by %0%", entry.note.author)}</span>`
                                        : nothing}
                                    </div>
                                    <div class="timeline-event-time" title=${formatDateTime(entry.note.date)}>${this._formatTimeOnly(entry.note.date)}</div>
                                  </div>
                                `
                              : html`
                                  <div class="timeline-event timeline-event--email">
                                    <div class="timeline-event-dot timeline-event-dot--email"></div>
                                    <div class="timeline-event-content">
                                      <div class="email-delivery-header">
                                        <uui-icon name="icon-mailbox"></uui-icon>
                                        <strong class="email-delivery-subject">${entry.delivery.subject || entry.delivery.topic}</strong>
                                        <span class="badge ${entry.delivery.statusCssClass}">${localizeStatusLabel(this, entry.delivery.statusLabel || entry.delivery.status, entry.delivery.statusCssClass)}</span>
                                      </div>
                                      <div class="email-delivery-meta">
                                        <span>${localizeTerm(this, "merchelloOrders_emailTo", "To: %0%", entry.delivery.recipients)}</span>
                                        <span class="email-delivery-topic">${entry.delivery.topic}</span>
                                        ${entry.delivery.attemptNumber > 1
                                          ? html`<span>${localizeTerm(this, "merchelloOrders_emailAttemptCount", "Attempt %0%", entry.delivery.attemptNumber)}</span>`
                                          : nothing}
                                      </div>
                                      ${entry.delivery.errorMessage
                                        ? html`<div class="email-delivery-error">${entry.delivery.errorMessage}</div>`
                                        : nothing}
                                    </div>
                                    <div class="timeline-event-time" title=${formatDateTime(entry.date)}>${this._formatTimeOnly(entry.date)}</div>
                                  </div>
                                `,
                          )}
                        </div>
                      </div>
                    `,
                  );
                })()}
              </div>
            </div>
          </div>

          <!-- Right Column (Sidebar) -->
          <div class="sidebar">
            <!-- Customer Notes & Gift -->
            ${order.isGift || order.customerNote || order.deliveryInstructions || order.giftMessage
              ? html`
                  <div class="card sidebar-card customer-notes-card">
                    <h3>${localizeTerm(this, "merchelloOrders_customerNotesAndGift", "Order Notes & Gift")}</h3>
                    ${order.isGift
                      ? html`
                          <div class="gift-callout">
                            <uui-icon name="icon-gift"></uui-icon>
                            <div>
                              <strong>${localizeTerm(this, "merchelloOrders_giftOrderHeading", "Gift Order")}</strong>
                              <span class="gift-callout-hint">
                                ${localizeTerm(
                                  this,
                                  "merchelloOrders_giftPackingSlipHint",
                                  "Prices are automatically hidden on packing slips.",
                                )}
                              </span>
                            </div>
                          </div>
                        `
                      : nothing}
                    ${order.giftMessage
                      ? html`
                          <div class="checkout-note-block">
                            <span class="checkout-note-label">${localizeTerm(this, "merchelloOrders_giftMessageLabel", "Gift Message")}</span>
                            <p class="checkout-note-text">${order.giftMessage}</p>
                          </div>
                        `
                      : nothing}
                    ${order.deliveryInstructions
                      ? html`
                          <div class="checkout-note-block">
                            <span class="checkout-note-label">${localizeTerm(this, "merchelloOrders_deliveryInstructionsLabel", "Delivery Instructions")}</span>
                            <p class="checkout-note-text">${order.deliveryInstructions}</p>
                          </div>
                        `
                      : nothing}
                    ${order.customerNote
                      ? html`
                          <div class="checkout-note-block">
                            <span class="checkout-note-label">${localizeTerm(this, "merchelloOrders_customerNoteLabel", "Customer Note")}</span>
                            <p class="checkout-note-text">${order.customerNote}</p>
                          </div>
                        `
                      : nothing}
                  </div>
                `
              : nothing}

            <!-- Pickup Locations (when local pickup orders exist) -->
            ${order.orders.some((o) => o.isLocalPickup)
              ? html`
                  <div class="card sidebar-card pickup-location-card">
                    <h3>${localizeTerm(this, "merchelloOrders_pickupLocationHeading", "Pickup Location")}</h3>
                    ${order.orders
                      .filter((o) => o.isLocalPickup)
                      .map(
                        (pickupOrder) => html`
                          <div class="pickup-sidebar-entry">
                            ${pickupOrder.warehouseName
                              ? html`<div class="pickup-sidebar-name">
                                  <uui-icon name="icon-store"></uui-icon>
                                  <strong>${pickupOrder.warehouseName}</strong>
                                </div>`
                              : nothing}
                            ${pickupOrder.pickupAddressSummary
                              ? html`<p class="pickup-sidebar-address">${pickupOrder.pickupAddressSummary}</p>`
                              : nothing}
                            ${pickupOrder.pickupInstructions
                              ? html`<p class="pickup-sidebar-instructions">${pickupOrder.pickupInstructions}</p>`
                              : nothing}
                          </div>
                        `,
                      )}
                  </div>
                `
              : nothing}

            <!-- Tags -->
            <div
              class="card sidebar-card"
              @focusin=${() => {
                if (this._tagSuggestions.length === 0) {
                  void this._loadTagSuggestions();
                }
              }}
            >
              <h3>${localizeTerm(this, "merchelloOrders_tagsHeading", "Tags")}</h3>
              <merchello-tag-input
                .tags=${order.tags ?? []}
                .suggestions=${this._tagSuggestions}
                label=${localizeTerm(this, "merchelloOrders_tagsHeading", "Tags")}
                placeholder=${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                  ? localizeTerm(this, "merchelloOrders_addTagPlaceholder", "Add tag...")
                  : localizeTerm(this, "merchelloOrders_noTags", "No tags")}
                ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)}
                ?disabled=${this._isSavingTags}
                @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                  void this._saveOrderTags(e.detail.tags);
                }}
              ></merchello-tag-input>
            </div>

            <!-- Marketing Attribution (UTMs, Click ID, Referrer, Landing Page) -->
            ${this._hasOrderAttribution(order)
              ? html`
                  <div class="card sidebar-card attribution-card">
                    <h3>${localizeTerm(this, "merchelloOrders_attributionHeading", "Marketing Attribution")}</h3>
                    <dl class="attribution-list">
                      ${order.utmSource
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionSource", "Source")}</dt>
                              <dd>${order.utmSource}</dd>
                            </div>
                          `
                        : nothing}
                      ${order.utmMedium
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionMedium", "Medium")}</dt>
                              <dd>${order.utmMedium}</dd>
                            </div>
                          `
                        : nothing}
                      ${order.utmCampaign
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionCampaign", "Campaign")}</dt>
                              <dd>${order.utmCampaign}</dd>
                            </div>
                          `
                        : nothing}
                      ${order.utmTerm
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionTerm", "Term")}</dt>
                              <dd>${order.utmTerm}</dd>
                            </div>
                          `
                        : nothing}
                      ${order.utmContent
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionContent", "Content")}</dt>
                              <dd>${order.utmContent}</dd>
                            </div>
                          `
                        : nothing}
                      ${order.clickId
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionClickId", "Click ID")}</dt>
                              <dd class="attribution-code-row">
                                <code class="attribution-code" title=${order.clickId}>${order.clickId}</code>
                                <uui-button
                                  look="secondary"
                                  compact
                                  label=${localizeTerm(this, "merchelloOrders_attributionCopyClickId", "Copy click ID")}
                                  title=${localizeTerm(this, "merchelloOrders_attributionCopyClickId", "Copy click ID")}
                                  @click=${() =>
                                    this._copyValue(
                                      order.clickId!,
                                      localizeTerm(this, "merchelloOrders_attributionClickId", "Click ID"),
                                    )}
                                >
                                  <uui-icon name="icon-documents"></uui-icon>
                                </uui-button>
                              </dd>
                            </div>
                          `
                        : nothing}
                      ${order.referringSite
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionReferringSite", "Referring Site")}</dt>
                              <dd>
                                ${this._isSafeHttpUrl(order.referringSite)
                                  ? html`
                                      <a
                                        class="attribution-link"
                                        href=${order.referringSite}
                                        target="_blank"
                                        rel="noopener noreferrer"
                                      >
                                        ${order.referringSite}
                                      </a>
                                    `
                                  : html`<span class="attribution-url">${order.referringSite}</span>`}
                              </dd>
                            </div>
                          `
                        : nothing}
                      ${order.landingPage
                        ? html`
                            <div class="attribution-row">
                              <dt>${localizeTerm(this, "merchelloOrders_attributionLandingPage", "Landing Page")}</dt>
                              <dd><code class="attribution-code">${order.landingPage}</code></dd>
                            </div>
                          `
                        : nothing}
                    </dl>
                  </div>
                `
              : nothing}

            <!-- Purchase Order -->
            <div class="card sidebar-card">
              <div class="card-header-with-action">
                <h3>${localizeTerm(this, "merchelloOrders_purchaseOrder", "Purchase Order")}</h3>
                ${!this._isEditingPurchaseOrder && !order.isCancelled && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite) ? html`
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloOrders_editPurchaseOrder", "Edit purchase order")}
                    @click=${this._startEditingPurchaseOrder}
                  >
                    <uui-icon name="icon-edit"></uui-icon>
                  </uui-button>
                ` : nothing}
              </div>
              ${this._isEditingPurchaseOrder ? html`
                <div class="edit-form">
                  <uui-input
                    type="text"
                    label=${localizeTerm(this, "merchelloOrders_purchaseOrder", "Purchase Order")}
                    placeholder=${localizeTerm(this, "merchelloOrders_poPlaceholder", "Enter PO number...")}
                    .value=${this._purchaseOrderValue}
                    @input=${(e: Event) => (this._purchaseOrderValue = (e.target as HTMLInputElement).value)}
                    @keydown=${(e: KeyboardEvent) =>
                      this._handleInlineFormKeydown(e, () => void this._savePurchaseOrder(), () => this._cancelEditingPurchaseOrder())}
                  ></uui-input>
                  <div class="edit-actions">
                    <uui-button look="secondary" label=${cancelLabel} @click=${this._cancelEditingPurchaseOrder} ?disabled=${this._isSavingPurchaseOrder}>${cancelLabel}</uui-button>
                    <uui-button look="primary" color="positive" label=${saveLabel} @click=${this._savePurchaseOrder} ?disabled=${this._isSavingPurchaseOrder}>
                      ${this._isSavingPurchaseOrder ? savingLabel : saveLabel}
                    </uui-button>
                  </div>
                </div>
              ` : html`
                <div class="purchase-order-value">
                  ${order.purchaseOrder
                    ? html`
                        <span>${order.purchaseOrder}</span>
                        <uui-button
                          look="secondary"
                          compact
                          label=${copyPoLabel}
                          title=${copyPoLabel}
                          @click=${() => this._copyValue(order.purchaseOrder!, poNumberLabel)}
                        >
                          <uui-icon name="icon-documents"></uui-icon>
                        </uui-button>
                      `
                    : html`<span class="muted">${localizeTerm(this, "merchelloOrders_noPoNumber", "No PO number")}</span>`
                  }
                </div>
              `}
            </div>

            <!-- Credit Limit Warning -->
            ${order.creditLimitExceeded ? html`
              <div class="credit-limit-warning" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                ${localizeTerm(this, "merchelloOrders_creditLimitExceededAlert", "Customer has exceeded their credit limit")}
              </div>
            ` : nothing}

            <!-- Customer -->
            <div class="card sidebar-card">
              <div class="card-header-with-action">
                <h3>${localizeTerm(this, "merchelloOrders_customer", "Customer")}</h3>
                ${this._hasValidCustomerId() && this.#permissions.has(MERCHELLO_PERMISSIONS.customersRead)
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        href=${getCustomerDetailHref(order.customerId)}
                        label=${localizeTerm(this, "merchelloCustomers_viewProfile", "View profile")}>
                        <uui-icon name="icon-user"></uui-icon>
                        ${localizeTerm(this, "merchelloCustomers_viewProfile", "View profile")}
                      </uui-button>
                    `
                  : nothing}
              </div>
              <div class="customer-info">
                ${this._hasValidCustomerId() && this.#permissions.has(MERCHELLO_PERMISSIONS.customersRead)
                  ? html`<a class="customer-name-link" href=${getCustomerDetailHref(order.customerId)}>${order.billingAddress?.name || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</a>`
                  : html`<span class="customer-name">${order.billingAddress?.name || (this._hasValidCustomerId() ? localizeTerm(this, "merchelloCommon_unknown", "Unknown") : localizeTerm(this, "merchelloOrders_guest", "Guest"))}</span>`
                }
                ${(() => {
                  const orderCountText =
                    order.customerOrderCount === 1
                      ? localizeTerm(this, "merchelloOrders_customerOrdersSingular", "%0% order", order.customerOrderCount)
                      : localizeTerm(this, "merchelloOrders_customerOrdersPlural", "%0% orders", order.customerOrderCount);
                  return order.billingAddress?.email
                    ? html`<button type="button" class="customer-orders-link" @click=${this._openCustomerOrdersModal}>${orderCountText}</button>`
                    : html`<div class="muted">${orderCountText}</div>`;
                })()}
              </div>
              <div class="section">
                <div class="section-header">
                  <span class="section-title">${localizeTerm(this, "merchelloOrders_contactInformation", "Contact information")}</span>
                  ${this._editingSection !== "contact" && !order.isCancelled && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite) ? html`
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloOrders_editContact", "Edit contact")}
                      @click=${() => this._startEditing("contact")}
                    >
                      <uui-icon name="icon-edit"></uui-icon>
                    </uui-button>
                  ` : nothing}
                </div>
                ${this._editingSection === "contact" ? html`
                  <div class="edit-form">
                    ${this._renderInput("email", emailLabel, emailAddressLabel, "email")}
                    <div class="edit-actions">
                      <uui-button look="secondary" label=${cancelLabel} @click=${this._cancelEditing} ?disabled=${this._isSavingAddress}>${cancelLabel}</uui-button>
                      <uui-button look="primary" color="positive" label=${saveLabel} @click=${this._saveEditing} ?disabled=${this._isSavingAddress}>
                        ${this._isSavingAddress ? savingLabel : saveLabel}
                      </uui-button>
                    </div>
                  </div>
                ` : html`
                  ${order.billingAddress?.email
                    ? html`
                        <div class="copyable-row">
                          <a href="mailto:${order.billingAddress.email}">${order.billingAddress.email}</a>
                          <uui-button
                            look="secondary"
                            compact
                            label=${copyEmailLabel}
                            title=${copyEmailLabel}
                            @click=${() => this._copyValue(order.billingAddress!.email!, emailAddressLabel)}
                          >
                            <uui-icon name="icon-documents"></uui-icon>
                          </uui-button>
                        </div>
                      `
                    : html`<span class="muted">${localizeTerm(this, "merchelloOrders_noEmail", "No email")}</span>`}
                `}
              </div>
              ${!(order.orders.length > 0 && order.orders.every((o) => o.isLocalPickup))
                ? html`
              <div class="section">
                <div class="section-header">
                  <span class="section-title">${shippingAddressLabel}</span>
                  <div class="section-header-actions">
                    ${this._editingSection !== "shipping" && order.shippingAddress ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${copyShippingAddressLabel}
                        title=${copyShippingAddressLabel}
                        @click=${() => this._copyValue(this._formatAddress(order.shippingAddress).join("\n"), shippingAddressLabel)}
                      >
                        <uui-icon name="icon-documents"></uui-icon>
                      </uui-button>
                    ` : nothing}
                    ${this._editingSection !== "shipping" && !order.isCancelled && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite) ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${localizeTerm(this, "merchelloOrders_editShippingAddress", "Edit shipping address")}
                        @click=${() => this._startEditing("shipping")}
                      >
                        <uui-icon name="icon-edit"></uui-icon>
                      </uui-button>
                    ` : nothing}
                  </div>
                </div>
                ${this._editingSection === "shipping" ? html`
                  <div class="edit-form">
                    ${this._renderInput("name", nameLabel, nameLabel)}
                    ${this._renderInput("company", companyLabel, companyLabel)}
                    ${this._renderInput("addressOne", addressLine1Label, addressLine1Label)}
                    ${this._renderInput("addressTwo", addressLine2Label, addressLine2Label)}
                    ${this._renderInput("townCity", cityLabel, cityLabel)}
                    ${this._renderRegionField()}
                    ${this._renderInput("postalCode", postcodeLabel, postcodeLabel)}
                    ${this._renderCountrySelect()}
                    ${this._renderInput("phone", phoneLabel, phoneLabel, "tel")}
                    <div class="edit-actions">
                      <uui-button look="secondary" label=${cancelLabel} @click=${this._cancelEditing} ?disabled=${this._isSavingAddress}>${cancelLabel}</uui-button>
                      <uui-button look="primary" color="positive" label=${saveLabel} @click=${this._saveEditing} ?disabled=${this._isSavingAddress}>
                        ${this._isSavingAddress ? savingLabel : saveLabel}
                      </uui-button>
                    </div>
                  </div>
                ` : html`
                  <div class="address">
                    ${this._formatAddress(order.shippingAddress).map((line) => html`<div>${line}</div>`)}
                  </div>
                  ${this._getGoogleMapsUrl(order.shippingAddress)
                    ? html`<a href=${this._getGoogleMapsUrl(order.shippingAddress)} target="_blank" rel="noopener noreferrer" class="view-map">${localizeTerm(this, "merchelloOrders_viewMap", "View map")}</a>`
                    : nothing}
                `}
              </div>
                `
                : nothing}
              <div class="section">
                <div class="section-header">
                  <span class="section-title">${localizeTerm(this, "merchelloOrders_billingAddress", "Billing address")}</span>
                  ${this._editingSection !== "billing" && !order.isCancelled && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite) ? html`
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloOrders_editBillingAddress", "Edit billing address")}
                      @click=${() => this._startEditing("billing")}
                    >
                      <uui-icon name="icon-edit"></uui-icon>
                    </uui-button>
                  ` : nothing}
                </div>
                ${this._editingSection === "billing" ? html`
                  <div class="edit-form">
                    ${this._renderInput("name", nameLabel, nameLabel)}
                    ${this._renderInput("company", companyLabel, companyLabel)}
                    ${this._renderInput("addressOne", addressLine1Label, addressLine1Label)}
                    ${this._renderInput("addressTwo", addressLine2Label, addressLine2Label)}
                    ${this._renderInput("townCity", cityLabel, cityLabel)}
                    ${this._renderRegionField()}
                    ${this._renderInput("postalCode", postcodeLabel, postcodeLabel)}
                    ${this._renderCountrySelect()}
                    ${this._renderInput("phone", phoneLabel, phoneLabel, "tel")}
                    <div class="edit-actions">
                      <uui-button look="secondary" label=${cancelLabel} @click=${this._cancelEditing} ?disabled=${this._isSavingAddress}>${cancelLabel}</uui-button>
                      <uui-button look="primary" color="positive" label=${saveLabel} @click=${this._saveEditing} ?disabled=${this._isSavingAddress}>
                        ${this._isSavingAddress ? savingLabel : saveLabel}
                      </uui-button>
                    </div>
                  </div>
                ` : html`
                  ${this._areAddressesEquivalent(order.billingAddress, order.shippingAddress)
                    ? html`<span class="muted">${localizeTerm(this, "merchelloOrders_sameAsShippingAddress", "Same as shipping address")}</span>`
                    : html`
                        <div class="address">
                          ${this._formatAddress(order.billingAddress).map((line) => html`<div>${line}</div>`)}
                        </div>
                      `}
                `}
              </div>
            </div>

            <merchello-order-properties-slot
              invoiceId=${order.id}
              .extendedData=${order.extendedData ?? {}}
              .protectedExtendedData=${order.protectedExtendedData ?? {}}
              ?readonly=${!this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)}
              @merchello-order-property-change=${(e: CustomEvent<{ invoiceId: string; alias: string; value: string }>) =>
                void this._handleOrderPropertyChange(e)}>
            </merchello-order-properties-slot>
          </div>
        </div>
        `}
          </div>
        </umb-body-layout>

        <!-- Footer -->
        ${this.#permissions.hasAny([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.ordersDelete, MERCHELLO_PERMISSIONS.ordersWrite])
          ? (() => {
              const canExportSingle = this.#permissions.hasAll([
                MERCHELLO_PERMISSIONS.ordersRead,
                MERCHELLO_PERMISSIONS.customersExport,
              ]);
              const canWriteOrder = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
              const canDeleteOrder = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersDelete);
              const hasMoreFooterActions = canExportSingle || canWriteOrder || canDeleteOrder;
              const cannotEditTooltip = order.isCancelled
                ? localizeTerm(this, "merchelloOrders_cannotEditCancelledTooltip", "Cancelled invoices cannot be edited")
                : localizeTerm(this, "merchelloOrders_cannotEditFulfilledTooltip", "Fulfilled orders cannot be edited");
              return html`
                <umb-footer-layout slot="footer">
                  ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead)
                    ? html`
                        <uui-button
                          slot="actions"
                          look="secondary"
                          label=${localizeTerm(this, "merchelloOrders_printInvoicePdfLabel", "Print Invoice PDF")}
                          ?disabled=${this._isDownloadingDocument}
                          @click=${this._handleDownloadInvoicePdf}
                        >
                          <uui-icon name="icon-print"></uui-icon>
                          ${localizeTerm(this, "merchelloOrders_printInvoice", "Print Invoice")}
                        </uui-button>
                      `
                    : nothing}
                  ${hasMoreFooterActions
                    ? html`
                        <uui-button
                          slot="actions"
                          look="secondary"
                          popovertarget="order-detail-more-actions"
                          label=${localizeTerm(this, "merchelloCommon_moreActions", "More actions")}
                          ?disabled=${this._isDownloadingDocument || this._isDuplicatingOrder || this._isUpdatingArchive || this._isDeletingInvoice}
                        >
                          ${localizeTerm(this, "merchelloCommon_moreActions", "More actions")}
                          <uui-symbol-expand></uui-symbol-expand>
                        </uui-button>
                        <uui-popover-container id="order-detail-more-actions" placement="top-end" slot="actions">
                          <div class="footer-more-menu" role="menu">
                            ${canExportSingle
                              ? html`
                                  <uui-menu-item
                                    label=${exportCsvLabel}
                                    ?disabled=${this._isDownloadingDocument}
                                    @click=${() => {
                                      this._closeFooterMorePopover();
                                      void this._handleExportSingleOrder("orders-csv");
                                    }}
                                  >
                                    <uui-icon slot="icon" name="icon-download-alt"></uui-icon>
                                  </uui-menu-item>
                                `
                              : nothing}
                            ${canWriteOrder
                              ? html`
                                  <uui-menu-item
                                    label=${this._isDuplicatingOrder
                                      ? localizeTerm(this, "merchelloOrders_duplicating", "Duplicating...")
                                      : localizeTerm(this, "merchelloOrders_duplicateOrder", "Duplicate Order")}
                                    ?disabled=${this._isDuplicatingOrder}
                                    @click=${() => {
                                      this._closeFooterMorePopover();
                                      void this._handleDuplicateOrder();
                                    }}
                                  >
                                    <uui-icon slot="icon" name="icon-documents"></uui-icon>
                                  </uui-menu-item>
                                  <uui-menu-item
                                    label=${order.isArchived
                                      ? localizeTerm(this, "merchelloOrders_unarchive", "Unarchive")
                                      : localizeTerm(this, "merchelloOrders_archive", "Archive")}
                                    ?disabled=${this._isUpdatingArchive}
                                    @click=${() => {
                                      this._closeFooterMorePopover();
                                      void this._handleToggleArchive();
                                    }}
                                  >
                                    <uui-icon slot="icon" name=${order.isArchived ? "icon-box-open" : "icon-box"}></uui-icon>
                                  </uui-menu-item>
                                `
                              : nothing}
                            ${(canExportSingle || canWriteOrder) && ((!order.isCancelled && canWriteOrder) || canDeleteOrder)
                              ? html`<div class="footer-more-divider"></div>`
                              : nothing}
                            ${!order.isCancelled && canWriteOrder
                              ? html`
                                  <uui-menu-item
                                    class="menu-item-danger"
                                    label=${cancelInvoiceLabel}
                                    ?disabled=${this.#paymentDialog.isOpen}
                                    @click=${() => {
                                      this._closeFooterMorePopover();
                                      void this._openCancelInvoiceModal();
                                    }}
                                  >
                                    <uui-icon slot="icon" name="icon-block"></uui-icon>
                                  </uui-menu-item>
                                `
                              : nothing}
                            ${canDeleteOrder
                              ? html`
                                  <uui-menu-item
                                    class="menu-item-danger"
                                    label=${this._isDeletingInvoice
                                      ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                                      : deleteInvoiceLabel}
                                    ?disabled=${this._isDeletingInvoice}
                                    @click=${() => {
                                      this._closeFooterMorePopover();
                                      void this._handleDeleteInvoice();
                                    }}
                                  >
                                    <uui-icon slot="icon" name="icon-trash"></uui-icon>
                                  </uui-menu-item>
                                `
                              : nothing}
                          </div>
                        </uui-popover-container>
                      `
                    : nothing}
                  ${canWriteOrder && !order.isCancelled
                    ? html`
                        <uui-button
                          slot="actions"
                          look="primary"
                          label=${editOrderLabel}
                          ?disabled=${!canEdit}
                          title=${!canEdit
                            ? cannotEditTooltip
                            : localizeTerm(this, "merchelloOrders_editOrderTooltip", "Edit order items, discounts, and shipping")}
                          @click=${this._openEditOrderModal}
                        >
                          ${editOrderLabel}
                        </uui-button>
                      `
                    : nothing}
                </umb-footer-layout>
              `;
            })()
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
    :host {
      display: block;
      width: 100%;
      height: 100%;
      --uui-tab-background: var(--uui-color-surface);
    }

    /* Hide router slot - used only for URL tracking */
    umb-router-slot {
      display: none;
    }

    /* Header styling */
    .back-button {
      margin-inline-end: var(--uui-size-space-2);
    }

    #header {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex: 1;
      padding: var(--uui-size-space-3) 0;
    }

    #header umb-icon {
      font-size: 24px;
      color: var(--uui-color-text-alt);
    }

    .header-title {
      flex: 1;
      min-width: 180px;
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .header-title-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .error-state-container {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      padding: var(--uui-size-layout-2);
      max-width: 560px;
    }

    .error-state-actions {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .status-banner {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      font-size: 0.875rem;
    }

    .status-banner uui-icon {
      font-size: 1.25rem;
      flex-shrink: 0;
      margin-top: 2px;
    }

    .status-banner strong {
      display: block;
      margin-bottom: 2px;
    }

    .status-banner p {
      margin: 0;
      line-height: 1.4;
    }

    .status-banner--danger {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      --uui-icon-color: var(--uui-color-danger-contrast);
    }

    .status-banner-body {
      flex: 1;
      min-width: 0;
    }

    .status-banner-link {
      color: inherit;
      font-weight: 600;
      text-decoration: underline;
      margin-inline-start: var(--uui-size-space-2);
    }

    .status-banner--info {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-interactive);
      color: var(--uui-color-text);
    }

    .header-title h1 {
      margin: 0;
      font-size: var(--uui-type-h5-size);
      font-weight: 700;
    }

    .order-meta {
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
    }

    /* Tab styling */
    uui-tab-group {
      --uui-tab-divider: var(--uui-color-border);
      width: 100%;
    }

    /* Tab content */
    .tab-content {
      padding: var(--uui-size-layout-1);
    }

    .payments-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-layout-1);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-2);
    }

    .error {
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .badge {
      display: inline-block;
      padding: 2px 8px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 500;
    }

    .badge.paid {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .badge.unpaid,
    .badge.charged-back {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .badge.partial,
    .badge.processing,
    .badge.awaiting,
    .badge.authorized {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .badge.refunded,
    .badge.partially-refunded {
      background: var(--uui-color-text-alt);
      color: var(--uui-color-surface);
    }

    .badge.fulfilled {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .badge.unfulfilled,
    .badge.partially-fulfilled {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .badge.cancelled {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    /* Source badges for non-web orders */
    .badge.source {
      background: var(--uui-color-interactive);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .badge.source-ucp {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .badge.source-api {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .badge.source-pos {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .badge.source-draft {
      background: var(--uui-color-border-standalone);
      color: var(--uui-color-text);
    }

    .order-content {
      display: grid;
      grid-template-columns: minmax(0, 1fr) minmax(300px, 360px);
      gap: var(--uui-size-space-4);
    }

    @media (max-width: 1024px) {
      .order-content {
        grid-template-columns: 1fr;
      }
    }

    .main-column {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      min-width: 0;
    }

    .sidebar {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .card {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: 0;
    }

    .card h3 {
      margin: 0 0 var(--uui-size-space-3);
      font-size: 0.9375rem;
      font-weight: 600;
    }

    .card-header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-3);
    }

    .card-header h3 {
      margin: 0;
    }

    .card-header-with-action {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-3);
    }

    .card-header-with-action h3 {
      margin: 0;
    }

    .card-footer {
      margin-top: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .sidebar-card > h3 {
      margin-bottom: var(--uui-size-space-3);
      padding-bottom: var(--uui-size-space-3);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .credit-limit-warning {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      --uui-icon-color: var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }

    .sidebar-card .card-header-with-action {
      margin-bottom: var(--uui-size-space-3);
      padding-bottom: var(--uui-size-space-3);
      border-bottom: 1px solid var(--uui-color-border);
    }

    /* Fulfillment Card - Shopify-like styling */
    .fulfillment-card {
      padding: 0;
    }

    .fulfillment-card .fulfillment-header {
      border-radius: var(--uui-border-radius) var(--uui-border-radius) 0 0;
      overflow: hidden;
    }

    .fulfillment-header {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .fulfillment-status-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: 6px 12px;
      border-radius: 20px;
      font-size: 0.8125rem;
      font-weight: 600;
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .fulfillment-status-badge uui-icon {
      font-size: 1rem;
    }

    .fulfillment-status-badge.shipped {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .fulfillment-status-badge.cancelled,
    .fulfillment-status-badge.danger {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .fulfillment-warehouse-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: 4px 10px;
      border-radius: 16px;
      font-size: 0.75rem;
      font-weight: 500;
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text);
    }

    .fulfillment-submitted-at {
      margin-inline-start: auto;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .fulfillment-provider-status {
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
    }

    .fulfillment-error-text {
      flex: 1;
    }

    .fulfillment-release-hint {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-bottom: 1px solid var(--uui-color-border);
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .fulfillment-shipments-summary {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .fulfillment-shipment-pill {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.8125rem;
    }

    .shipment-mini-badge {
      padding: 2px 8px;
      border-radius: 10px;
      font-size: 0.7rem;
      font-weight: 600;
      text-transform: capitalize;
    }

    .shipment-mini-badge.preparing {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .shipment-mini-badge.shipped {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
    }

    .shipment-mini-badge.delivered,
    .shipment-mini-badge.picked-up {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .shipment-mini-badge.ready-for-pickup {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
    }

    .shipment-mini-badge.cancelled {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .shipment-mini-carrier {
      font-weight: 600;
    }

    .shipment-mini-tracking {
      font-family: var(--uui-font-family-monospace, monospace);
      color: var(--uui-color-interactive);
    }

    .fulfillment-provider-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: 4px 10px;
      border-radius: 16px;
      font-size: 0.75rem;
      font-weight: 500;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      margin-inline-start: var(--uui-size-space-2);
    }

    .fulfillment-provider-badge uui-icon {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .fulfillment-provider-ref {
      color: var(--uui-color-text-alt);
      font-family: var(--uui-font-family-monospace, monospace);
    }

    .fulfillment-error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      font-size: 0.875rem;
    }

    .fulfillment-error uui-icon {
      flex-shrink: 0;
    }

    .fulfillment-retry-count {
      opacity: 0.8;
      font-size: 0.75rem;
    }

    .fulfillment-shipping-method {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-bottom: 1px solid var(--uui-color-border);
      font-size: 0.875rem;
      color: var(--uui-color-text);
    }

    .fulfillment-shipping-method uui-icon {
      color: var(--uui-color-text-alt);
    }

    .fulfillment-shipping-details {
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex: 1;
      gap: var(--uui-size-space-2);
    }

    .fulfillment-shipping-name {
      flex: 1;
    }

    .fulfillment-shipping-cost {
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .free-shipping {
      color: var(--uui-color-positive);
    }

    .fulfillment-line-items {
      display: flex;
      flex-direction: column;
    }

    .fulfillment-line-item {
      display: grid;
      grid-template-columns: 1fr auto auto;
      gap: var(--uui-size-space-4);
      align-items: center;
      padding: var(--uui-size-space-4);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .fulfillment-item-main {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      min-width: 0;
    }

    .fulfillment-line-item.is-addon {
      background: var(--uui-color-surface-alt);
      padding-top: var(--uui-size-space-3);
      padding-bottom: var(--uui-size-space-3);
    }

    .fulfillment-line-item.is-addon .fulfillment-item-main {
      padding-inline-start: var(--uui-size-space-2);
    }

    .fulfillment-line-item:last-child {
      border-bottom: none;
    }

    .fulfillment-line-item merchello-line-item-identity {
      min-width: 0;
    }

    .addon-indicator {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      flex-shrink: 0;
    }

    .addon-connector {
      width: 14px;
      height: 1px;
      background: var(--uui-color-border-emphasis);
    }

    .addon-badge {
      display: inline-flex;
      align-items: center;
      height: 18px;
      padding: 0 8px;
      border-radius: 999px;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
      font-size: 0.6875rem;
      font-weight: 600;
      letter-spacing: 0.01em;
      text-transform: uppercase;
      line-height: 1;
    }

    .fulfillment-item-pricing {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      white-space: nowrap;
    }

    .fulfillment-item-multiply {
      color: var(--uui-color-text-alt);
    }

    .fulfillment-item-qty {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 24px;
      height: 24px;
      padding: 0 6px;
      background: var(--uui-color-surface-alt);
      border-radius: 4px;
      font-size: 0.8125rem;
      font-weight: 500;
    }

    .fulfillment-item-total {
      font-size: 0.875rem;
      font-weight: 500;
      color: var(--uui-color-text);
      text-align: end;
      white-space: nowrap;
    }

    .fulfillment-footer {
      padding: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface);
    }

    .fulfillment-actions {
      display: flex;
      justify-content: flex-end;
      gap: var(--uui-size-space-3);
    }

    .fulfillment-actions uui-button-group {
      display: flex;
    }

    /* Legacy styles for backward compatibility */
    .status-badge {
      padding: 2px 8px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 500;
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-badge.shipped {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .shipping-method {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .line-items {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .line-item {
      display: grid;
      grid-template-columns: 50px 1fr auto auto;
      gap: var(--uui-size-space-3);
      align-items: center;
    }

    .item-image img,
    .placeholder-image {
      width: 50px;
      height: 50px;
      border-radius: var(--uui-border-radius);
      object-fit: cover;
    }

    .placeholder-image {
      background: var(--uui-color-surface-alt);
    }

    .item-name {
      font-weight: 500;
    }

    .item-sku {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .item-price,
    .item-total {
      font-size: 0.875rem;
    }

    .payment-summary {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .summary-row {
      display: grid;
      grid-template-columns: auto 1fr auto;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .summary-row > span:nth-child(2) {
      text-align: end;
      color: var(--uui-color-text-alt);
    }

    .summary-row > span:last-child {
      text-align: end;
      min-width: 80px;
    }

    .summary-row.total {
      font-weight: 600;
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .summary-row.discount {
      color: var(--uui-color-positive);
    }

    .summary-row.discount-detail {
      color: var(--uui-color-positive);
      padding-inline-start: var(--uui-size-space-5);
      font-size: 0.8125rem;
    }

    .summary-row.discount-detail > span:first-child {
      color: var(--uui-color-text-alt);
    }

    .summary-row.underpaid {
      color: var(--uui-color-danger);
    }

    .summary-row.overpaid {
      color: var(--merchello-color-warning-status-background, #8a6500);
      font-weight: 600;
    }

    .summary-row.refunded-row {
      color: var(--uui-color-text-alt);
    }

    .summary-row.charged-back-row {
      color: var(--uui-color-danger);
      font-weight: 500;
    }

    .summary-row.balance {
      font-weight: 600;
      padding-top: var(--uui-size-space-2);
      border-top: 1px dashed var(--uui-color-border);
    }

    .badge.currency-badge {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      border: 1px solid var(--uui-color-border);
      font-weight: 600;
    }

    .fx-rate-banner {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-2);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
    }

    .fx-rate-details {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .fx-rate-meta {
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
    }

    .store-equiv-inline {
      display: block;
      font-size: 0.75rem;
      font-weight: 400;
      color: var(--uui-color-text-alt);
    }

    /* Timeline - Shopify-like styling */
    .timeline-card {
      padding: var(--uui-size-space-4);
    }

    .timeline-comment-box {
      display: flex;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
    }

    .timeline-avatar {
      width: 40px;
      height: 40px;
      border-radius: 50%;
      background: var(--uui-color-interactive);
      color: var(--uui-color-selected-contrast, #fff);
      display: flex;
      align-items: center;
      justify-content: center;
      flex-shrink: 0;
      font-weight: 600;
      font-size: 0.875rem;
      overflow: hidden;
    }

    .timeline-input-wrapper {
      flex: 1;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow: hidden;
    }

    .timeline-input-wrapper uui-textarea {
      --uui-textarea-border-color: transparent;
      --uui-textarea-border-color-focus: transparent;
    }

    .timeline-input-wrapper textarea {
      width: 100%;
      padding: var(--uui-size-space-3);
      border: none;
      box-sizing: border-box;
      resize: none;
      font-family: inherit;
      font-size: 0.875rem;
      min-height: 60px;
    }

    .timeline-input-wrapper textarea:focus {
      outline: none;
    }

    .timeline-toolbar {
      display: flex;
      justify-content: flex-end;
      align-items: center;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border-top: 1px solid var(--uui-color-border);
    }

    .note-error {
      color: var(--uui-color-danger);
      font-size: 0.875rem;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
    }

    .timeline-visibility-note {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-4);
      padding-inline-start: 52px; /* Align with input (40px avatar + 12px gap) */
      gap: var(--uui-size-space-2);
    }

    .timeline-visibility-note.is-customer-visible {
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      margin-inline-start: 52px;
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 8%, var(--uui-color-surface));
    }

    .timeline-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-3);
    }

    .timeline-header h3 {
      margin: 0;
    }

    .timeline-filters {
      display: flex;
      gap: var(--uui-size-space-1);
    }

    .payment-card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .payment-card-title {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .payment-card-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .customer-visible-checkbox {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.8125rem;
      color: var(--uui-color-text);
      cursor: pointer;
    }

    .customer-visible-checkbox input {
      cursor: pointer;
    }

    .visibility-hint {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .timeline-events-container {
      border-top: 1px solid var(--uui-color-border);
      padding-top: var(--uui-size-space-4);
    }

    .timeline-date-group {
      margin-bottom: var(--uui-size-space-4);
    }

    .timeline-date-header {
      font-size: 0.8125rem;
      font-weight: 500;
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-3);
    }

    .timeline-events {
      position: relative;
      padding-inline-start: var(--uui-size-space-5);
    }

    .timeline-events::before {
      content: '';
      position: absolute;
      inset-inline-start: 5px;
      top: 8px;
      bottom: 8px;
      width: 1px;
      background: var(--uui-color-border);
    }

    .timeline-event {
      display: grid;
      grid-template-columns: 1fr auto;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) 0;
      position: relative;
    }

    .timeline-event-dot {
      position: absolute;
      inset-inline-start: calc(-1 * var(--uui-size-space-5) + 2px);
      top: 10px;
      width: 8px;
      height: 8px;
      border-radius: 50%;
      background: var(--uui-color-text-alt);
    }

    .fulfillment-shipment-item {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .quick-pickup-confirm-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
    }

    .quick-pickup-confirm-row uui-input {
      flex: 1 1 200px;
    }

    .inline-error-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
      border: 1px solid var(--uui-color-danger);
      color: var(--uui-color-danger);
      font-size: 0.875rem;
    }

    .timeline-event.customer-visible .timeline-event-dot {
      background: var(--uui-color-interactive);
    }

    .timeline-event-content {
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .customer-badge {
      display: inline-block;
      font-size: 0.7rem;
      font-weight: 500;
      color: var(--uui-color-selected-contrast, #fff);
      background: var(--uui-color-interactive);
      padding: 2px 8px;
      border-radius: 10px;
      width: fit-content;
    }

    .event-text {
      font-size: 0.875rem;
      color: var(--uui-color-text);
      line-height: 1.5;
    }

    .event-author {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .timeline-event-time {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      white-space: nowrap;
    }

    .no-notes {
      color: var(--uui-color-text-alt);
      font-style: italic;
      padding: var(--uui-size-space-2);
    }

    .badge.archived-badge {
      background: var(--uui-color-surface-emphasis);
      color: var(--uui-color-text-alt);
      border: 1px solid var(--uui-color-border);
    }

    .badge.gift-badge {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-interactive);
      border: 1px solid var(--uui-color-border);
    }

    .timeline-header-controls {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .resend-email-panel {
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .resend-email-row {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .resend-email-row uui-select {
      min-width: 190px;
    }

    .resend-email-row uui-input {
      flex: 1 1 200px;
      min-width: 180px;
    }

    .resend-email-actions {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
      margin-inline-start: auto;
    }

    .timeline-event-dot--email {
      background: var(--uui-color-interactive);
    }

    .email-delivery-header {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .email-delivery-subject {
      font-size: 0.875rem;
      color: var(--uui-color-text);
    }

    .email-delivery-meta {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-top: 2px;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .email-delivery-topic {
      font-family: monospace;
      padding: 0 4px;
      background: var(--uui-color-surface-alt);
      border-radius: 3px;
    }

    .email-delivery-error {
      margin-top: 4px;
      font-size: 0.75rem;
      color: var(--uui-color-danger);
    }

    .gift-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-inline-start: 3px solid var(--uui-color-interactive);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
    }

    .gift-callout uui-icon {
      color: var(--uui-color-interactive);
      flex-shrink: 0;
      margin-top: 2px;
    }

    .gift-callout-hint {
      display: block;
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
    }

    .checkout-note-block {
      margin-bottom: var(--uui-size-space-3);
    }

    .checkout-note-block:last-child {
      margin-bottom: 0;
    }

    .checkout-note-label {
      display: block;
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
      margin-bottom: 2px;
    }

    .checkout-note-text {
      margin: 0;
      font-size: 0.875rem;
      white-space: pre-wrap;
      word-break: break-word;
    }

    .order-tags-list {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      margin-bottom: var(--uui-size-space-3);
    }

    .detail-tag-chip {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      padding: 2px 8px;
      border-radius: 999px;
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface-alt);
      font-size: 0.75rem;
    }

    .tag-remove-btn {
      border: 0;
      background: transparent;
      color: var(--uui-color-text-alt);
      cursor: pointer;
      padding: 0 2px;
      font-size: 0.875rem;
      line-height: 1;
    }

    .tag-remove-btn:hover {
      color: var(--uui-color-danger);
    }

    .tag-add-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .tag-add-row uui-input {
      flex: 1;
    }

    .tag-suggestions-row {
      display: flex;
      flex-wrap: wrap;
      gap: 4px;
      margin-top: var(--uui-size-space-2);
    }

    .tag-suggestion-btn {
      padding: 2px 7px;
      border: 1px solid var(--uui-color-border);
      border-radius: 999px;
      background: transparent;
      color: var(--uui-color-text-alt);
      font: inherit;
      font-size: 0.7rem;
      cursor: pointer;
    }

    .tag-suggestion-btn:hover {
      border-color: var(--uui-color-interactive);
      color: var(--uui-color-interactive);
    }

    .muted {
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .purchase-order-value {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .copyable-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .copyable-row a {
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
      color: var(--uui-color-interactive);
    }

    .section-header-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
    }

    .inline-field-label {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
    }

    .customer-info {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      padding-bottom: var(--uui-size-space-1);
    }

    .customer-name {
      color: var(--uui-color-text);
      font-weight: 500;
    }

    .customer-name-link {
      background: none;
      border: none;
      padding: 0;
      margin: 0;
      font-weight: 600;
      font-size: inherit;
      font-family: inherit;
      color: var(--uui-color-interactive);
      cursor: pointer;
      text-align: start;
    }

    .customer-name-link:hover {
      text-decoration: underline;
      color: var(--uui-color-interactive-emphasis);
    }

    .customer-orders-link {
      display: inline-block;
      background: none;
      border: none;
      padding: 0;
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      font-family: inherit;
      text-decoration: none;
      cursor: pointer;
      text-align: start;
    }

    .customer-orders-link:hover {
      color: var(--uui-color-interactive);
      text-decoration: underline;
    }

    .section {
      margin-top: var(--uui-size-space-4);
      padding-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
    }

    .section-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-3);
      font-weight: 500;
      font-size: 0.875rem;
    }

    .section-title {
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .address {
      font-size: 0.875rem;
      line-height: 1.5;
    }

    .address > div + div {
      margin-top: 2px;
    }

    .view-map {
      display: inline-block;
      margin-top: var(--uui-size-space-2);
      color: var(--uui-color-interactive);
      font-size: 0.875rem;
    }

    .edit-btn {
      background: none;
      border: none;
      cursor: pointer;
      padding: var(--uui-size-space-1);
      color: var(--uui-color-text-alt);
    }

    .edit-btn:hover {
      color: var(--uui-color-interactive);
    }

    .edit-form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .edit-form uui-input,
    .edit-form uui-select {
      width: 100%;
    }

    .form-field {
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .form-field.has-error uui-input,
    .form-field.has-error uui-select {
      --uui-input-border-color: var(--uui-color-danger);
    }

    .field-error {
      color: var(--uui-color-danger);
      font-size: 0.75rem;
    }

    .edit-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
      margin-top: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    /* Markdown content styles for timeline notes */
    .markdown-content {
      line-height: 1.5;
    }

    .markdown-content p {
      margin: 0 0 var(--uui-size-space-2) 0;
    }

    .markdown-content p:last-child {
      margin-bottom: 0;
    }

    .markdown-content ul,
    .markdown-content ol {
      margin: var(--uui-size-space-2) 0;
      padding-inline-start: var(--uui-size-space-5);
    }

    .markdown-content li {
      margin: var(--uui-size-space-1) 0;
    }

    .markdown-content code {
      background: var(--uui-color-surface-alt);
      padding: 1px 4px;
      border-radius: 3px;
      font-family: monospace;
      font-size: 0.875em;
    }

    .markdown-content pre {
      background: var(--uui-color-surface-alt);
      padding: var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
      overflow-x: auto;
      margin: var(--uui-size-space-2) 0;
    }

    .markdown-content pre code {
      background: none;
      padding: 0;
    }

    .markdown-content a {
      color: var(--uui-color-interactive);
    }

    .markdown-content strong {
      font-weight: 600;
    }

    .markdown-content blockquote {
      border-inline-start: 3px solid var(--uui-color-border-emphasis);
      margin: var(--uui-size-space-2) 0;
      padding-inline-start: var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
    }

    @media (max-width: 768px) {
      .timeline-visibility-note {
        align-items: flex-start;
        flex-direction: column;
        padding-inline-start: 0;
      }
    }

    .custom-status-pill {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 2px 10px;
      border-radius: 999px;
      font-size: 0.75rem;
      font-weight: 600;
      border: 1px solid var(--custom-status-color, #3544b1);
      color: var(--uui-color-text);
      background: var(--uui-color-surface);
    }

    .custom-status-dot {
      width: 7px;
      height: 7px;
      border-radius: 50%;
      background: var(--custom-status-color, #3544b1);
    }

    .custom-status-select {
      min-width: 150px;
    }

    .returns-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .return-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      flex-wrap: wrap;
    }

    .return-row-main,
    .return-row-meta {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .return-row-meta {
      font-variant-numeric: tabular-nums;
    }

    .return-rma-link {
      color: var(--uui-color-interactive);
      font-weight: 600;
      text-decoration: none;
    }

    .return-rma-link:hover {
      text-decoration: underline;
    }

    .badge.warning,
    .badge.return-pending,
    .badge.return-received,
    .badge.return-processing {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .badge.info,
    .badge.return-requested,
    .badge.return-approved,
    .badge.return-in-transit {
      background: var(--uui-color-interactive);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .badge.positive,
    .badge.return-completed {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .badge.danger,
    .badge.return-rejected,
    .badge.return-cancelled {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .resend-email-trigger uui-icon {
      color: currentColor;
      --uui-icon-color: currentColor;
    }

    .custom-status-control {
      display: inline-flex;
      align-items: center;
      gap: 6px;
    }

    .pickup-instructions-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-selected) 8%, var(--uui-color-surface));
      border-bottom: 1px solid var(--uui-color-border);
      border-inline-start: 3px solid var(--uui-color-selected);
      font-size: 0.8125rem;
      color: var(--uui-color-text);
    }

    .pickup-instructions-callout uui-icon {
      color: var(--uui-color-selected);
      flex-shrink: 0;
      margin-top: 2px;
    }

    .pickup-instructions-body {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .pickup-instructions-body p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .pickup-sidebar-entry {
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .pickup-sidebar-entry + .pickup-sidebar-entry {
      margin-top: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .pickup-sidebar-name {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .pickup-sidebar-address,
    .pickup-sidebar-instructions {
      margin: 0;
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      white-space: pre-line;
    }

    .footer-more-menu {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-3);
      min-width: 200px;
      padding: var(--uui-size-space-2) 0;
    }

    .footer-more-divider {
      height: 1px;
      background: var(--uui-color-border);
      margin: var(--uui-size-space-2) 0;
    }

    .menu-item-danger {
      color: var(--uui-color-danger);
    }

    .attribution-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      margin: 0;
    }

    .attribution-row {
      display: flex;
      flex-direction: column;
      gap: 2px;
      font-size: 0.8125rem;
    }

    .attribution-row dt {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
    }

    .attribution-row dd {
      margin: 0;
      color: var(--uui-color-text);
      word-break: break-word;
    }

    .attribution-code-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .attribution-code {
      font-family: var(--uui-font-monospace);
      font-size: 0.75rem;
      background: var(--uui-color-surface-alt);
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
      overflow-wrap: anywhere;
    }

    .attribution-link {
      color: var(--uui-color-interactive);
      text-decoration: none;
      overflow-wrap: anywhere;
    }

    .attribution-link:hover {
      text-decoration: underline;
    }

    .attribution-url {
      overflow-wrap: anywhere;
    }
  `,
  ];
}

export default MerchelloOrderDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-order-detail": MerchelloOrderDetailElement;
  }
}

