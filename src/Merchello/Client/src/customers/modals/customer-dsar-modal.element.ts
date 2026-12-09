import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import type { CustomerPrivacySummaryDto } from "@customers/types/customer.types.js";
import type {
  CustomerDsarModalData,
  CustomerDsarModalValue,
} from "@customers/modals/customer-dsar-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-customer-dsar-modal")
export class MerchelloCustomerDsarModalElement extends UmbModalBaseElement<
  CustomerDsarModalData,
  CustomerDsarModalValue
> {
  @state() private _summary: CustomerPrivacySummaryDto | null = null;
  @state() private _isLoading = true;
  @state() private _isDownloading = false;
  @state() private _errorMessage: string | null = null;
  @state() private _includeOperationalLogs = true;
  @state() private _includeInternalNotes = false;

  #notificationContext?: UmbNotificationContext;
  #isConnected = false;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadSummary();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadSummary(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId) {
      this._errorMessage = localizeTerm(this, "merchelloCustomers_customerIdMissing", "Customer ID is missing.");
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;
    const { data, error } = await MerchelloApi.getCustomerPrivacySummary(customerId);
    if (!this.#isConnected) return;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloCustomers_failedToLoadPrivacySummary", "Failed to load customer privacy summary.");
      this._isLoading = false;
      return;
    }

    this._summary = data;
    this._isLoading = false;
  }

  private async _handleDownload(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || this._isDownloading) return;

    this._isDownloading = true;
    this._errorMessage = null;

    const { blob, filename, error } = await MerchelloApi.downloadCustomerDsarExport(
      customerId,
      this._includeOperationalLogs,
      this._includeInternalNotes,
    );

    if (!this.#isConnected) return;
    this._isDownloading = false;

    if (error || !blob) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloCustomers_failedToDownloadDsar", "Failed to download DSAR data export.");
      return;
    }

    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = filename ?? `dsar-customer-${customerId}.json`;
    link.style.display = "none";
    link.addEventListener("click", (e) => e.stopImmediatePropagation());
    this.shadowRoot?.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_dsarDownloadedHeadline", "DSAR export downloaded"),
        message: localizeTerm(
          this,
          "merchelloCustomers_dsarDownloadedMessage",
          "The customer's portable JSON data package has been generated and downloaded.",
        ),
      },
    });

    this.value = { downloaded: true };
    this.modalContext?.submit();
  }

  private _handleClose(): void {
    this.modalContext?.reject();
  }

  override render() {
    const customer = this.data?.customer;
    const summary = this._summary;

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloCustomers_exportCustomerDataDsar", "Export customer data (DSAR)")}>
        <div id="main">
          ${this._isLoading
            ? html`<div class="loading" role="status"><uui-loader></uui-loader></div>`
            : html`
                ${this._errorMessage
                  ? html`
                      <div class="error-banner" role="alert">
                        <uui-icon name="icon-alert"></uui-icon>
                        <span>${this._errorMessage}</span>
                      </div>
                    `
                  : nothing}

                <uui-box headline=${localizeTerm(this, "merchelloCustomers_dataSubject", "Data subject")}>
                  <div class="summary-grid">
                    <div class="summary-item">
                      <span class="label">${localizeTerm(this, "merchelloCustomers_customer", "Customer")}</span>
                      <strong>${summary?.fullName || customer?.email || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</strong>
                    </div>
                    <div class="summary-item">
                      <span class="label">${localizeTerm(this, "merchelloCommon_email", "Email")}</span>
                      <span>${summary?.email || customer?.email || "—"}</span>
                    </div>
                    <div class="summary-item">
                      <span class="label">${localizeTerm(this, "merchelloCustomers_linkedUmbracoMember", "Linked Umbraco member")}</span>
                      <span>
                        ${summary?.hasLinkedMember
                          ? `${summary.linkedMember?.username || summary.linkedMember?.email || summary.linkedMemberKey}`
                          : localizeTerm(this, "merchelloCommon_none", "None")}
                      </span>
                    </div>
                    ${summary?.isAnonymized
                      ? html`
                          <div class="summary-item">
                            <span class="label">${localizeTerm(this, "merchelloCustomers_privacyStatus", "Privacy status")}</span>
                            <span class="status-chip warning">
                              ${summary.dateAnonymizedUtc
                                ? localizeTerm(
                                    this,
                                    "merchelloCustomers_anonymisedOnDate",
                                    "Anonymised on %0%",
                                    formatDateTime(summary.dateAnonymizedUtc),
                                  )
                                : localizeTerm(this, "merchelloCustomers_anonymisedBadge", "Anonymised")}
                            </span>
                          </div>
                        `
                      : nothing}
                  </div>
                </uui-box>

                ${summary
                  ? html`
                      <uui-box headline=${localizeTerm(this, "merchelloCustomers_recordsIncludedInExport", "Records included in export")}>
                        <div class="counts-grid">
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.invoiceCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_invoicesAndOrders", "Invoices & orders")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.addressCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_savedAddresses", "Saved addresses")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.savedPaymentMethodCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_savedPaymentMethods", "Saved payment methods")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.segmentMembershipCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchello_segments", "Segments")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.basketCount + summary.abandonedCheckoutCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_basketsAndCheckouts", "Baskets & checkouts")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.downloadLinkCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_digitalDownloads", "Digital downloads")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.returnCount + summary.subscriptionCount + summary.giftCardCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_returnsSubsGiftCards", "Returns, subscriptions & gift cards")}</span>
                          </div>
                          <div class="count-card">
                            <span class="count-value">${formatNumber(summary.outboundCommunicationCount)}</span>
                            <span class="count-label">${localizeTerm(this, "merchelloCustomers_outboundEmails", "Outbound emails")}</span>
                          </div>
                        </div>
                        <p class="hint security-note">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_dsarSecurityNote",
                            "Security secrets are automatically excluded: raw payment vault tokens, recovery tokens, HMAC download signatures, and webhook payloads are never exported.",
                          )}
                        </p>
                      </uui-box>
                    `
                  : nothing}

                <uui-box headline=${localizeTerm(this, "merchelloCustomers_exportOptions", "Export options")}>
                  <div class="option-list">
                    <div class="option-row">
                      <uui-checkbox
                        id="dsar-include-logs"
                        label=${localizeTerm(this, "merchelloCustomers_includeOperationalLogsLabel", "Include operational logs")}
                        .checked=${this._includeOperationalLogs}
                        @change=${(e: Event) => {
                          this._includeOperationalLogs = (e.target as HTMLInputElement).checked;
                        }}>
                        ${localizeTerm(
                          this,
                          "merchelloCustomers_includeOperationalLogsText",
                          "Include operational logs (abandoned checkouts, outbound communications, discount usages, and upsell events)",
                        )}
                      </uui-checkbox>
                    </div>

                    <div class="option-row">
                      <uui-checkbox
                        id="dsar-include-internal-notes"
                        label=${localizeTerm(this, "merchelloCustomers_includeInternalNotes", "Include internal merchant notes")}
                        .checked=${this._includeInternalNotes}
                        @change=${(e: Event) => {
                          this._includeInternalNotes = (e.target as HTMLInputElement).checked;
                        }}>
                        ${localizeTerm(this, "merchelloCustomers_includeInternalNotes", "Include internal merchant notes")}
                      </uui-checkbox>
                      <p class="hint">
                        ${localizeTerm(
                          this,
                          "merchelloCustomers_includeInternalNotesHint",
                          "Disabled by default under GDPR Art. 15(4) to avoid inadvertently disclosing third-party or internal staff notes unless reviewed and explicitly requested.",
                        )}
                      </p>
                    </div>
                  </div>
                </uui-box>
              `}
        </div>

        <uui-button
          slot="actions"
          label=${localizeTerm(this, "merchelloCommon_close", "Close")}
          look="secondary"
          ?disabled=${this._isDownloading}
          @click=${this._handleClose}>
          ${localizeTerm(this, "merchelloCommon_close", "Close")}
        </uui-button>
        <uui-button
          slot="actions"
          label=${localizeTerm(this, "merchelloCustomers_downloadJsonExport", "Download JSON export")}
          look="primary"
          color="positive"
          ?disabled=${this._isLoading || this._isDownloading || !summary}
          @click=${this._handleDownload}>
          ${this._isDownloading
            ? localizeTerm(this, "merchelloCustomers_generatingExport", "Generating export...")
            : localizeTerm(this, "merchelloCustomers_downloadJsonExport", "Download JSON export")}
        </uui-button>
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
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .summary-item {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .summary-item .label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .status-chip.warning {
        display: inline-block;
        align-self: flex-start;
        padding: 2px 8px;
        border-radius: 10px;
        font-size: 0.75rem;
        font-weight: 600;
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .counts-grid {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(150px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .count-card {
        display: flex;
        flex-direction: column;
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .count-value {
        font-size: 1.25rem;
        font-weight: 700;
        color: var(--uui-color-text);
      }

      .count-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .option-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .option-row {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .hint {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .security-note {
        margin-top: var(--uui-size-space-3);
      }
    `,
  ];
}

export default MerchelloCustomerDsarModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-dsar-modal": MerchelloCustomerDsarModalElement;
  }
}
