import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type {
  GenerateStatementModalData,
  GenerateStatementModalValue,
} from "@orders/modals/generate-statement-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

type PeriodOption = "last30" | "last60" | "last90" | "thisMonth" | "custom";

const STATEMENT_FORM_ID = "MerchelloGenerateStatementForm";

@customElement("merchello-generate-statement-modal")
export class MerchelloGenerateStatementModalElement extends UmbModalBaseElement<
  GenerateStatementModalData,
  GenerateStatementModalValue
> {
  @state() private _periodOption: PeriodOption = "last30";
  @state() private _customStartDate: string = "";
  @state() private _customEndDate: string = "";
  @state() private _isGenerating: boolean = false;
  @state() private _error: string | null = null;
  @state() private _omittedInvoiceCount: number = 0;

  override connectedCallback(): void {
    super.connectedCallback();
    // Set default end date to today (local date)
    this._customEndDate = this._formatLocalDate(new Date());
    // Set default start date to 30 days ago (local date)
    const thirtyDaysAgo = new Date();
    thirtyDaysAgo.setDate(thirtyDaysAgo.getDate() - 30);
    this._customStartDate = this._formatLocalDate(thirtyDaysAgo);
  }

  private _formatLocalDate(date: Date): string {
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    return `${year}-${month}-${day}`;
  }

  private _getDateRange(): { periodStart?: string; periodEnd?: string } {
    const today = new Date();
    const endDate = this._formatLocalDate(today);

    switch (this._periodOption) {
      case "last30": {
        const start = new Date();
        start.setDate(start.getDate() - 30);
        return { periodStart: this._formatLocalDate(start), periodEnd: endDate };
      }
      case "last60": {
        const start = new Date();
        start.setDate(start.getDate() - 60);
        return { periodStart: this._formatLocalDate(start), periodEnd: endDate };
      }
      case "last90": {
        const start = new Date();
        start.setDate(start.getDate() - 90);
        return { periodStart: this._formatLocalDate(start), periodEnd: endDate };
      }
      case "thisMonth": {
        const start = new Date(today.getFullYear(), today.getMonth(), 1);
        return { periodStart: this._formatLocalDate(start), periodEnd: endDate };
      }
      case "custom":
        return {
          periodStart: this._customStartDate || undefined,
          periodEnd: this._customEndDate || undefined,
        };
      default:
        return {};
    }
  }

  private async _handleGenerate(): Promise<void> {
    if (this._isGenerating) return;
    const customerId = this.data?.customerId;
    if (!customerId) return;

    // Validate custom date range
    if (this._periodOption === "custom") {
      if (!this._customStartDate || !this._customEndDate) {
        this._error = localizeTerm(
          this,
          "merchelloOrders_selectStartAndEndDatesError",
          "Please select both start and end dates for custom range",
        );
        return;
      }
      if (this._customStartDate > this._customEndDate) {
        this._error = localizeTerm(this, "merchelloOrders_startBeforeEndError", "Start date must be before end date");
        return;
      }
    }

    this._isGenerating = true;
    this._error = null;
    this._omittedInvoiceCount = 0;

    const { periodStart, periodEnd } = this._getDateRange();
    const { blob, filename, omittedInvoiceCount, error } = await MerchelloApi.downloadCustomerStatement(
      customerId,
      periodStart,
      periodEnd
    );

    if (!this.isConnected) return;
    this._isGenerating = false;

    if (error || !blob) {
      this._error =
        error?.message ?? localizeTerm(this, "merchelloOrders_failedToGenerateStatement", "Failed to generate statement");
      return;
    }

    triggerBlobDownload(blob, filename ?? "statement.pdf");

    this.value = { downloaded: true };
    if (omittedInvoiceCount) {
      // Stay open, so that staff can read what is not on the statement
      this._omittedInvoiceCount = omittedInvoiceCount;
      return;
    }

    this.modalContext?.submit();
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();
    await this._handleGenerate();
  }

  private _handleCancel(): void {
    if (this._omittedInvoiceCount > 0) {
      this.modalContext?.submit();
      return;
    }

    this.value = { downloaded: false };
    this.modalContext?.reject();
  }

  override render() {
    const customerName = this.data?.customerName ?? localizeTerm(this, "merchelloOrders_customer", "Customer");
    const currencyCode = this.data?.currencyCode;
    const cancelLabel =
      this._omittedInvoiceCount > 0
        ? localizeTerm(this, "merchelloCommon_close", "Close")
        : localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloOrders_generateStatementHeadline", "Generate Statement")}>
        <uui-form>
          <form id=${STATEMENT_FORM_ID} @submit=${this._handleSubmit}>
            <div id="main">
              ${this._error
                ? html`
                    <div class="error-banner" role="alert">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>${this._error}</span>
                    </div>
                  `
                : nothing}
              ${this._omittedInvoiceCount > 0
                ? html`
                    <div class="omitted-note" role="status">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>
                        ${localizeTerm(
                          this,
                          "merchelloOrders_statementOmittedInvoices",
                          "The statement was downloaded. Invoices that are not on it: %0%. They were placed with an email address that is not this customer's, so they may be somebody else's.",
                          this._omittedInvoiceCount,
                        )}
                      </span>
                    </div>
                  `
                : nothing}

              <p class="description">
                ${currencyCode
                  ? localizeTerm(
                      this,
                      "merchelloOrders_statementDescriptionWithCurrency",
                      "Generate a PDF statement for %0% showing all invoices, payments, and outstanding balance for the selected period (%1%).",
                      customerName,
                      currencyCode,
                    )
                  : localizeTerm(
                      this,
                      "merchelloOrders_statementDescription",
                      "Generate a PDF statement for %0% showing all invoices, payments, and outstanding balance for the selected period.",
                      customerName,
                    )}
              </p>

              <uui-box>
                <div class="form-row">
                  <uui-label>${localizeTerm(this, "merchelloOrders_statementPeriodLabel", "Statement Period")}</uui-label>
                  <div
                    class="period-options"
                    role="radiogroup"
                    aria-label=${localizeTerm(this, "merchelloOrders_statementPeriodAriaLabel", "Statement period")}
                  >
                    ${this._renderPeriodOption("last30", localizeTerm(this, "merchelloOrders_periodLast30Days", "Last 30 Days"))}
                    ${this._renderPeriodOption("last60", localizeTerm(this, "merchelloOrders_periodLast60Days", "Last 60 Days"))}
                    ${this._renderPeriodOption("last90", localizeTerm(this, "merchelloOrders_periodLast90Days", "Last 90 Days"))}
                    ${this._renderPeriodOption("thisMonth", localizeTerm(this, "merchelloOrders_periodThisMonth", "This Month"))}
                    ${this._renderPeriodOption("custom", localizeTerm(this, "merchelloOrders_periodCustomRange", "Custom Range"))}
                  </div>
                </div>

                ${this._periodOption === "custom"
                  ? html`
                      <div class="date-range">
                        <uui-form-layout-item>
                          <uui-label slot="label" for="start-date" required>
                            ${localizeTerm(this, "merchelloOrders_fromLabel", "From")}
                          </uui-label>
                          <uui-input
                            id="start-date"
                            type="date"
                            max=${this._customEndDate || ""}
                            .value=${this._customStartDate}
                            ?disabled=${this._isGenerating}
                            required
                            @input=${(e: Event) => {
                              this._customStartDate = (e.target as HTMLInputElement).value;
                              this._error = null;
                            }}
                            label=${localizeTerm(this, "merchelloOrders_startDateLabel", "Start date")}
                          ></uui-input>
                        </uui-form-layout-item>
                        <uui-form-layout-item>
                          <uui-label slot="label" for="end-date" required>
                            ${localizeTerm(this, "merchelloOrders_toLabel", "To")}
                          </uui-label>
                          <uui-input
                            id="end-date"
                            type="date"
                            min=${this._customStartDate || ""}
                            .value=${this._customEndDate}
                            ?disabled=${this._isGenerating}
                            required
                            @input=${(e: Event) => {
                              this._customEndDate = (e.target as HTMLInputElement).value;
                              this._error = null;
                            }}
                            label=${localizeTerm(this, "merchelloOrders_endDateLabel", "End date")}
                          ></uui-input>
                        </uui-form-layout-item>
                      </div>
                    `
                  : nothing}
              </uui-box>

              <div class="info-note">
                <uui-icon name="icon-info"></uui-icon>
                <span>
                  ${currencyCode
                    ? localizeTerm(
                        this,
                        "merchelloOrders_statementAgeingInfoWithCurrency",
                        "The statement includes an ageing summary showing current and overdue amounts denominated in %0% (or store currency for mixed-currency accounts).",
                        currencyCode,
                      )
                    : localizeTerm(
                        this,
                        "merchelloOrders_statementAgeingInfo",
                        "The statement includes an ageing summary showing current and overdue amounts.",
                      )}
                </span>
              </div>
            </div>
          </form>
        </uui-form>

        <uui-button
          slot="actions"
          label=${cancelLabel}
          look="secondary"
          ?disabled=${this._isGenerating}
          @click=${this._handleCancel}
        >
          ${cancelLabel}
        </uui-button>
        <uui-button
          slot="actions"
          type="submit"
          form=${STATEMENT_FORM_ID}
          label=${localizeTerm(this, "merchelloOrders_downloadStatementLabel", "Download Statement")}
          look="primary"
          color="positive"
          ?disabled=${this._isGenerating}
        >
          ${this._isGenerating
            ? html`<uui-loader-circle></uui-loader-circle> ${localizeTerm(this, "merchelloOrders_generating", "Generating...")}`
            : localizeTerm(this, "merchelloOrders_downloadPdf", "Download PDF")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  private _renderPeriodOption(value: PeriodOption, label: string) {
    const isSelected = this._periodOption === value;
    return html`
      <uui-button
        label=${label}
        look=${isSelected ? "primary" : "outline"}
        aria-pressed=${isSelected ? "true" : "false"}
        ?disabled=${this._isGenerating}
        @click=${() => {
          this._periodOption = value;
          this._error = null;
        }}
      >
        ${label}
      </uui-button>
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

    .description {
      font-size: 0.9375rem;
      line-height: 1.5;
      margin: 0;
    }

    .form-row {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .form-row label {
      font-weight: 600;
      font-size: 0.8125rem;
    }

    .period-options {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .period-options uui-button {
      flex: 0 0 auto;
    }

    .date-range {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: var(--uui-size-space-4);
    }

    .date-range uui-input {
      width: 100%;
    }

    .info-note {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-interactive) 10%, transparent);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .info-note uui-icon {
      flex-shrink: 0;
      color: var(--uui-color-interactive);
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

    .omitted-note {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-warning-standalone);
      color: var(--uui-color-warning-contrast);
      border-radius: var(--uui-border-radius);
    }

    .omitted-note uui-icon {
      flex-shrink: 0;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloGenerateStatementModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-generate-statement-modal": MerchelloGenerateStatementModalElement;
  }
}

