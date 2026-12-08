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
import { formatRelativeDate } from "@shared/utils/formatting.js";
import { getOrderDetailHref } from "@shared/utils/navigation.js";
import "@shared/components/merchello-status-badge.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";

@customElement("merchello-abandoned-checkout-detail-modal")
export class MerchelloAbandonedCheckoutDetailModalElement extends UmbModalBaseElement<
  AbandonedCheckoutDetailModalData,
  AbandonedCheckoutDetailModalValue
> {
  @state() private _isLoading = true;
  @state() private _detail: AbandonedCheckoutDetailDto | null = null;
  @state() private _deliveries: EmailDeliveryDto[] = [];
  @state() private _isLoadingDeliveries = false;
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

  private async _loadDetail(): Promise<void> {
    const checkoutId = this.data?.checkoutId;
    if (!checkoutId) {
      this._errorMessage = "No checkout ID provided";
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._isLoadingDeliveries = true;

    const [detailResult, deliveriesResult] = await Promise.all([
      MerchelloApi.getAbandonedCheckoutById(checkoutId),
      MerchelloApi.getAbandonedCheckoutDeliveries(checkoutId, 1, 20),
    ]);

    if (!this.isConnected) return;
    this._isLoading = false;
    this._isLoadingDeliveries = false;

    if (detailResult.error) {
      this._errorMessage = detailResult.error.message;
      return;
    }

    if (detailResult.data) {
      this._detail = detailResult.data;
    }

    if (deliveriesResult.data) {
      this._deliveries = deliveriesResult.data.items;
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
        data: { headline: "Recovery link copied", message: "Link copied to clipboard." },
      });
    } catch {
      if (!this.isConnected) return;
      this.#notificationContext?.peek("danger", {
        data: { headline: "Copy failed", message: "Could not copy link to clipboard." },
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
        headline: "Regenerate recovery link?",
        content:
          "Generating a new recovery link immediately invalidates any links previously emailed to this customer. Continue?",
        confirmLabel: "Regenerate Link",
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
          headline: "Regeneration failed",
          message: error?.message || "Failed to regenerate recovery link.",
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
          headline: "Recovery link regenerated",
          message: "New recovery link created and copied to your clipboard.",
        },
      });
    } catch {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: "Recovery link regenerated",
          message: "New recovery link created.",
        },
      });
    }

    await this._loadDetail();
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
          headline: "Failed to send",
          message: error?.message || data?.message || "Failed to send recovery email.",
        },
      });
      return;
    }

    this._resent = true;
    this._syncModalValue();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Email sent",
        message: data.message || "Recovery email sent successfully.",
      },
    });

    await this._loadDetail();
  }

  private async _handleExpire(): Promise<void> {
    if (this._isExpireBusy || !this._detail) return;

    const confirm = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Expire abandoned checkout?",
        content:
          "This will stop any further automated recovery emails and invalidate the customer's recovery link. This action cannot be undone.",
        confirmLabel: "Expire Checkout",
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
          headline: "Expire failed",
          message: error.message || "Could not expire this checkout.",
        },
      });
      return;
    }

    this._expired = true;
    this._syncModalValue();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Checkout expired",
        message: "Recovery emails stopped and recovery link invalidated.",
      },
    });

    await this._loadDetail();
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
    if (!dateStr) return "N/A";
    const date = new Date(dateStr);
    return Number.isNaN(date.getTime()) ? dateStr : date.toLocaleString();
  }

  private _formatExpiryDate(dateStr: string): string {
    const target = new Date(dateStr);
    if (Number.isNaN(target.getTime())) return dateStr;

    const diffMs = target.getTime() - Date.now();
    if (diffMs <= 0) {
      return `Expired ${formatRelativeDate(dateStr)}`;
    }

    const diffMinutes = Math.round(diffMs / 60000);
    if (diffMinutes < 60) {
      return `Expires in ${diffMinutes} min`;
    }

    const diffHours = Math.round(diffMinutes / 60);
    if (diffHours < 48) {
      return `Expires in ${diffHours} hour${diffHours === 1 ? "" : "s"}`;
    }

    const diffDays = Math.round(diffHours / 24);
    return `Expires in ${diffDays} day${diffDays === 1 ? "" : "s"}`;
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
    if (address.phone) lines.push(`Phone: ${address.phone}`);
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
        <span>Loading checkout details...</span>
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
          <span class="header-items">${this._detail.itemCount} item${this._detail.itemCount !== 1 ? "s" : ""}</span>
          ${this._detail.isUnsubscribed
            ? html`<uui-tag color="danger" look="secondary">Unsubscribed</uui-tag>`
            : this._detail.acceptsMarketing
              ? html`<uui-tag color="positive" look="secondary">Marketing Opt-in</uui-tag>`
              : nothing}
        </div>
      </div>
    `;
  }

  private _renderCustomer(): unknown {
    if (!this._detail) return nothing;
    if (!this._detail.customerEmail && !this._detail.customerName) return nothing;

    return html`
      <uui-box headline="Customer">
        <div class="info-grid">
          ${this._detail.customerName
            ? html`
                <div class="info-row">
                  <span class="info-label">Name</span>
                  <span class="info-value">${this._detail.customerName}</span>
                </div>
              `
            : nothing}
          ${this._detail.customerEmail
            ? html`
                <div class="info-row">
                  <span class="info-label">Email</span>
                  <span class="info-value">
                    <a href="mailto:${this._detail.customerEmail}">${this._detail.customerEmail}</a>
                  </span>
                </div>
              `
            : nothing}
          <div class="info-row">
            <span class="info-label">Marketing Consent</span>
            <span class="info-value">${this._detail.acceptsMarketing ? "Opted in" : "Not opted in"}</span>
          </div>
          ${this._detail.isUnsubscribed
            ? html`
                <div class="info-row">
                  <span class="info-label">Recovery Emails</span>
                  <span class="info-value unsubscribed-note">
                    Unsubscribed${this._detail.dateUnsubscribedUtc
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
      { label: "Created", value: this._detail.dateCreated },
      { label: "Last Activity", value: this._detail.lastActivityUtc },
      { label: "Abandoned", value: this._detail.dateAbandoned },
      { label: "Recovered", value: this._detail.dateRecovered },
      { label: "Converted", value: this._detail.dateConverted },
      { label: "Expired", value: this._detail.dateExpired },
    ];

    return html`
      <uui-box headline="Timeline">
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
              <uui-box headline="Billing Address">
                <div class="address-lines">
                  ${billingLines.map((line) => html`<div>${line}</div>`)}
                </div>
              </uui-box>
            `
          : nothing}
        ${shippingLines.length > 0
          ? html`
              <uui-box headline="Shipping Address">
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

    if (this._detail.lineItems.length === 0) {
      return html`
        <uui-box headline="Basket Items">
          <div class="empty-items">
            ${this._detail.basketId ? "No items found" : "Basket no longer available"}
          </div>
        </uui-box>
      `;
    }

    return html`
      <uui-box headline="Basket Items">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell>Product</uui-table-head-cell>
            <uui-table-head-cell class="num-col">Qty</uui-table-head-cell>
            <uui-table-head-cell class="num-col">Price</uui-table-head-cell>
            <uui-table-head-cell class="num-col">Total</uui-table-head-cell>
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
                <uui-table-cell class="num-col">${item.quantity}</uui-table-cell>
                <uui-table-cell class="num-col">${item.formattedUnitPrice}</uui-table-cell>
                <uui-table-cell class="num-col">${item.formattedLineTotal}</uui-table-cell>
              </uui-table-row>
            `,
          )}
          <uui-table-row class="total-row">
            <uui-table-cell></uui-table-cell>
            <uui-table-cell></uui-table-cell>
            <uui-table-cell class="num-col total-label">Total</uui-table-cell>
            <uui-table-cell class="num-col total-value">${this._detail.formattedTotal}</uui-table-cell>
          </uui-table-row>
        </uui-table>
      </uui-box>
    `;
  }

  private _renderRecoveryInfo(): unknown {
    if (!this._detail) return nothing;
    const maxEmails = this._getMaxEmails();
    const canWriteOrders = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);

    return html`
      <uui-box headline="Recovery">
        <div class="info-grid">
          <div class="info-row">
            <span class="info-label">Emails Sent</span>
            <span class="info-value tabular">${this._detail.recoveryEmailsSent} / ${maxEmails}</span>
          </div>
          ${this._detail.lastRecoveryEmailSentUtc
            ? html`
                <div class="info-row">
                  <span class="info-label">Last Email</span>
                  <span class="info-value" title=${this._formatDate(this._detail.lastRecoveryEmailSentUtc)}>
                    ${formatRelativeDate(this._detail.lastRecoveryEmailSentUtc)}
                  </span>
                </div>
              `
            : nothing}
          ${this._detail.recoveryTokenExpiresUtc
            ? html`
                <div class="info-row">
                  <span class="info-label">Link Expiry</span>
                  <span class="info-value" title=${this._formatDate(this._detail.recoveryTokenExpiresUtc)}>
                    ${this._formatExpiryDate(this._detail.recoveryTokenExpiresUtc)}
                  </span>
                </div>
              `
            : nothing}
          ${this._detail.recoveredInvoiceId
            ? html`
                <div class="info-row">
                  <span class="info-label">Converted Order</span>
                  <span class="info-value">
                    <a
                      href=${getOrderDetailHref(this._detail.recoveredInvoiceId)}
                      title=${this._detail.recoveredInvoiceId}
                      @click=${this._handleClose}
                    >
                      View Order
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
                        label="Regenerate Recovery Link"
                        ?disabled=${this._isRegenerateBusy}
                        @click=${this._handleRegenerateLink}>
                        <uui-icon name="icon-refresh"></uui-icon>
                        ${this._isRegenerateBusy ? "Regenerating..." : "Regenerate Link"}
                      </uui-button>
                    `
                  : nothing}
                ${this._canExpire()
                  ? html`
                      <uui-button
                        look="secondary"
                        color="danger"
                        compact
                        label="Expire Checkout"
                        ?disabled=${this._isExpireBusy}
                        @click=${this._handleExpire}>
                        <uui-icon name="icon-block"></uui-icon>
                        ${this._isExpireBusy ? "Expiring..." : "Expire / Dismiss"}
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
      <uui-box headline="Recovery Email History">
        ${this._isLoadingDeliveries
          ? html`<uui-loader-bar></uui-loader-bar>`
          : this._deliveries.length === 0
            ? html`<div class="empty-items">No recovery email deliveries recorded for this checkout.</div>`
            : html`
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Topic / Subject</uui-table-head-cell>
                    <uui-table-head-cell>Status</uui-table-head-cell>
                    <uui-table-head-cell>Sent</uui-table-head-cell>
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
              `}
      </uui-box>
    `;
  }

  override render() {
    const canCopy =
      !!this._detail?.recoveryLink &&
      (this._detail.status === "Abandoned" || this._detail.status === "Recovered");

    return html`
      <umb-body-layout headline="Abandoned Checkout">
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

        <uui-button slot="actions" type="button" label="Close" look="secondary" @click=${this._handleClose}>
          Close
        </uui-button>
        ${canCopy
          ? html`
              <uui-button
                slot="actions"
                type="button"
                look="secondary"
                label="Copy Recovery Link"
                ?disabled=${this._isCopyBusy}
                @click=${this._handleCopyLink}>
                <uui-icon name="icon-documents"></uui-icon> Copy Link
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
                label="Resend Recovery Email"
                ?disabled=${this._isResendBusy}
                @click=${this._handleResendEmail}>
                ${this._isResendBusy
                  ? html`<uui-loader-circle></uui-loader-circle> Sending...`
                  : html`<uui-icon name="icon-message"></uui-icon> Resend Email`}
              </uui-button>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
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

      .info-value.tabular,
      .num-col {
        font-variant-numeric: tabular-nums;
      }

      .num-col {
        text-align: right;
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
        margin-right: var(--uui-size-space-1);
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
