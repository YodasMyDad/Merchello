import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  AbandonedCheckoutDetailModalData,
  AbandonedCheckoutDetailModalValue,
  AbandonedCheckoutDetailDto,
} from "@abandoned-checkouts/types/abandoned-checkout.types.js";
import type { EmailDeliveryDto } from "@email/types/email.types.js";
import type { AddressDto } from "@shared/types/address.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatItemCount, formatRelativeDate } from "@shared/utils/formatting.js";
import { getCustomerDetailHref, getOrderDetailHref } from "@shared/utils/navigation.js";
import "@shared/components/merchello-status-badge.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-abandoned-checkout-detail-modal")
export class MerchelloAbandonedCheckoutDetailModalElement extends UmbModalBaseElement<
  AbandonedCheckoutDetailModalData,
  AbandonedCheckoutDetailModalValue
> {
  @state() private _isLoading = true;
  @state() private _detail: AbandonedCheckoutDetailDto | null = null;
  @state() private _deliveries: EmailDeliveryDto[] = [];
  @state() private _isLoadingDeliveries = false;
  @state() private _deliveriesError: string | null = null;
  @state() private _errorMessage: string | null = null;
  @state() private _isCopyBusy = false;
  @state() private _isRegenerateBusy = false;
  @state() private _isResendBusy = false;
  @state() private _isExpireBusy = false;
  @state() private _resent = false;
  @state() private _expired = false;
  @state() private _regenerated = false;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadDetail();
  }

  private async _loadDetail(preserveScroll = false): Promise<void> {
    const checkoutId = this.data?.checkoutId;
    if (!checkoutId) {
      this._errorMessage = localizeTerm(this, "merchelloAbandoned_noCheckoutId", "No checkout ID provided");
      this._isLoading = false;
      return;
    }

    if (!preserveScroll) {
      this._isLoading = true;
    }
    this._isLoadingDeliveries = true;
    this._deliveriesError = null;

    const [detailResult, deliveriesResult] = await Promise.all([
      MerchelloApi.getAbandonedCheckoutById(checkoutId),
      MerchelloApi.getAbandonedCheckoutDeliveries(checkoutId),
    ]);

    if (!this.isConnected) return;
    this._isLoading = false;
    this._isLoadingDeliveries = false;

    if (detailResult.error) {
      this._errorMessage = detailResult.error.message;
      return;
    }

    this._errorMessage = null;

    if (detailResult.data) {
      this._detail = detailResult.data;
    }

    if (deliveriesResult.error) {
      this._deliveriesError =
        deliveriesResult.error.message ||
        localizeTerm(this, "merchelloAbandoned_deliveriesLoadError", "Unable to load recovery email history.");
      this._deliveries = [];
    } else {
      this._deliveries = Array.isArray(deliveriesResult.data) ? deliveriesResult.data : [];
    }
  }

  private _getMaxEmails(): number {
    return this._detail?.maxRecoveryEmails ?? this.data?.maxRecoveryEmails ?? 3;
  }

  private async _handleCopyLink(): Promise<void> {
    if (this._isCopyBusy || !this._detail?.recoveryLink) return;

    this._isCopyBusy = true;
    try {
      await navigator.clipboard.writeText(this._detail.recoveryLink);
      if (!this.isConnected) return;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_linkCopiedHeadline", "Recovery link copied"),
          message: localizeTerm(this, "merchelloAbandoned_detailLinkCopiedMessage", "Link copied to clipboard."),
        },
      });
    } catch {
      if (!this.isConnected) return;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(
            this,
            "merchelloAbandoned_detailCopyFailedMessage",
            "Could not copy link to clipboard.",
          ),
        },
      });
    } finally {
      if (this.isConnected) {
        this._isCopyBusy = false;
      }
    }
  }

  private async _handleRegenerateLink(): Promise<void> {
    if (this._isRegenerateBusy || !this._detail) return;

    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloAbandoned_regenerateConfirmHeadline", "Regenerate recovery link?"),
        content: localizeTerm(
          this,
          "merchelloAbandoned_regenerateConfirmMessage",
          "Generating a new recovery link immediately invalidates any links previously emailed to this customer. Continue?",
        ),
        confirmLabel: localizeTerm(this, "merchelloAbandoned_regenerateLink", "Regenerate Link"),
        color: "danger",
      },
    });

    try {
      await confirm?.onSubmit();
    } catch {
      return;
    }
    if (!this.isConnected) return;

    this._isRegenerateBusy = true;
    const { data, error } = await MerchelloApi.regenerateRecoveryLink(this._detail.id);
    if (!this.isConnected) return;
    this._isRegenerateBusy = false;

    if (error || !data?.recoveryLink) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_regenerateFailedHeadline", "Regeneration failed"),
          message:
            error?.message ||
            localizeTerm(this, "merchelloAbandoned_regenerateFailedMessage", "Failed to regenerate recovery link."),
        },
      });
      return;
    }

    this._regenerated = true;
    this._syncModalValue();

    try {
      await navigator.clipboard?.writeText(data.recoveryLink);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_regeneratedHeadline", "Recovery link regenerated"),
          message: localizeTerm(
            this,
            "merchelloAbandoned_regeneratedCopiedMessage",
            "New recovery link created and copied to your clipboard.",
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_regeneratedHeadline", "Recovery link regenerated"),
          message: localizeTerm(this, "merchelloAbandoned_regeneratedMessage", "New recovery link created."),
        },
      });
    }

    await this._loadDetail(true);
  }

  private async _handleResendEmail(): Promise<void> {
    if (this._isResendBusy || !this._detail) return;

    this._isResendBusy = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.resendRecoveryEmail(this._detail.id);
    if (!this.isConnected) return;
    this._isResendBusy = false;

    if (error || !data?.success) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_failedToSend", "Failed to send"),
          message:
            error?.message ||
            data?.message ||
            localizeTerm(this, "merchelloAbandoned_emailSendFailedMessage", "Failed to send recovery email."),
        },
      });
      return;
    }

    this._resent = true;
    this._syncModalValue();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloAbandoned_emailSent", "Email sent"),
        message:
          data.message ||
          localizeTerm(this, "merchelloAbandoned_emailSentMessage", "Recovery email sent successfully."),
      },
    });

    await this._loadDetail(true);
  }

  private async _handleExpire(): Promise<void> {
    if (this._isExpireBusy || !this._detail) return;

    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloAbandoned_expireConfirmHeadline", "Expire abandoned checkout?"),
        content: localizeTerm(
          this,
          "merchelloAbandoned_expireConfirmMessage",
          "This will stop any further automated recovery emails and invalidate the customer's recovery link. This action cannot be undone.",
        ),
        confirmLabel: localizeTerm(this, "merchelloAbandoned_expireCheckout", "Expire Checkout"),
        color: "danger",
      },
    });

    try {
      await confirm?.onSubmit();
    } catch {
      return;
    }
    if (!this.isConnected) return;

    this._isExpireBusy = true;
    const { error } = await MerchelloApi.expireAbandonedCheckout(this._detail.id);
    if (!this.isConnected) return;
    this._isExpireBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloAbandoned_expireFailedHeadline", "Expire failed"),
          message:
            error.message ||
            localizeTerm(this, "merchelloAbandoned_expireFailedMessage", "Could not expire this checkout."),
        },
      });
      return;
    }

    this._expired = true;
    this._syncModalValue();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloAbandoned_expiredHeadline", "Checkout expired"),
        message: localizeTerm(
          this,
          "merchelloAbandoned_expiredMessage",
          "Recovery emails stopped and recovery link invalidated.",
        ),
      },
    });

    await this._loadDetail(true);
  }

  private _syncModalValue(): void {
    const val: AbandonedCheckoutDetailModalValue = {
      resent: this._resent,
      expired: this._expired,
      regenerated: this._regenerated,
    };
    this.value = val;
    this.modalContext?.setValue(val);
  }

  private _handleClose(): void {
    this._syncModalValue();
    this.modalContext?.submit();
  }

  private _formatDate(dateStr: string | null): string {
    if (!dateStr) return localizeTerm(this, "merchelloAbandoned_notAvailable", "N/A");
    const date = new Date(dateStr);
    return Number.isNaN(date.getTime()) ? dateStr : date.toLocaleString(getActiveBackofficeLocale(this));
  }

  private _formatExpiryDate(dateStr: string): string {
    const target = new Date(dateStr);
    if (Number.isNaN(target.getTime())) return dateStr;

    const diffMs = target.getTime() - Date.now();
    if (diffMs <= 0) {
      return localizeTerm(
        this,
        "merchelloAbandoned_expiredRelative",
        "Expired %0%",
        formatRelativeDate(dateStr),
      );
    }

    const diffMinutes = Math.round(diffMs / 60000);
    if (diffMinutes < 60) {
      return localizeTerm(this, "merchelloAbandoned_expiresInMinutes", "Expires in %0% min", diffMinutes);
    }

    const diffHours = Math.round(diffMinutes / 60);
    if (diffHours < 48) {
      return diffHours === 1
        ? localizeTerm(this, "merchelloAbandoned_expiresInHour", "Expires in %0% hour", diffHours)
        : localizeTerm(this, "merchelloAbandoned_expiresInHours", "Expires in %0% hours", diffHours);
    }

    const diffDays = Math.round(diffHours / 24);
    return diffDays === 1
      ? localizeTerm(this, "merchelloAbandoned_expiresInDay", "Expires in %0% day", diffDays)
      : localizeTerm(this, "merchelloAbandoned_expiresInDays", "Expires in %0% days", diffDays);
  }

  private _formatAddress(address: AddressDto | null): string[] {
    if (!address) return [];
    const lines: string[] = [];
    if (address.name) lines.push(address.name);
    if (address.company) lines.push(address.company);
    if (address.addressOne) lines.push(address.addressOne);
    if (address.addressTwo) lines.push(address.addressTwo);
    const cityState = [address.townCity, address.countyState].filter(Boolean).join(", ");
    if (cityState) lines.push(cityState);
    if (address.postalCode) lines.push(address.postalCode);
    if (address.country) lines.push(address.country);
    if (address.phone) lines.push(localizeTerm(this, "merchelloAbandoned_phonePrefix", "Phone: %0%", address.phone));
    return lines;
  }

  private _canResend(): boolean {
    if (!this._detail) return false;
    const maxEmails = this._getMaxEmails();
    return (
      this._detail.status === "Abandoned" &&
      !!this._detail.customerEmail &&
      !this._detail.isUnsubscribed &&
      maxEmails > 0 &&
      this._detail.recoveryEmailsSent < maxEmails
    );
  }

  private _canRegenerateLink(): boolean {
    if (!this._detail) return false;
    return (
      (this._detail.status === "Abandoned" || this._detail.status === "Recovered") &&
      !!this._detail.basketId
    );
  }

  private _canExpire(): boolean {
    if (!this._detail) return false;
    return (
      this._detail.status === "Active" ||
      this._detail.status === "Abandoned" ||
      this._detail.status === "Recovered"
    );
  }

  private _renderLoading(): unknown {
    return html`
      <div class="loading-container">
        <uui-loader></uui-loader>
        <span>${localizeTerm(this, "merchelloAbandoned_loadingDetails", "Loading checkout details...")}</span>
      </div>
    `;
  }

  private _renderHeader(): unknown {
    if (!this._detail) return nothing;

    return html`
      <div class="header-section">
        <div class="header-row">
          <merchello-status-badge
            .cssClass=${this._detail.statusCssClass}
            .label=${this._detail.statusDisplay}
          ></merchello-status-badge>
          <span class="header-total">${this._detail.formattedTotal}</span>
          <span class="header-items">${formatItemCount(this._detail.itemCount)}</span>
          ${this._detail.isUnsubscribed
            ? html`<uui-tag color="danger" look="secondary">${localizeTerm(this, "merchelloAbandoned_unsubscribed", "Unsubscribed")}</uui-tag>`
            : this._detail.acceptsMarketing
              ? html`<uui-tag color="positive" look="secondary">${localizeTerm(this, "merchelloAbandoned_marketingOptIn", "Marketing Opt-in")}</uui-tag>`
              : nothing}
        </div>
      </div>
    `;
  }

  private _renderCustomer(): unknown {
    if (!this._detail) return nothing;
    const canReadCustomers = this.#permissions.has(MERCHELLO_PERMISSIONS.customersRead);
    const hasCustomerLink = Boolean(this._detail.customerId && canReadCustomers);
    if (!this._detail.customerEmail && !this._detail.customerName && !hasCustomerLink) return nothing;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloAbandoned_colCustomer", "Customer")}>
        <div class="info-grid">
          ${this._detail.customerName
            ? html`
                <div class="info-row">
                  <span class="info-label">${localizeTerm(this, "merchelloCommon_name", "Name")}</span>
                  <span class="info-value">
                    ${hasCustomerLink && this._detail.customerId
                      ? html`<a href=${getCustomerDetailHref(this._detail.customerId)} @click=${this._handleClose}>
                          ${this._detail.customerName}
                        </a>`
                      : this._detail.customerName}
                  </span>
                </div>
              `
            : nothing}
          ${this._detail.customerEmail
            ? html`
                <div class="info-row">
                  <span class="info-label">${localizeTerm(this, "merchelloCommon_email", "Email")}</span>
                  <span class="info-value">
                    <a href="mailto:${this._detail.customerEmail}">${this._detail.customerEmail}</a>
                  </span>
                </div>
              `
            : nothing}
          ${hasCustomerLink && this._detail.customerId
            ? html`
                <div class="info-row">
                  <span class="info-label">
                    ${localizeTerm(this, "merchelloAbandoned_customerProfile", "Customer Profile")}
                  </span>
                  <span class="info-value">
                    <a href=${getCustomerDetailHref(this._detail.customerId)} @click=${this._handleClose}>
                      ${localizeTerm(this, "merchelloAbandoned_viewCustomerProfile", "View Customer Profile")}
                    </a>
                  </span>
                </div>
              `
            : nothing}
          <div class="info-row">
            <span class="info-label">${localizeTerm(this, "merchelloAbandoned_marketingConsent", "Marketing Consent")}</span>
            <span class="info-value">
              ${this._detail.acceptsMarketing
                ? localizeTerm(this, "merchelloAbandoned_optedIn", "Opted in")
                : localizeTerm(this, "merchelloAbandoned_notOptedIn", "Not opted in")}
            </span>
          </div>
          ${this._detail.isUnsubscribed
            ? html`
                <div class="info-row">
                  <span class="info-label">${localizeTerm(this, "merchelloAbandoned_recoveryEmails", "Recovery Emails")}</span>
                  <span class="info-value unsubscribed-note">
                    ${localizeTerm(this, "merchelloAbandoned_unsubscribed", "Unsubscribed")}${this._detail.dateUnsubscribedUtc
                      ? ` (${this._formatDate(this._detail.dateUnsubscribedUtc)})`
                      : ""}
                  </span>
                </div>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderTimeline(): unknown {
    if (!this._detail) return nothing;

    const dates: { label: string; value: string | null }[] = [
      { label: localizeTerm(this, "merchelloCommon_created", "Created"), value: this._detail.dateCreated },
      { label: localizeTerm(this, "merchelloAbandoned_colLastActivity", "Last Activity"), value: this._detail.lastActivityUtc },
      { label: localizeTerm(this, "merchelloStatus_abandoned", "Abandoned"), value: this._detail.dateAbandoned },
      { label: localizeTerm(this, "merchelloStatus_recovered", "Recovered"), value: this._detail.dateRecovered },
      { label: localizeTerm(this, "merchelloStatus_converted", "Converted"), value: this._detail.dateConverted },
      { label: localizeTerm(this, "merchelloStatus_expired", "Expired"), value: this._detail.dateExpired },
    ];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloAbandoned_timeline", "Timeline")}>
        <div class="info-grid">
          ${dates
            .filter((d) => d.value)
            .map(
              (d) => html`
                <div class="info-row">
                  <span class="info-label">${d.label}</span>
                  <span class="info-value" title=${this._formatDate(d.value)}>
                    ${formatRelativeDate(d.value!)}
                  </span>
                </div>
              `,
            )}
        </div>
      </uui-box>
    `;
  }

  private _renderAddresses(): unknown {
    const billingLines = this._formatAddress(this._detail?.billingAddress ?? null);
    const shippingLines = this._formatAddress(this._detail?.shippingAddress ?? null);
    if (billingLines.length === 0 && shippingLines.length === 0) return nothing;

    return html`
      <div class="addresses-grid">
        ${billingLines.length > 0
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloAbandoned_billingAddress", "Billing Address")}>
                <div class="address-lines">
                  ${billingLines.map((line) => html`<div>${line}</div>`)}
                </div>
              </uui-box>
            `
          : nothing}
        ${shippingLines.length > 0
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloAbandoned_shippingAddress", "Shipping Address")}>
                <div class="address-lines">
                  ${shippingLines.map((line) => html`<div>${line}</div>`)}
                </div>
              </uui-box>
            `
          : nothing}
      </div>
    `;
  }

  private _renderLineItems(): unknown {
    if (!this._detail) return nothing;
    const basketItemsHeadline = localizeTerm(this, "merchelloAbandoned_basketItems", "Basket Items");

    if (this._detail.lineItems.length === 0) {
      return html`
        <uui-box headline=${basketItemsHeadline}>
          <div class="empty-items">
            ${this._detail.basketId
              ? localizeTerm(this, "merchelloAbandoned_noItemsFound", "No items found")
              : localizeTerm(this, "merchelloAbandoned_basketUnavailable", "Basket no longer available")}
          </div>
        </uui-box>
      `;
    }

    const totalLabel = localizeTerm(this, "merchelloCommon_total", "Total");

    return html`
      <uui-box headline=${basketItemsHeadline}>
        <div class="table-container">
          <uui-table>
            <uui-table-head>
              <uui-table-head-cell>${localizeTerm(this, "merchelloAbandoned_colProduct", "Product")}</uui-table-head-cell>
              <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAbandoned_colQty", "Qty")}</uui-table-head-cell>
              <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_price", "Price")}</uui-table-head-cell>
              <uui-table-head-cell class="numeric-col">${totalLabel}</uui-table-head-cell>
            </uui-table-head>
            ${this._detail.lineItems.map(
              (item) => html`
                <uui-table-row>
                  <uui-table-cell>
                    <div class="line-item-identity">
                      ${item.imageUrl
                        ? html`<img src="${item.imageUrl}" alt="${item.productRootName}" class="line-item-img" />`
                        : nothing}
                      <div class="line-item-details">
                        <span class="line-item-name">${item.productRootName || item.name}</span>
                        ${item.selectedOptions.length
                          ? html`<span class="line-item-options">
                              ${item.selectedOptions.map((o) => `${o.optionName}: ${o.valueName}`).join(", ")}
                            </span>`
                          : nothing}
                        ${item.sku ? html`<span class="line-item-sku">${item.sku}</span>` : nothing}
                      </div>
                    </div>
                  </uui-table-cell>
                  <uui-table-cell class="numeric-col">${item.quantity}</uui-table-cell>
                  <uui-table-cell class="numeric-col">${item.formattedUnitPrice}</uui-table-cell>
                  <uui-table-cell class="numeric-col">${item.formattedLineTotal}</uui-table-cell>
                </uui-table-row>
              `,
            )}
            <uui-table-row class="total-row">
              <uui-table-cell></uui-table-cell>
              <uui-table-cell></uui-table-cell>
              <uui-table-cell class="numeric-col total-label">${totalLabel}</uui-table-cell>
              <uui-table-cell class="numeric-col total-value">${this._detail.formattedTotal}</uui-table-cell>
            </uui-table-row>
          </uui-table>
        </div>
      </uui-box>
    `;
  }

  private _renderRecoveryInfo(): unknown {
    if (!this._detail) return nothing;
    const maxEmails = this._getMaxEmails();
    const canWriteOrders = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloAbandoned_recoverySection", "Recovery")}>
        <div class="info-grid">
          <div class="info-row">
            <span class="info-label">${localizeTerm(this, "merchelloAbandoned_colEmailsSent", "Emails Sent")}</span>
            <span class="info-value tabular">${this._detail.recoveryEmailsSent} / ${maxEmails}</span>
          </div>
          ${this._detail.lastRecoveryEmailSentUtc
            ? html`
                <div class="info-row">
                  <span class="info-label">${localizeTerm(this, "merchelloAbandoned_lastEmail", "Last Email")}</span>
                  <span class="info-value" title=${this._formatDate(this._detail.lastRecoveryEmailSentUtc)}>
                    ${formatRelativeDate(this._detail.lastRecoveryEmailSentUtc)}
                  </span>
                </div>
              `
            : nothing}
          ${this._detail.recoveryTokenExpiresUtc
            ? html`
                <div class="info-row">
                  <span class="info-label">${localizeTerm(this, "merchelloAbandoned_linkExpiry", "Link Expiry")}</span>
                  <span class="info-value" title=${this._formatDate(this._detail.recoveryTokenExpiresUtc)}>
                    ${this._formatExpiryDate(this._detail.recoveryTokenExpiresUtc)}
                  </span>
                </div>
              `
            : nothing}
          ${this._detail.recoveredInvoiceId
            ? html`
                <div class="info-row">
                  <span class="info-label">${localizeTerm(this, "merchelloAbandoned_convertedOrder", "Converted Order")}</span>
                  <span class="info-value">
                    <a
                      href=${getOrderDetailHref(this._detail.recoveredInvoiceId)}
                      title=${this._detail.recoveredInvoiceId}
                      @click=${this._handleClose}
                    >
                      ${localizeTerm(this, "merchelloAbandoned_viewOrder", "View Order")}
                    </a>
                  </span>
                </div>
              `
            : nothing}
        </div>

        ${canWriteOrders && (this._canRegenerateLink() || this._canExpire())
          ? html`
              <div class="recovery-actions">
                ${this._canRegenerateLink()
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${localizeTerm(this, "merchelloAbandoned_regenerateLinkLabel", "Regenerate Recovery Link")}
                        ?disabled=${this._isRegenerateBusy}
                        @click=${this._handleRegenerateLink}>
                        <uui-icon name="icon-refresh"></uui-icon>
                        ${this._isRegenerateBusy
                          ? localizeTerm(this, "merchelloAbandoned_regenerating", "Regenerating...")
                          : localizeTerm(this, "merchelloAbandoned_regenerateLink", "Regenerate Link")}
                      </uui-button>
                    `
                  : nothing}
                ${this._canExpire()
                  ? html`
                      <uui-button
                        look="secondary"
                        color="danger"
                        compact
                        label=${localizeTerm(this, "merchelloAbandoned_expireCheckout", "Expire Checkout")}
                        ?disabled=${this._isExpireBusy}
                        @click=${this._handleExpire}>
                        <uui-icon name="icon-block"></uui-icon>
                        ${this._isExpireBusy
                          ? localizeTerm(this, "merchelloAbandoned_expiring", "Expiring...")
                          : localizeTerm(this, "merchelloAbandoned_expireDismiss", "Expire / Dismiss")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  private _renderDeliveryHistory(): unknown {
    if (!this._detail) return nothing;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloAbandoned_deliveryHistoryHeadline", "Recovery Email History")}>
        ${this._isLoadingDeliveries
          ? html`<uui-loader-bar></uui-loader-bar>`
          : this._deliveriesError
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._deliveriesError}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadDetail(true)}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._deliveries.length === 0
              ? html`<div class="empty-items">
                  ${localizeTerm(
                    this,
                    "merchelloAbandoned_noDeliveries",
                    "No recovery email deliveries recorded for this checkout.",
                  )}
                </div>`
              : html`
                  <div class="table-container">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloAbandoned_colTopicSubject", "Topic / Subject")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloStatus_sent", "Sent")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._deliveries.map(
                        (delivery) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <div class="delivery-subject">
                                <strong>${delivery.emailSubject || delivery.configurationName || delivery.topic}</strong>
                                <span class="delivery-meta">${delivery.topic}</span>
                                ${delivery.errorMessage
                                  ? html`<span class="delivery-error">${delivery.errorMessage}</span>`
                                  : nothing}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <merchello-status-badge
                                .cssClass=${delivery.statusCssClass}
                                .label=${delivery.statusDisplay}
                              ></merchello-status-badge>
                            </uui-table-cell>
                            <uui-table-cell title=${this._formatDate(delivery.dateSent ?? delivery.dateCreated)}>
                              ${formatRelativeDate(delivery.dateSent ?? delivery.dateCreated)}
                            </uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  </div>
                `}
      </uui-box>
    `;
  }

  override render() {
    const canCopy =
      !!this._detail?.recoveryLink &&
      (this._detail.status === "Abandoned" || this._detail.status === "Recovered");
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloAbandoned_detailHeadline", "Abandoned Checkout")}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          ${this._isLoading
            ? this._renderLoading()
            : html`
                ${this._renderHeader()}
                ${this._renderCustomer()}
                ${this._renderTimeline()}
                ${this._renderAddresses()}
                ${this._renderLineItems()}
                ${this._renderRecoveryInfo()}
                ${this._renderDeliveryHistory()}
              `}
        </div>

        <uui-button slot="actions" type="button" label=${closeLabel} look="secondary" @click=${this._handleClose}>
          ${closeLabel}
        </uui-button>
        ${canCopy
          ? html`
              <uui-button
                slot="actions"
                type="button"
                look="secondary"
                label=${localizeTerm(this, "merchelloAbandoned_copyLinkLabel", "Copy recovery link")}
                ?disabled=${this._isCopyBusy}
                @click=${this._handleCopyLink}>
                <uui-icon name="icon-documents"></uui-icon> ${localizeTerm(this, "merchelloAbandoned_copyLink", "Copy link")}
              </uui-button>
            `
          : nothing}
        ${this._canResend() && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
          ? html`
              <uui-button
                slot="actions"
                type="button"
                look="primary"
                color="positive"
                label=${localizeTerm(this, "merchelloAbandoned_resendEmailLabel", "Resend recovery email")}
                ?disabled=${this._isResendBusy}
                @click=${this._handleResendEmail}>
                ${this._isResendBusy
                  ? html`<uui-loader-circle></uui-loader-circle> ${localizeTerm(this, "merchelloCommon_sending", "Sending...")}`
                  : html`<uui-icon name="icon-message"></uui-icon> ${localizeTerm(this, "merchelloAbandoned_resendEmail", "Resend Email")}`}
              </uui-button>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
      }

      #main {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .loading-container {
        display: flex;
        flex-direction: column;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-6);
        color: var(--uui-color-text-alt);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .header-section {
        padding: var(--uui-size-space-2) 0;
      }

      .header-row {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
      }

      .header-total {
        font-size: 1.25rem;
        font-weight: 700;
        font-variant-numeric: tabular-nums;
      }

      .header-items {
        color: var(--uui-color-text-alt);
      }

      .addresses-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .info-grid {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .info-row {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: flex-start;
      }

      .info-label {
        font-weight: 600;
        min-width: 130px;
        color: var(--uui-color-text-alt);
        flex-shrink: 0;
      }

      .info-value {
        color: var(--uui-color-text);
      }

      .info-value.tabular {
        font-variant-numeric: tabular-nums;
      }

      .unsubscribed-note {
        color: var(--uui-color-danger);
        font-weight: 500;
      }

      .info-value a {
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .info-value a:hover {
        text-decoration: underline;
      }

      .address-lines {
        display: flex;
        flex-direction: column;
        gap: 2px;
        color: var(--uui-color-text);
        line-height: 1.5;
      }

      .empty-items {
        color: var(--uui-color-text-alt);
        font-style: italic;
      }

      .line-item-identity {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .line-item-img {
        width: 40px;
        height: 40px;
        object-fit: cover;
        border-radius: var(--uui-border-radius);
        flex-shrink: 0;
      }

      .line-item-details {
        display: flex;
        flex-direction: column;
        gap: 2px;
        min-width: 0;
      }

      .line-item-name {
        font-weight: 600;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .line-item-options {
        font-size: 0.8rem;
        color: var(--uui-color-text-alt);
      }

      .line-item-sku {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        font-family: monospace;
      }

      .total-row {
        border-top: 1px solid var(--uui-color-border);
      }

      .total-label,
      .total-value {
        font-weight: 600;
      }

      .recovery-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-4);
        padding-top: var(--uui-size-space-3);
        border-top: 1px solid var(--uui-color-border);
      }

      .recovery-actions uui-button uui-icon {
        margin-inline-end: var(--uui-size-space-1);
      }

      .delivery-subject {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .delivery-meta {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        font-family: monospace;
      }

      .delivery-error {
        font-size: 0.75rem;
        color: var(--uui-color-danger);
      }
    `,
  ];
}

export default MerchelloAbandonedCheckoutDetailModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-abandoned-checkout-detail-modal": MerchelloAbandonedCheckoutDetailModalElement;
  }
}
