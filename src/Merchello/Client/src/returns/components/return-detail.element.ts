import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import {
  getCustomerDetailHref,
  getGiftCardsListHref,
  getOrderDetailHref,
  getReturnDetailHref,
  getReturnsListHref,
  navigateToReturnsList,
} from "@shared/utils/navigation.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import type { MerchelloReturnsWorkspaceContext } from "@returns/contexts/returns-workspace.context.js";
import { ReturnRefundPartStatus, ReturnStatus, ReturnType, type ReturnDetailDto } from "@returns/types/return.types.js";
import { MERCHELLO_APPROVE_RETURN_MODAL } from "@returns/modals/approve-return-modal.token.js";
import { MERCHELLO_REJECT_RETURN_MODAL } from "@returns/modals/reject-return-modal.token.js";
import { MERCHELLO_RECEIVE_RETURN_MODAL } from "@returns/modals/receive-return-modal.token.js";
import { MERCHELLO_PROCESS_RETURN_REFUND_MODAL } from "@returns/modals/process-return-refund-modal.token.js";
import type {
  ProcessReturnRefundModalValue,
  ProcessReturnRefundResponse,
} from "@returns/modals/process-return-refund-modal.token.js";
import { MerchelloFollowedModalController } from "@orders/utils/followed-modal.controller.js";
import { MERCHELLO_RESTOCK_RETURN_MODAL } from "@returns/modals/restock-return-modal.token.js";
import "@returns/components/return-line-items.element.js";
import "@returns/components/return-refunds.element.js";
import "@returns/components/return-timeline.element.js";

@customElement("merchello-return-detail")
export class MerchelloReturnDetailElement extends UmbElementMixin(LitElement) {
  @state() private _returnData: ReturnDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _showTransitForm = false;
  @state() private _transitCarrier = "";
  @state() private _transitTracking = "";
  @state() private _isSavingTransit = false;
  @state() private _showCancelForm = false;
  @state() private _cancelReason = "";
  /** What staff saw when they ticked the box. The page can be reloaded with other refunds after that. */
  @state() private _refundsNotMade: number[] = [];
  @state() private _isCancelling = false;
  @state() private _isEditingNotes = false;
  @state() private _staffNotesDraft = "";
  @state() private _isSavingNotes = false;

