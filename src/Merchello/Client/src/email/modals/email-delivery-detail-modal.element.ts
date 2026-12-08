import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { EmailDeliveryDetailDto } from "@email/types/email.types.js";
import type {
  EmailDeliveryDetailModalData,
  EmailDeliveryDetailModalValue,
} from "@email/modals/email-delivery-detail-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import "@shared/components/merchello-status-badge.element.js";

@customElement("merchello-email-delivery-detail-modal")
export class MerchelloEmailDeliveryDetailModalElement extends UmbModalBaseElement<
  EmailDeliveryDetailModalData,
  EmailDeliveryDetailModalValue
> {
  @state() private _detail: EmailDeliveryDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _isRetrying = false;
  @state() private _retried = false;

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadDetail();
  }

  private async _loadDetail(): Promise<void> {
    if (!this.data?.deliveryId) {
      this._errorMessage = "No delivery ID provided.";
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getEmailDeliveryDetail(this.data.deliveryId);
    if (!this.isConnected) return;

    this._isLoading = false;
    if (error || !data) {
      this._errorMessage = error?.message || "Unable to load delivery details.";
      return;
    }

    this._detail = data;
  }

  private async _handleRetry(): Promise<void> {
    if (!this._detail || this._isRetrying || !this._detail.canRetry) return;

    this._isRetrying = true;
    const { data, error } = await MerchelloApi.retryEmailDelivery(this._detail.id);
    if (!this.isConnected) return;
    this._isRetrying = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Retry failed", message: error?.message || "Could not retry email delivery." },
      });
      return;
    }

    this._retried = true;
    this.value = { retried: true };
    this.modalContext?.setValue({ retried: true });
    this.#notificationContext?.peek("positive", {
      data: { headline: "Delivery queued", message: "Email delivery has been re-queued for sending." },
    });

    await this._loadDetail();
  }

  private _handleClose(): void {
    this.value = { retried: this._retried };
    this.modalContext?.submit();
  }

  private _formatDate(dateStr: string | null): string {
    if (!dateStr) return "—";
    const date = new Date(dateStr);
    return Number.isNaN(date.getTime()) ? dateStr : date.toLocaleString();
  }

  override render() {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <umb-body-layout headline="Email Delivery Details">
        <div id="main">
          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : this._errorMessage
              ? html`
                  <div class="error-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${this._errorMessage}</span>
                  </div>
                `
              : this._detail
                ? html`
                    <uui-box headline="Delivery Summary">
                      <div class="summary-grid">
                        <div class="summary-row">
                          <span class="label">Status</span>
                          <merchello-status-badge
                            .cssClass=${this._detail.statusCssClass}
                            .label=${this._detail.statusDisplay}>
                          </merchello-status-badge>
                        </div>
                        <div class="summary-row">
                          <span class="label">Topic</span>
                          <span class="mono">${this._detail.topic}</span>
                        </div>
                        <div class="summary-row">
                          <span class="label">Attempts</span>
                          <span class="tabular">${this._detail.attemptNumber}</span>
                        </div>
                        <div class="summary-row">
                          <span class="label">Created</span>
                          <span>${this._formatDate(this._detail.dateCreated)}</span>
                        </div>
                        <div class="summary-row">
                          <span class="label">Sent</span>
                          <span>${this._formatDate(this._detail.dateSent)}</span>
                        </div>
                        ${this._detail.nextRetryUtc
                          ? html`
                              <div class="summary-row">
                                <span class="label">Next Retry</span>
                                <span>${this._formatDate(this._detail.nextRetryUtc)}</span>
                              </div>
                            `
                          : nothing}
                        ${this._detail.durationMs > 0
                          ? html`
                              <div class="summary-row">
                                <span class="label">Duration</span>
                                <span class="tabular">${this._detail.durationMs} ms</span>
                              </div>
                            `
                          : nothing}
                      </div>
                      ${this._detail.errorMessage
                        ? html`
                            <div class="delivery-error" role="alert">
                              <strong>Error:</strong> ${this._detail.errorMessage}
                            </div>
                          `
                        : nothing}
                    </uui-box>

                    <uui-box headline="Headers">
                      <div class="summary-grid">
                        <div class="summary-row">
                          <span class="label">From</span>
                          <span>${this._detail.emailFrom || "—"}</span>
                        </div>
                        <div class="summary-row">
                          <span class="label">To</span>
                          <span>${this._detail.emailRecipients || "—"}</span>
                        </div>
                        ${this._detail.replyTo
                          ? html`
                              <div class="summary-row">
                                <span class="label">Reply-To</span>
                                <span>${this._detail.replyTo}</span>
                              </div>
                            `
                          : nothing}
                        ${this._detail.cc
                          ? html`
                              <div class="summary-row">
                                <span class="label">CC</span>
                                <span>${this._detail.cc}</span>
                              </div>
                            `
                          : nothing}
                        ${this._detail.bcc
                          ? html`
                              <div class="summary-row">
                                <span class="label">BCC</span>
                                <span>${this._detail.bcc}</span>
                              </div>
                            `
                          : nothing}
                        <div class="summary-row">
                          <span class="label">Subject</span>
                          <span class="subject">${this._detail.emailSubject || "—"}</span>
                        </div>
                        ${this._detail.attachmentNames.length > 0
                          ? html`
                              <div class="summary-row">
                                <span class="label">Attachments</span>
                                <span>${this._detail.attachmentNames.join(", ")}</span>
                              </div>
                            `
                          : nothing}
                      </div>
                    </uui-box>

                    <uui-box headline="Rendered Body">
                      ${this._detail.isBodyRedacted
                        ? html`
                            <div class="redacted-notice">
                              <uui-icon name="icon-lock"></uui-icon>
                              <span>Email body was redacted after delivery for security (sensitive token/link topic).</span>
                            </div>
                          `
                        : this._detail.emailBody
                          ? html`
                              <div class="body-frame-container">
                                <iframe sandbox="" .srcdoc=${this._detail.emailBody} title="Delivered Email Body"></iframe>
                              </div>
                            `
                          : html`<p class="empty-body">No rendered email body is stored for this delivery.</p>`}
                    </uui-box>
                  `
                : nothing}
        </div>

        <uui-button slot="actions" look="secondary" label="Close" @click=${this._handleClose}>
          Close
        </uui-button>
        ${canWriteSettings && this._detail?.canRetry
          ? html`
              <uui-button
                slot="actions"
                look="primary"
                color="positive"
                label="Retry Delivery"
                ?disabled=${this._isRetrying}
                @click=${this._handleRetry}>
                <uui-icon name="icon-refresh"></uui-icon>
                ${this._isRetrying ? "Retrying..." : "Retry Delivery"}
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

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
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

      .summary-grid {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .summary-row {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: baseline;
      }

      .label {
        min-width: 110px;
        font-weight: 600;
        color: var(--uui-color-text-alt);
        flex-shrink: 0;
      }

      .mono {
        font-family: monospace;
        font-size: var(--uui-type-small-size);
      }

      .tabular {
        font-variant-numeric: tabular-nums;
      }

      .subject {
        font-weight: 600;
        word-break: break-word;
      }

      .delivery-error {
        margin-top: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        background: color-mix(in srgb, var(--uui-color-danger) 12%, var(--uui-color-surface));
        border: 1px solid var(--uui-color-danger);
        border-radius: var(--uui-border-radius);
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
        word-break: break-word;
      }

      .redacted-notice {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .body-frame-container {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow: hidden;
        min-height: 360px;
      }

      .body-frame-container iframe {
        width: 100%;
        min-height: 360px;
        border: none;
        background: white;
      }

      .empty-body {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-style: italic;
      }
    `,
  ];
}

export default MerchelloEmailDeliveryDetailModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-email-delivery-detail-modal": MerchelloEmailDeliveryDetailModalElement;
  }
}
