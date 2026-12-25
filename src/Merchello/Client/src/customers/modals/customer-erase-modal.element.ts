import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import type {
  CustomerErasureResultDto,
  CustomerPrivacySummaryDto,
} from "@customers/types/customer.types.js";
import type {
  CustomerEraseModalData,
  CustomerEraseModalValue,
} from "@customers/modals/customer-erase-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const ANONYMISED_EMAIL_SLOT = "\uE000";

@customElement("merchello-customer-erase-modal")
export class MerchelloCustomerEraseModalElement extends UmbModalBaseElement<
  CustomerEraseModalData,
  CustomerEraseModalValue
> {
  @state() private _summary: CustomerPrivacySummaryDto | null = null;
  @state() private _result: CustomerErasureResultDto | null = null;
  @state() private _isLoading = true;
  @state() private _isSubmitting = false;
  @state() private _errorMessage: string | null = null;
  @state() private _reason = "";
  @state() private _confirmationEmail = "";
  @state() private _deleteLinkedMember = false;
  @state() private _allowEraseWithOpenOrders = false;
  @state() private _scrubInvoiceStaffNotes = true;

  #isConnected = false;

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

  private get _expectedEmail(): string {
    return (this._summary?.email ?? this.data?.customer?.email ?? "").trim();
  }

  private get _isEmailConfirmed(): boolean {
    if (!this._expectedEmail) return false;
    return this._confirmationEmail.trim().toLowerCase() === this._expectedEmail.toLowerCase();
  }

  private get _hasHardErasureBlocker(): boolean {
    const summary = this._summary;
    if (!summary) return true;
    return summary.isAnonymized || summary.activeSubscriptionCount > 0;
  }

  private get _canExecuteErase(): boolean {
    const summary = this._summary;
    if (!summary || this._isLoading || this._isSubmitting || this._hasHardErasureBlocker) {
      return false;
    }

    if ((summary.openOrderCount > 0 || summary.unansweredPaymentInvoiceNumbers?.length) && !this._allowEraseWithOpenOrders) {
      return false;
    }

    return Boolean(this._reason.trim()) && this._isEmailConfirmed;
  }

  private async _handleErase(): Promise<void> {
    const customerId = this.data?.customer?.id;
    if (!customerId || !this._canExecuteErase) return;

    this._isSubmitting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.eraseCustomer(customerId, {
      reason: this._reason.trim(),
      confirmationEmail: this._confirmationEmail.trim(),
      deleteLinkedMember: this._deleteLinkedMember,
      allowEraseWithOpenOrders: this._allowEraseWithOpenOrders,
      scrubInvoiceStaffNotes: this._scrubInvoiceStaffNotes,
    });

    if (!this.#isConnected) return;
    this._isSubmitting = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloCustomers_failedToAnonymiseCustomer", "Failed to anonymise customer.");
      return;
    }

    this._result = data;
  }

  private _handleDone(): void {
    this.value = { isErased: true, result: this._result ?? undefined };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _renderErasureCompleteDescription(result: CustomerErasureResultDto): unknown {
    const template = localizeTerm(
      this,
      "merchelloCustomers_erasureCompleteDescription",
      "Pseudonymised as %0% on %1%. Financial totals, tax jurisdictions, and accounting records remain intact.",
      ANONYMISED_EMAIL_SLOT,
      formatDateTime(result.anonymizedAtUtc),
    );
    const parts = template.split(ANONYMISED_EMAIL_SLOT);
    if (parts.length !== 2) {
      return template;
    }
    return html`${parts[0]}<code>${result.anonymizedEmail}</code>${parts[1]}`;
  }

  private _renderPostErasureSummary(result: CustomerErasureResultDto): unknown {
    return html`
      <div class="success-banner" role="status">
        <uui-icon name="icon-check"></uui-icon>
        <div>
          <strong>${localizeTerm(this, "merchelloCustomers_customerPiiAnonymised", "Customer PII anonymised")}</strong>
          <div>${this._renderErasureCompleteDescription(result)}</div>
        </div>
      </div>

      ${result.warnings.length > 0
        ? html`
            <div class="warning-banner" role="status">
              <uui-icon name="icon-alert"></uui-icon>
              <div>
                <strong>${localizeTerm(this, "merchelloCustomers_warnings", "Warnings")}</strong>
                <ul>
                  ${result.warnings.map((w) => html`<li>${w}</li>`)}
                </ul>
              </div>
            </div>
          `
        : nothing}

      <uui-box headline=${localizeTerm(this, "merchelloCustomers_erasureComplianceSummary", "Erasure compliance summary")}>
        <div class="counts-grid">
          <div class="count-card">
            <span class="count-value">${formatNumber(result.invoicesPreservedAndScrubbed)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_invoicesScrubbedPreserved", "Invoices scrubbed (totals preserved)")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">${formatNumber(result.shipmentsScrubbed)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_shipmentsScrubbed", "Shipments scrubbed")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">${formatNumber(result.paymentsScrubbed)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_paymentsScrubbed", "Payments scrubbed")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">${formatNumber(result.addressesDeleted)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_addressesDeleted", "Addresses deleted")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">${formatNumber(result.savedPaymentMethodsRevoked)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_paymentVaultMethodsRevoked", "Payment vault methods revoked")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">${formatNumber(result.outboundDeliveriesScrubbed)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_outboundDeliveriesScrubbed", "Outbound deliveries scrubbed")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">${formatNumber(result.basketsDeleted + result.abandonedCheckoutsScrubbed)}</span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_basketsCheckoutsCleaned", "Baskets & checkouts cleaned")}</span>
          </div>
          <div class="count-card">
            <span class="count-value">
              ${result.linkedMemberDeleted
                ? localizeTerm(this, "merchelloCommon_yes", "Yes")
                : localizeTerm(this, "merchelloCommon_no", "No")}
            </span>
            <span class="count-label">${localizeTerm(this, "merchelloCustomers_linkedMemberDeleted", "Linked member deleted")}</span>
          </div>
        </div>
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloCustomers_externalSubProcessorChecklist", "External sub-processor checklist (GDPR Art. 19)")}>
        ${result.externalProcessorChecklist.length === 0
          ? html`
              <p class="hint">
                ${localizeTerm(
                  this,
                  "merchelloCustomers_noExternalSubProcessors",
                  "No external payment, tax, or 3PL sub-processor references were found for this customer.",
                )}
              </p>
            `
          : html`
              <p class="hint">
                ${localizeTerm(
                  this,
                  "merchelloCustomers_externalSubProcessorHint",
                  "Notify or erase matching customer records in the following external sub-processors if required by your data retention policy:",
                )}
              </p>
              <div class="table-container">
                <uui-table class="checklist-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_category", "Category")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_provider", "Provider")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_reference", "Reference")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_actionRequired", "Action required")}</uui-table-head-cell>
                  </uui-table-head>
                  ${result.externalProcessorChecklist.map(
                    (item) => html`
                      <uui-table-row>
                        <uui-table-cell>${item.category}</uui-table-cell>
                        <uui-table-cell>${item.provider}</uui-table-cell>
                        <uui-table-cell><code>${item.externalReference}</code></uui-table-cell>
                        <uui-table-cell>${item.actionRequired}</uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>
    `;
  }

  /** Unfinished business like an open order, so the same override allows it */
  private _renderUnansweredPayments(summary: CustomerPrivacySummaryDto): unknown {
    const invoiceNumbers = summary.unansweredPaymentInvoiceNumbers ?? [];
    if (invoiceNumbers.length === 0) return nothing;

    const acknowledge = localizeTerm(
      this,
      "merchelloCustomers_acknowledgeUnansweredPayments",
      "I understand, and authorise erasing the personal data now",
    );
    return html`
      <div class="warning-banner" role="status">
        <uui-icon name="icon-alert"></uui-icon>
        <div>
          <p>
            ${localizeTerm(
              this,
              "merchelloCustomers_unansweredPaymentsWarning",
              "Invoices: %0%. The payment provider has not said what became of a payment, capture or refund. Settle it first: after erasure you can't see whose it was.",
              invoiceNumbers.join(", "),
            )}
          </p>
          ${summary.openOrderCount > 0
            ? nothing
            : html`<uui-checkbox
                id="erase-allow-unanswered-payments"
                label=${acknowledge}
                .checked=${this._allowEraseWithOpenOrders}
                @change=${(e: Event) => {
                  this._allowEraseWithOpenOrders = (e.target as HTMLInputElement).checked;
                }}>
                ${acknowledge}
              </uui-checkbox>`}
        </div>
      </div>
    `;
  }

  override render() {
    const summary = this._summary;
    const result = this._result;

    return html`
      <umb-body-layout
        headline=${result
          ? localizeTerm(this, "merchelloCustomers_erasureComplete", "Erasure complete")
          : localizeTerm(this, "merchelloCustomers_anonymiseEraseModalHeadline", "Anonymise / Erase customer PII (GDPR)")}>
        <div id="main">
          ${this._isLoading
            ? html`<div class="loading" role="status"><uui-loader></uui-loader></div>`
            : result
              ? this._renderPostErasureSummary(result)
              : html`
                  ${this._errorMessage
                    ? html`
                        <div class="error-banner" role="alert">
                          <uui-icon name="icon-alert"></uui-icon>
                          <span>${this._errorMessage}</span>
                        </div>
                      `
                    : nothing}

                  <div class="warning-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <div>
                      <strong>${localizeTerm(this, "merchelloCustomers_permanentIrreversibleErasure", "Permanent, irreversible PII erasure")}</strong>
                      <p>
                        ${localizeTerm(
                          this,
                          "merchelloCustomers_permanentErasureDescription",
                          "This scrubs all personal data across the customer profile, addresses, invoices, shipments, payments, baskets, abandoned checkouts, download links, and outbound communications while preserving financial totals, multi-currency rates, and tax jurisdiction codes for statutory accounting.",
                        )}
                      </p>
                    </div>
                  </div>

                  ${summary && this._hasHardErasureBlocker
                    ? html`
                        <div class="error-banner" role="alert">
                          <uui-icon name="icon-alert"></uui-icon>
                          <div>
                            <strong>${localizeTerm(this, "merchelloCustomers_erasureBlocked", "Erasure blocked")}</strong>
                            <ul>
                              ${summary.erasureBlockers.map((blocker) => html`<li>${blocker}</li>`)}
                            </ul>
                          </div>
                        </div>
                      `
                    : nothing}

                  ${summary
                    ? html`
                        <uui-box headline=${localizeTerm(this, "merchelloCustomers_affectedDataFootprint", "Affected data footprint")}>
                          <div class="counts-grid">
                            <div class="count-card">
                              <span class="count-value">${formatNumber(summary.invoiceCount)}</span>
                              <span class="count-label">${localizeTerm(this, "merchelloCustomers_invoicesScrubbed", "Invoices (scrubbed)")}</span>
                            </div>
                            <div class="count-card">
                              <span class="count-value">${formatNumber(summary.addressCount)}</span>
                              <span class="count-label">${localizeTerm(this, "merchelloCustomers_addressesDeletedParen", "Addresses (deleted)")}</span>
                            </div>
                            <div class="count-card">
                              <span class="count-value">${formatNumber(summary.savedPaymentMethodCount)}</span>
                              <span class="count-label">${localizeTerm(this, "merchelloCustomers_vaultMethodsRevoked", "Vault methods (revoked)")}</span>
                            </div>
                            <div class="count-card">
                              <span class="count-value">${formatNumber(summary.outboundCommunicationCount)}</span>
                              <span class="count-label">${localizeTerm(this, "merchelloCustomers_emailsScrubbed", "Emails (scrubbed)")}</span>
                            </div>
                            <div class="count-card">
                              <span class="count-value">${formatNumber(summary.downloadLinkCount)}</span>
                              <span class="count-label">${localizeTerm(this, "merchelloCustomers_downloadLinksDeleted", "Download links (deleted)")}</span>
                            </div>
                            <div class="count-card">
                              <span class="count-value">${formatNumber(summary.openOrderCount)}</span>
                              <span class="count-label">${localizeTerm(this, "merchelloCustomers_openInFlightOrders", "Open / in-flight orders")}</span>
                            </div>
                          </div>
                        </uui-box>
                      `
                    : nothing}

                  ${summary && !this._hasHardErasureBlocker
                    ? html`
                        <uui-box headline=${localizeTerm(this, "merchelloCustomers_erasureOptionsAndConfirmation", "Erasure options & confirmation")}>
                          <div class="form-stack">
                            ${summary.openOrderCount > 0
                              ? html`
                                  <div class="warning-banner" role="status">
                                    <uui-icon name="icon-alert"></uui-icon>
                                    <div>
                                      <strong>
                                        ${summary.openOrderCount === 1
                                          ? localizeTerm(
                                              this,
                                              "merchelloCustomers_openOrdersInFlightSingular",
                                              "%0% open order in flight",
                                              summary.openOrderCount,
                                            )
                                          : localizeTerm(
                                              this,
                                              "merchelloCustomers_openOrdersInFlightPlural",
                                              "%0% open orders in flight",
                                              summary.openOrderCount,
                                            )}
                                      </strong>
                                      <p>
                                        ${localizeTerm(
                                          this,
                                          "merchelloCustomers_openOrdersWarning",
                                          "Invoices: %0%. Scrubbing shipping details before fulfilment completes may prevent delivery.",
                                          summary.openOrderInvoiceNumbers.join(", ") ||
                                            localizeTerm(this, "merchelloCustomers_openOrdersPresent", "Open orders present"),
                                        )}
                                      </p>
                                      <uui-checkbox
                                        id="erase-allow-open-orders"
                                        label=${localizeTerm(
                                          this,
                                          "merchelloCustomers_acknowledgeOpenOrdersLabel",
                                          "Acknowledge open orders and proceed with erasure",
                                        )}
                                        .checked=${this._allowEraseWithOpenOrders}
                                        @change=${(e: Event) => {
                                          this._allowEraseWithOpenOrders = (e.target as HTMLInputElement).checked;
                                        }}>
                                        ${localizeTerm(
                                          this,
                                          "merchelloCustomers_acknowledgeOpenOrdersText",
                                          "I understand open orders are in flight and explicitly authorise erasing PII now",
                                        )}
                                      </uui-checkbox>
                                    </div>
                                  </div>
                                `
                              : nothing}

                            ${this._renderUnansweredPayments(summary)}

                            ${summary.hasLinkedMember
                              ? html`
                                  <div class="option-row">
                                    <uui-checkbox
                                      id="erase-delete-member"
                                      label=${localizeTerm(
                                        this,
                                        "merchelloCustomers_deleteLinkedMemberLabel",
                                        "Also permanently delete linked Umbraco member account",
                                      )}
                                      .checked=${this._deleteLinkedMember}
                                      @change=${(e: Event) => {
                                        this._deleteLinkedMember = (e.target as HTMLInputElement).checked;
                                      }}>
                                      ${localizeTerm(
                                        this,
                                        "merchelloCustomers_deleteLinkedMemberText",
                                        "Also permanently delete linked Umbraco member account (%0%)",
                                        summary.linkedMember?.username ||
                                          summary.linkedMember?.email ||
                                          localizeTerm(
                                            this,
                                            "merchelloCustomers_linkedUmbracoMemberFallback",
                                            "linked account",
                                          ),
                                      )}
                                    </uui-checkbox>
                                    <p class="hint">
                                      ${localizeTerm(
                                        this,
                                        "merchelloCustomers_deleteLinkedMemberHint",
                                        "Leave unchecked if the Umbraco member is shared with non-commerce areas of the site. The customer's MemberKey link is always cleared.",
                                      )}
                                    </p>
                                  </div>
                                `
                              : nothing}

                            <div class="option-row">
                              <uui-checkbox
                                id="erase-scrub-notes"
                                label=${localizeTerm(
                                  this,
                                  "merchelloCustomers_redactStaffNotes",
                                  "Redact non-system invoice and order staff notes",
                                )}
                                .checked=${this._scrubInvoiceStaffNotes}
                                @change=${(e: Event) => {
                                  this._scrubInvoiceStaffNotes = (e.target as HTMLInputElement).checked;
                                }}>
                                ${localizeTerm(
                                  this,
                                  "merchelloCustomers_redactStaffNotes",
                                  "Redact non-system invoice and order staff notes",
                                )}
                              </uui-checkbox>
                            </div>

                            <uui-form-layout-item>
                              <uui-label slot="label" for="erase-reason" required>
                                ${localizeTerm(this, "merchelloCustomers_reasonReference", "Reason / Reference")}
                              </uui-label>
                              <uui-textarea
                                id="erase-reason"
                                label=${localizeTerm(this, "merchelloCustomers_reasonForErasureLabel", "Reason for GDPR erasure")}
                                rows="3"
                                maxlength="500"
                                required
                                .value=${this._reason}
                                placeholder=${localizeTerm(
                                  this,
                                  "merchelloCustomers_erasureReasonPlaceholder",
                                  "e.g., GDPR Art. 17 customer erasure request #4821",
                                )}
                                @input=${(e: Event) => {
                                  this._reason = (e.target as HTMLTextAreaElement).value;
                                  this._errorMessage = null;
                                }}>
                              </uui-textarea>
                              <div slot="description" class="hint">
                                ${localizeTerm(
                                  this,
                                  "merchelloCustomers_erasureReasonHint",
                                  "Recorded in the zero-PII compliance audit trail (do not include the customer's personal data here).",
                                )}
                              </div>
                            </uui-form-layout-item>

                            <uui-form-layout-item>
                              <uui-label slot="label" for="erase-confirm-email" required>
                                ${localizeTerm(
                                  this,
                                  "merchelloCustomers_confirmCustomerEmail",
                                  "Confirm customer email (%0%)",
                                  this._expectedEmail,
                                )}
                              </uui-label>
                              <uui-input
                                id="erase-confirm-email"
                                type="email"
                                label=${localizeTerm(
                                  this,
                                  "merchelloCustomers_confirmEmailLabel",
                                  "Type customer email to confirm erasure",
                                )}
                                .value=${this._confirmationEmail}
                                placeholder=${this._expectedEmail}
                                @input=${(e: Event) => {
                                  this._confirmationEmail = (e.target as HTMLInputElement).value;
                                  this._errorMessage = null;
                                }}>
                              </uui-input>
                              <div slot="description" class="hint">
                                ${localizeTerm(
                                  this,
                                  "merchelloCustomers_confirmEmailHint",
                                  "Type the customer's current email address exactly to enable erasure.",
                                )}
                              </div>
                            </uui-form-layout-item>
                          </div>
                        </uui-box>
                      `
                    : nothing}
                `}
        </div>

        ${result
          ? html`
              <uui-button
                slot="actions"
                label=${localizeTerm(this, "merchelloCommon_done", "Done")}
                look="primary"
                color="positive"
                @click=${this._handleDone}>
                ${localizeTerm(this, "merchelloCommon_done", "Done")}
              </uui-button>
            `
          : html`
              <uui-button
                slot="actions"
                label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                look="secondary"
                ?disabled=${this._isSubmitting}
                @click=${this._handleCancel}>
                ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
              </uui-button>
              <uui-button
                slot="actions"
                label=${localizeTerm(this, "merchelloCustomers_anonymiseAndErasePii", "Anonymise & erase PII")}
                look="primary"
                color="danger"
                ?disabled=${!this._canExecuteErase}
                @click=${this._handleErase}>
                ${this._isSubmitting
                  ? localizeTerm(this, "merchelloCustomers_anonymising", "Anonymising...")
                  : localizeTerm(this, "merchelloCustomers_anonymiseAndErasePii", "Anonymise & erase PII")}
              </uui-button>
            `}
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

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner,
      .warning-banner,
      .success-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .error-banner {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .warning-banner {
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      }

      .warning-banner uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .success-banner {
        background: color-mix(in srgb, var(--uui-color-positive) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border: 1px solid var(--uui-color-positive);
        border-inline-start: 4px solid var(--uui-color-positive);
      }

      .success-banner uui-icon {
        color: var(--uui-color-positive);
        flex-shrink: 0;
      }

      .warning-banner p,
      .error-banner ul,
      .warning-banner ul {
        margin: var(--uui-size-space-1) 0 0 0;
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
      }

      .count-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .form-stack {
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

      uui-input,
      uui-textarea {
        width: 100%;
      }

      .checklist-table {
        width: 100%;
        margin-top: var(--uui-size-space-2);
      }
    `,
  ];
}

export default MerchelloCustomerEraseModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-erase-modal": MerchelloCustomerEraseModalElement;
  }
}