  #workspaceContext?: MerchelloReturnsWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #refundDialog = new MerchelloFollowedModalController(this);
  #isConnected = false;

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => {
        if (this._isEditingNotes) {
          return this._handleSaveStaffNotes();
        }
        if (this._showTransitForm) {
          return this._handleSaveInTransit();
        }
      },
      canSave: () =>
        this._canWrite &&
        ((this._isEditingNotes && !this._isSavingNotes) ||
          (this._showTransitForm &&
            !this._isSavingTransit &&
            Boolean(this._transitCarrier.trim() || this._transitTracking.trim()))),
      isDirty: () => this._hasUnsavedChanges(),
      sameWorkspacePrefix: () =>
        this._returnData ? getReturnDetailHref(this._returnData.id) : undefined,
    });
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloReturnsWorkspaceContext;
      if (this.#workspaceContext) {
        this.observe(
          this.#workspaceContext.returnData,
          (data) => {
            this._returnData = data ?? null;
            this._showTransitForm = false;
            this._showCancelForm = false;
            this._isEditingNotes = false;
            this._staffNotesDraft = data?.staffNotes ?? "";
          },
          "_returnData",
        );
        this.observe(
          this.#workspaceContext.isLoading,
          (loading) => {
            this._isLoading = loading;
          },
          "_isLoading",
        );
        this.observe(
          this.#workspaceContext.loadError,
          (err) => {
            this._loadError = err ?? null;
          },
          "_loadError",
        );
      }
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    super.disconnectedCallback();
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
  }

  private get _canRefund(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.paymentsRefund);
  }

  private get _canReadCustomers(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersRead);
  }

  private get _canReadDiscounts(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.discountsRead);
  }

  private _hasUnsavedChanges(): boolean {
    if (!this._returnData) return false;
    if (this._isEditingNotes) {
      return (this._staffNotesDraft ?? "").trim() !== (this._returnData.staffNotes ?? "").trim();
    }
    if (this._showTransitForm) {
      return (
        this._transitCarrier.trim() !== (this._returnData.carrier ?? "").trim() ||
        this._transitTracking.trim() !== (this._returnData.trackingNumber ?? "").trim()
      );
    }
    return false;
  }

  private _emitWarnings(
    warnings?: string[],
    headline = localizeTerm(this, "merchelloReturns_restockWarningHeadline", "Restock Warning"),
  ): void {
    if (!warnings || warnings.length === 0) return;
    for (const warning of warnings) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline,
          message: warning,
        },
      });
    }
  }

  private async _openApproveModal(): Promise<void> {
    if (!this._returnData || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_APPROVE_RETURN_MODAL, {
      data: { returnData: this._returnData },
    });
    try {
      const val = await modal.onSubmit();
      if (val?.approved) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloReturns_approvedHeadline", "Return Approved"),
            message: localizeTerm(
              this,
              "merchelloReturns_approvedMessage",
              "Return %0% has been approved.",
              this._returnData.rmaNumber,
            ),
          },
        });
        await this.#workspaceContext?.reload();
      }
    } catch {
      // Cancelled
    }
  }

  private async _openRejectModal(): Promise<void> {
    if (!this._returnData || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_REJECT_RETURN_MODAL, {
      data: { returnData: this._returnData },
    });
    try {
      const val = await modal.onSubmit();
      if (val?.rejected) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloReturns_rejectedHeadline", "Return Rejected"),
            message: localizeTerm(
              this,
              "merchelloReturns_rejectedMessage",
              "Return %0% has been rejected.",
              this._returnData.rmaNumber,
            ),
          },
        });
        await this.#workspaceContext?.reload();
      }
    } catch {
      // Cancelled
    }
  }

  private async _openReceiveModal(): Promise<void> {
    if (!this._returnData || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_RECEIVE_RETURN_MODAL, {
      data: { returnData: this._returnData },
    });
    try {
      const val = await modal.onSubmit();
      if (val?.received) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloReturns_receivedHeadline", "Return Received"),
            message: localizeTerm(
              this,
              "merchelloReturns_receivedMessage",
              "Inspection and receipt saved for %0%.",
              this._returnData.rmaNumber,
            ),
          },
        });
        this._emitWarnings(val.returnData?.warnings);
        await this.#workspaceContext?.reload();
      }
    } catch {
      // Cancelled
    }
  }

  private async _openRestockModal(): Promise<void> {
    if (!this._returnData || !this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_RESTOCK_RETURN_MODAL, {
      data: { returnData: this._returnData },
    });
    try {
      const val = await modal.onSubmit();
      if (val?.restocked) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloReturns_restockedHeadline", "Items Restocked"),
            message: localizeTerm(
              this,
              "merchelloReturns_restockedMessage",
              "Eligible received items have been returned to warehouse inventory.",
            ),
          },
        });
        this._emitWarnings(val.returnData?.warnings);
        await this.#workspaceContext?.reload();
      }
    } catch {
      // Cancelled
    }
  }

  private _getUnconfirmedRefundNumbers(): number[] {
    return (this._returnData?.refunds ?? [])
      .filter((refund) => refund.status === ReturnRefundPartStatus.Unconfirmed)
      .map((refund) => refund.number);
  }

  private _getUnconfirmedRefundNote(): string {
    return localizeTerm(
      this,
      "merchelloReturns_refundUnconfirmedNote",
      "The payment gateway gave no clear answer about a refund. Check there whether it was made.",
    );
  }

  private async _openProcessRefundModal(): Promise<void> {
    const returnData = this._returnData;
    if (!returnData || !this.#modalManager) return;
    const followed = await this.#refundDialog.open<ProcessReturnRefundModalValue, ProcessReturnRefundResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_PROCESS_RETURN_REFUND_MODAL, { data: { returnData, onRequest } })
        .onSubmit(),
    );
    if (!this.#isConnected || !followed) return;

    const { value, response, isAnswerUnseen } = followed;
    const latest = response?.returnData ?? value?.returnData;
    const isProcessed = Boolean(response?.returnData ?? value?.processed);
    if (isProcessed && latest?.status === ReturnStatus.Completed) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloReturns_settledHeadline", "Return Settled"),
          message: localizeTerm(
            this,
            "merchelloReturns_settledMessage",
            "Return %0% has been settled and completed.",
            returnData.rmaNumber,
          ),
        },
      });
    } else if (response?.errorMessage && isAnswerUnseen) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: response.errorMessage },
      });
    }
    this._emitWarnings(latest?.warnings, localizeTerm(this, "merchelloStatus_warning", "Warning"));
    // However the window closed, part of the refund may have been made in it
    await this.#workspaceContext?.reload();
  }

  private async _handleSaveInTransit(): Promise<void> {
    if (!this._returnData || this._isSavingTransit) return;
    this._isSavingTransit = true;
    const { error } = await MerchelloApi.markReturnInTransit(this._returnData.id, {
      carrier: this._transitCarrier.trim() || null,
      trackingNumber: this._transitTracking.trim() || null,
    });
    if (!this.#isConnected) return;
    this._isSavingTransit = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this._showTransitForm = false;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloReturns_inTransitHeadline", "Marked In Transit"),
        message: localizeTerm(this, "merchelloReturns_inTransitMessage", "Return shipment tracking updated."),
      },
    });
    await this.#workspaceContext?.reload();
  }

  private async _handleConfirmCancel(): Promise<void> {
    if (!this._returnData || this._isCancelling) return;
    const trimmedReason = this._cancelReason.trim();
    if (!trimmedReason) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloReturns_cancelReasonRequiredError",
            "Please provide a cancellation reason.",
          ),
        },
      });
      return;
    }

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloReturns_cancelReturnConfirmHeadline",
            "Cancel Return %0%?",
            this._returnData.rmaNumber,
          ),
          content: localizeTerm(
            this,
            "merchelloReturns_cancelReturnConfirmContent",
            "Cancelling closes RMA %0% permanently and cannot be undone. Reason: %1%",
            this._returnData.rmaNumber,
            trimmedReason,
          ),
          confirmLabel: localizeTerm(this, "merchelloReturns_confirmCancelButton", "Confirm Cancellation"),
          color: "danger",
        },
      });

      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }

    this._isCancelling = true;
    const { data, error } = await MerchelloApi.cancelReturn(this._returnData.id, {
      reason: trimmedReason,
      ...(this._refundsNotMade.length > 0 ? { refundsNotMade: this._refundsNotMade } : {}),
    });
    if (!this.#isConnected) return;
    this._isCancelling = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      this._refundsNotMade = [];
      await this.#workspaceContext?.reload();
      return;
    }

    this._showCancelForm = false;
    this._cancelReason = "";
    this._refundsNotMade = [];
    this._emitWarnings(data?.warnings, localizeTerm(this, "merchelloStatus_warning", "Warning"));
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloReturns_cancelledHeadline", "Return Cancelled"),
        message: localizeTerm(this, "merchelloReturns_cancelledMessage", "Return has been cancelled."),
      },
    });
    await this.#workspaceContext?.reload();
  }

  private async _handleSaveStaffNotes(): Promise<void> {
    if (!this._returnData || this._isSavingNotes || !this._canWrite) return;
    this._isSavingNotes = true;
    const { error } = await MerchelloApi.updateReturnNotes(
      this._returnData.id,
      this._staffNotesDraft.trim() || null,
    );
    if (!this.#isConnected) return;
    this._isSavingNotes = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this._isEditingNotes = false;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_savedHeadline", "Saved"),
        message: localizeTerm(this, "merchelloReturns_staffNotesSaved", "Staff notes updated."),
      },
    });
    await this.#workspaceContext?.reload();
  }

  private _getReturnTypeLabel(type: ReturnType, fallback: string): string {
    switch (type) {
      case ReturnType.Refund:
        return localizeTerm(this, "merchelloReturns_typeRefundShort", "Refund");
      case ReturnType.Exchange:
        return localizeTerm(this, "merchelloReturns_typeExchange", "Exchange");
      case ReturnType.StoreCredit:
        return localizeTerm(this, "merchelloReturns_typeStoreCreditShort", "Store Credit");
      default:
        return fallback;
    }
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout>
          <div class="loading"><uui-loader></uui-loader></div>
        </umb-body-layout>
      `;
    }

    if (this._loadError || !this._returnData) {
      return html`
        <umb-body-layout>
          <div class="error-state">
            <uui-box>
              <p>${this._loadError || localizeTerm(this, "merchelloReturns_returnNotFound", "Return not found.")}</p>
              <div class="error-actions">
                ${this._loadError
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                        @click=${() => void this.#workspaceContext?.reload()}
                      >
                        ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                      </uui-button>
                    `
                  : nothing}
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloReturns_backToReturns", "Back to Returns")}
                  @click=${() => navigateToReturnsList()}
                >
                  ${localizeTerm(this, "merchelloReturns_backToReturns", "Back to Returns")}
                </uui-button>
              </div>
            </uui-box>
          </div>
        </umb-body-layout>
      `;
    }

    const ret = this._returnData;
    const backLabel = localizeTerm(this, "merchelloReturns_backToReturns", "Back to Returns");
    const giftCardsBaseHref = getGiftCardsListHref();
    const hasSeveralRefunds = (ret.refunds?.length ?? 0) > 1;
    const showRefunds = hasSeveralRefunds || (ret.refunds ?? []).some((r) => r.status !== ReturnRefundPartStatus.Refunded);
    const refundNotMadeLabel = localizeTerm(
      this,
      "merchelloReturns_confirmRefundNotMade",
      "I checked the payment gateway: the refund was not made",
    );
    const giftCardsHref = ret.giftCardId
      ? `${giftCardsBaseHref}?id=${encodeURIComponent(ret.giftCardId)}`
      : giftCardsBaseHref;

    return html`
      <umb-body-layout header-fit-height>
        <div slot="header" class="detail-header">
          <uui-button
            look="secondary"
            compact
            href=${getReturnsListHref()}
            label=${backLabel}
            title=${backLabel}
          >
            <uui-icon name="icon-arrow-left"></uui-icon>
          </uui-button>
          <div class="header-main">
            <div class="header-title-row">
              <h1>${ret.rmaNumber}</h1>
              <span class="badge ${ret.statusCssClass}">
                ${localizeStatusLabel(this, ret.statusLabel)}
              </span>
              <uui-tag look="secondary">
                ${this._getReturnTypeLabel(ret.returnType, ret.returnTypeLabel)}
              </uui-tag>
              ${ret.storeName ? html`<uui-tag look="outline">${ret.storeName}</uui-tag>` : nothing}
            </div>
            <div class="header-meta">
              <span>${localizeTerm(this, "merchelloReturns_requestedOn", "Requested %0%", formatDateTime(ret.dateRequested))}</span>
              <span>•</span>
              <a class="order-link" href=${getOrderDetailHref(ret.invoiceId)}>
                ${localizeTerm(this, "merchelloReturns_orderLinkLabel", "Order %0%", ret.invoiceNumber)}
              </a>
            </div>
          </div>
          <div class="header-actions">
            ${this._canWrite && ret.canApprove
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloReturns_approveReturnButton", "Approve Return")}
                    @click=${() => void this._openApproveModal()}
                  >
                    ${localizeTerm(this, "merchelloReturns_approveReturnButton", "Approve Return")}
                  </uui-button>
                `
              : nothing}
            ${this._canWrite && ret.canReject
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    label=${localizeTerm(this, "merchelloReturns_rejectReturnButton", "Reject Return")}
                    @click=${() => void this._openRejectModal()}
                  >
                    ${localizeTerm(this, "merchelloReturns_rejectReturnButton", "Reject Return")}
                  </uui-button>
                `
              : nothing}
            ${this._canWrite && ret.canMarkInTransit
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloReturns_markInTransitButton", "Mark In Transit")}
                    @click=${() => {
                      this._transitCarrier = ret.carrier ?? "";
                      this._transitTracking = ret.trackingNumber ?? "";
                      this._showTransitForm = !this._showTransitForm;
                      this._showCancelForm = false;
                    }}
                  >
                    ${localizeTerm(this, "merchelloReturns_markInTransitButton", "Mark In Transit")}
                  </uui-button>
                `
              : nothing}
            ${this._canWrite && ret.canReceive
              ? html`
                  <uui-button
                    look="primary"
                    label=${localizeTerm(this, "merchelloReturns_receiveInspectButton", "Receive & Inspect")}
                    @click=${() => void this._openReceiveModal()}
                  >
                    ${localizeTerm(this, "merchelloReturns_receiveInspectButton", "Receive & Inspect")}
                  </uui-button>
                `
              : nothing}
            ${this._canWrite && ret.canRestock
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloReturns_restockItemsButton", "Restock Items")}
                    @click=${() => void this._openRestockModal()}
                  >
                    ${localizeTerm(this, "merchelloReturns_restockItemsButton", "Restock Items")}
                  </uui-button>
                `
              : nothing}
            ${this._canRefund && ret.canRefund
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloReturns_settleRefundButton", "Settle / Refund")}
                    ?disabled=${this.#refundDialog.isOpen}
                    @click=${() => void this._openProcessRefundModal()}
                  >
                    ${localizeTerm(this, "merchelloReturns_settleRefundButton", "Settle / Refund")}
                  </uui-button>
                `
              : this._canWrite && !this._canRefund && ret.canRefund
                ? html`
                    <span class="permission-hint" role="note">
                      <uui-icon name="icon-lock"></uui-icon>
                      <span>
                        ${localizeTerm(
                          this,
                          "merchelloReturns_requiresRefundPermissionHint",
                          "Requires Payments.Refund permission to settle this return.",
                        )}
                      </span>
                    </span>
                  `
                : nothing}
            ${this._canWrite && ret.canCancel
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    label=${localizeTerm(this, "merchelloReturns_cancelReturnButton", "Cancel Return")}
                    @click=${() => {
                      this._showCancelForm = !this._showCancelForm;
                      this._showTransitForm = false;
                    }}
                  >
                    ${localizeTerm(this, "merchelloReturns_cancelReturnButton", "Cancel Return")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        <div class="detail-body">
          ${this._showTransitForm && this._canWrite
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloReturns_markInTransitHeadline", "Update Return Shipment Tracking")}>
                  <div class="inline-form-grid">
                    <uui-form-layout-item>
                      <uui-label slot="label" for="transit-carrier">
                        ${localizeTerm(this, "merchelloReturns_carrierLabel", "Carrier")}
                      </uui-label>
                      <uui-input
                        id="transit-carrier"
                        label=${localizeTerm(this, "merchelloReturns_returnCarrierLabel", "Return Carrier (Optional)")}
                        placeholder=${localizeTerm(this, "merchelloReturns_carrierPlaceholder", "e.g., UPS, Royal Mail, DHL")}
                        .value=${this._transitCarrier}
                        @input=${(e: Event) => (this._transitCarrier = (e.target as HTMLInputElement).value)}
                      ></uui-input>
                    </uui-form-layout-item>
                    <uui-form-layout-item>
                      <uui-label slot="label" for="transit-tracking">
                        ${localizeTerm(this, "merchelloReturns_trackingLabel", "Tracking")}
                      </uui-label>
                      <uui-input
                        id="transit-tracking"
                        label=${localizeTerm(this, "merchelloReturns_returnTrackingLabel", "Return Tracking Number (Optional)")}
                        placeholder=${localizeTerm(this, "merchelloReturns_trackingPlaceholder", "Tracking number")}
                        .value=${this._transitTracking}
                        @input=${(e: Event) => (this._transitTracking = (e.target as HTMLInputElement).value)}
                      ></uui-input>
                    </uui-form-layout-item>
                  </div>
                  <div class="inline-actions">
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                      @click=${() => (this._showTransitForm = false)}
                    >
                      ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                    </uui-button>
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(this, "merchelloCommon_save", "Save")}
                      ?disabled=${this._isSavingTransit || (!this._transitCarrier.trim() && !this._transitTracking.trim())}
                      @click=${() => void this._handleSaveInTransit()}
                    >
                      ${this._isSavingTransit
                        ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                        : localizeTerm(this, "merchelloCommon_save", "Save")}
                    </uui-button>
                  </div>
                </uui-box>
              `
            : nothing}

          ${this._showCancelForm && this._canWrite
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloReturns_cancelReturnHeadline", "Cancel Return")}>
                  <uui-form-layout-item>
                    <uui-label slot="label" for="cancel-reason" required>
                      ${localizeTerm(this, "merchelloReturns_cancellationReasonLabel", "Cancellation Reason")}
                    </uui-label>
                    <uui-input
                      id="cancel-reason"
                      label=${localizeTerm(this, "merchelloReturns_cancellationReasonLabel", "Cancellation Reason")}
                      placeholder=${localizeTerm(this, "merchelloReturns_cancellationReasonPlaceholder", "Reason for cancelling this return...")}
                      .value=${this._cancelReason}
                      @input=${(e: Event) => (this._cancelReason = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  ${ret.hasUnconfirmedRefund
                    ? html`
                        <uui-form-layout-item>
                          <p class="refund-note">${this._getUnconfirmedRefundNote()}</p>
                          ${this._canRefund
                            ? html`
                                <uui-checkbox
                                  id="cancel-refund-not-made"
                                  label=${refundNotMadeLabel}
                                  .checked=${this._refundsNotMade.length > 0}
                                  @change=${(e: Event) =>
                                    (this._refundsNotMade = (e.target as HTMLInputElement).checked
                                      ? this._getUnconfirmedRefundNumbers()
                                      : [])}
                                >
                                  ${refundNotMadeLabel}
                                </uui-checkbox>
                              `
                            : html`
                                <p class="refund-note" id="cancel-needs-refund-permission">
                                  ${localizeTerm(
                                    this,
                                    "merchelloReturns_cancelNeedsRefundPermission",
                                    "Only someone with the Payments.Refund permission can say that it was not made, and cancel this return.",
                                  )}
                                </p>
                              `}
                        </uui-form-layout-item>
                      `
                    : nothing}
                  <div class="inline-actions">
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                      @click=${() => (this._showCancelForm = false)}
                    >
                      ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                    </uui-button>
                    <uui-button
                      look="primary"
                      color="danger"
                      label=${localizeTerm(this, "merchelloReturns_confirmCancelButton", "Confirm Cancellation")}
                      ?disabled=${this._isCancelling ||
                      !this._cancelReason.trim() ||
                      (Boolean(ret.hasUnconfirmedRefund) && this._refundsNotMade.length === 0)}
                      @click=${() => void this._handleConfirmCancel()}
                    >
                      ${this._isCancelling
                        ? localizeTerm(this, "merchelloCommon_cancelling", "Cancelling...")
                        : localizeTerm(this, "merchelloReturns_confirmCancelButton", "Confirm Cancellation")}
                    </uui-button>
                  </div>
                </uui-box>
              `
            : nothing}

          <uui-box headline=${localizeTerm(this, "merchelloReturns_returnedItemsHeadline", "Returned Items")}>
            <merchello-return-line-items .items=${ret.lineItems}></merchello-return-line-items>
          </uui-box>

          <div class="detail-grid">
            <div class="main-col">
              <uui-box headline=${localizeTerm(this, "merchelloReturns_timelineHeadline", "Return Timeline")}>
                <merchello-return-timeline .returnData=${ret}></merchello-return-timeline>
              </uui-box>
            </div>

            <div class="side-col">
              <uui-box headline=${localizeTerm(this, "merchelloReturns_financialSummaryHeadline", "Financial Summary")}>
                <dl class="kv-list">
                  <div class="kv-row">
                    <dt>${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}</dt>
                    <dd>${this._getReturnTypeLabel(ret.returnType, ret.returnTypeLabel)}</dd>
                  </div>
                  <div class="kv-row">
                    <dt>${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}</dt>
                    <dd class="tabular">${ret.formattedRestockingFee}</dd>
                  </div>
                  <div class="kv-row total">
                    <dt>${localizeTerm(this, "merchelloReturns_totalRefundLabel", "Refund / Credit Total")}</dt>
                    <dd class="tabular"><strong>${ret.formattedRefundAmount}</strong></dd>
                  </div>
                  ${ret.formattedRefundAmountInStoreCurrency && ret.storeCurrencyCode !== ret.currencyCode
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_storeCurrencyEquivalent", "Store Currency")}</dt>
                          <dd class="tabular">${ret.formattedRefundAmountInStoreCurrency}</dd>
                        </div>
                      `
                    : nothing}
                  ${(ret.openRefundAmount ?? 0) > 0
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_refundedSoFar", "Refunded so far")}</dt>
                          <dd class="tabular">${ret.formattedRefundedAmount}</dd>
                        </div>
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_stillToRefund", "Still to refund")}</dt>
                          <dd class="tabular">${ret.formattedOpenRefundAmount}</dd>
                        </div>
                        ${(ret.manualAmountDue ?? 0) > 0
                          ? html`
                              <div class="kv-row">
                                <dt>${localizeTerm(this, "merchelloReturns_refundToPayByHand", "To pay by hand")}</dt>
                                <dd class="tabular">${ret.formattedManualAmountDue}</dd>
                              </div>
                            `
                          : nothing}
                      `
                    : nothing}
                  ${ret.refundTransactionId && !hasSeveralRefunds
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_refundTransactionLabel", "Refund Transaction")}</dt>
                          <dd><code>${ret.refundTransactionId}</code></dd>
                        </div>
                      `
                    : nothing}
                  ${ret.giftCardMaskedCode
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_storeCreditCardLabel", "Store Credit Card")}</dt>
                          <dd>
                            ${this._canReadDiscounts
                              ? html`
                                  <a class="order-link" href=${giftCardsHref}>
                                    <code>${ret.giftCardMaskedCode}</code>
                                  </a>
                                `
                              : html`<code>${ret.giftCardMaskedCode}</code>`}
                          </dd>
                        </div>
                      `
                    : nothing}
                  ${ret.exchangeInvoiceId
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_exchangeOrderLabel", "Exchange Order")}</dt>
                          <dd>
                            <a class="order-link" href=${getOrderDetailHref(ret.exchangeInvoiceId)}>
                              ${ret.exchangeInvoiceNumber || localizeTerm(this, "merchelloReturns_viewExchangeOrder", "View exchange order")}
                            </a>
                          </dd>
                        </div>
                      `
                    : nothing}
                </dl>
                ${ret.hasUnconfirmedRefund
                  ? html`<p class="refund-note" role="status">${this._getUnconfirmedRefundNote()}</p>`
                  : nothing}
                ${showRefunds ? html`<merchello-return-refunds .refunds=${ret.refunds}></merchello-return-refunds>` : nothing}
                ${(ret.refundedElsewhereAmount ?? 0) > 0
                  ? html`
                      <p class="refund-note">
                        ${localizeTerm(
                          this,
                          "merchelloReturns_refundedElsewhereNote",
                          "%0% was refunded on this order outside this return since it was requested.",
                          ret.formattedRefundedElsewhereAmount ?? "",
                        )}
                      </p>
                    `
                  : nothing}
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloReturns_customerAndShipmentHeadline", "Customer & Shipment")}>
                <dl class="kv-list">
                  <div class="kv-row">
                    <dt>${localizeTerm(this, "merchelloReturns_colCustomer", "Customer")}</dt>
                    <dd>
                      ${this._canReadCustomers && ret.customerId
                        ? html`
                            <a class="order-link" href=${getCustomerDetailHref(ret.customerId)}>
                              ${ret.customerName || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}
                            </a>
                          `
                        : html`
                            <span>
                              ${ret.customerName || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}
                            </span>
                          `}
                    </dd>
                  </div>
                  ${ret.customerEmail
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloCommon_email", "Email")}</dt>
                          <dd>${ret.customerEmail}</dd>
                        </div>
                      `
                    : nothing}
                  ${ret.carrier
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_carrierLabel", "Carrier")}</dt>
                          <dd>${ret.carrier}</dd>
                        </div>
                      `
                    : nothing}
                  ${ret.trackingNumber
                    ? html`
                        <div class="kv-row">
                          <dt>${localizeTerm(this, "merchelloReturns_trackingLabel", "Tracking")}</dt>
                          <dd><code>${ret.trackingNumber}</code></dd>
                        </div>
                      `
                    : nothing}
                </dl>
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloCommon_notes", "Notes")}>
                ${this._canWrite && !this._isEditingNotes
                  ? html`
                      <div slot="header-actions">
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloReturns_editStaffNotes", "Edit Staff Notes")}
                          @click=${() => {
                            this._staffNotesDraft = ret.staffNotes ?? "";
                            this._isEditingNotes = true;
                          }}
                        >
                          <uui-icon name="icon-edit"></uui-icon>
                        </uui-button>
                      </div>
                    `
                  : nothing}

                ${ret.customerNotes
                  ? html`
                      <div class="note-block">
                        <span class="note-label">${localizeTerm(this, "merchelloReturns_customerNotesLabel", "Customer Notes")}</span>
                        <p>${ret.customerNotes}</p>
                      </div>
                    `
                  : nothing}

                ${this._isEditingNotes
                  ? html`
                      <div class="note-editor">
                        <uui-form-layout-item>
                          <uui-label slot="label" for="staff-notes-input">
                            ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                          </uui-label>
                          <uui-textarea
                            id="staff-notes-input"
                            rows="4"
                            label=${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                            .value=${this._staffNotesDraft}
                            @input=${(e: Event) => (this._staffNotesDraft = (e.target as HTMLTextAreaElement).value)}
                          ></uui-textarea>
                        </uui-form-layout-item>
                        <div class="inline-actions">
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                            @click=${() => (this._isEditingNotes = false)}
                          >
                            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                          </uui-button>
                          <uui-button
                            compact
                            look="primary"
                            color="positive"
                            label=${localizeTerm(this, "merchelloCommon_save", "Save")}
                            ?disabled=${this._isSavingNotes}
                            @click=${() => void this._handleSaveStaffNotes()}
                          >
                            ${this._isSavingNotes
                              ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                              : localizeTerm(this, "merchelloCommon_save", "Save")}
                          </uui-button>
                        </div>
                      </div>
                    `
                  : ret.staffNotes
                    ? html`
                        <div class="note-block">
                          <span class="note-label">${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}</span>
                          <p>${ret.staffNotes}</p>
                        </div>
                      `
                    : !ret.customerNotes && !ret.rejectionReason && !ret.cancellationReason
                      ? html`<p class="muted-note">${localizeTerm(this, "merchelloReturns_noNotesYet", "No notes recorded.")}</p>`
                      : nothing}

                ${ret.rejectionReason
                  ? html`
                      <div class="note-block danger">
                        <span class="note-label">${localizeTerm(this, "merchelloReturns_rejectionReasonShort", "Rejection Reason")}</span>
                        <p>${ret.rejectionReason}</p>
                      </div>
                    `
                  : nothing}
                ${ret.cancellationReason
                  ? html`
                      <div class="note-block danger">
                        <span class="note-label">${localizeTerm(this, "merchelloReturns_cancellationReasonLabel", "Cancellation Reason")}</span>
                        <p>${ret.cancellationReason}</p>
                      </div>
                    `
                  : nothing}
              </uui-box>
            </div>
          </div>
        </div>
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
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
      }

      .error-state {
        padding: var(--uui-size-layout-1);
        max-width: 560px;
      }

      .error-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-3);
      }

      .permission-hint {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: 4px 10px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text-alt);
        font-size: 0.78rem;
      }

      .detail-header {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        width: 100%;
        padding: var(--uui-size-space-2) 0;
      }

      .header-main {
        flex: 1;
        min-width: 220px;
      }

      .header-title-row {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .header-title-row h1 {
        margin: 0;
        font-size: var(--uui-type-h5-size);
        font-weight: 700;
      }

      .header-meta {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .header-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .detail-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .detail-grid {
        display: grid;
        grid-template-columns: minmax(0, 1fr) minmax(280px, 340px);
        gap: var(--uui-size-space-4);
      }

      @media (max-width: 960px) {
        .detail-grid {
          grid-template-columns: 1fr;
        }
      }

      .main-col,
      .side-col {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
        min-width: 0;
      }

      .inline-form-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .inline-form-grid uui-input,
      uui-input,
      uui-textarea {
        width: 100%;
      }

      .inline-actions {
        display: flex;
        justify-content: flex-end;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-3);
      }

      .kv-list {
        margin: 0;
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .refund-note {
        margin: var(--uui-size-space-3) 0;
        font-size: 0.875rem;
      }

      .kv-row {
        display: flex;
        justify-content: space-between;
        align-items: baseline;
        gap: var(--uui-size-space-3);
        font-size: 0.875rem;
      }

      .kv-row dt {
        color: var(--uui-color-text-alt);
      }

      .kv-row dd {
        margin: 0;
        text-align: end;
        word-break: break-word;
      }

      .kv-row.total {
        padding-top: var(--uui-size-space-2);
        border-top: 1px solid var(--uui-color-border);
        font-size: 0.95rem;
      }

      .tabular {
        font-variant-numeric: tabular-nums;
      }

      .order-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-weight: 600;
      }

      .order-link:hover {
        text-decoration: underline;
      }

      .note-block {
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        margin-bottom: var(--uui-size-space-3);
      }

      .note-block:last-child {
        margin-bottom: 0;
      }

      .note-block.danger {
        border-inline-start: 3px solid var(--uui-color-danger-standalone);
      }

      .note-label {
        display: block;
        font-size: 0.75rem;
        font-weight: 600;
        text-transform: uppercase;
        letter-spacing: 0.03em;
        color: var(--uui-color-text-alt);
        margin-bottom: 4px;
      }

      .note-block p {
        margin: 0;
        font-size: 0.875rem;
        white-space: pre-wrap;
      }

      .muted-note {
        margin: 0;
        font-size: 0.85rem;
        color: var(--uui-color-text-alt);
        font-style: italic;
      }
    `,
  ];
}

export default MerchelloReturnDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-detail": MerchelloReturnDetailElement;
  }
}
