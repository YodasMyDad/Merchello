import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatDateTime } from "@shared/utils/formatting.js";
import { PaymentLinkHoldReason } from "@payment-providers/types/payment-providers.types.js";
import type {
  LivePaymentLinkDto,
  PaymentLinkHoldDto,
  PaymentLinkInfoDto,
  PaymentLinkProviderDto,
} from "@payment-providers/types/payment-providers.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Payment link panel for generating and managing shareable payment links.
 */
@customElement("merchello-payment-link-panel")
export class MerchelloPaymentLinkPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) invoiceId: string = "";
  @property({ type: String }) currencyCode: string = "";
  @property({ type: String }) currencySymbol: string = "";
  @property({ type: Number }) balanceDue: number = 0;
  @property({ type: Boolean }) isCancelled: boolean = false;
  @property({ type: Boolean }) isChargedBack: boolean = false;
  @property({ type: Boolean }) isRefunded: boolean = false;
  @property({ type: Number }) refreshTrigger: number = 0;

  @state() private _providers: PaymentLinkProviderDto[] = [];
  @state() private _linkInfo: PaymentLinkInfoDto | null = null;
  @state() private _selectedProvider: string = "";
  @state() private _isLoading: boolean = true;
  @state() private _isGenerating: boolean = false;
  @state() private _isDeactivating: boolean = false;
  @state() private _isConfirming: boolean = false;
  @state() private _errorMessage: string | null = null;
  @state() private _copySuccess: boolean = false;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadedInvoiceId?: string;
  #loadRequestId = 0;
  #copySuccessTimer?: ReturnType<typeof setTimeout>;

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
    if (this.invoiceId && this.#loadedInvoiceId !== this.invoiceId) {
      this.#loadedInvoiceId = this.invoiceId;
      void this._loadData();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#loadedInvoiceId = undefined;
    if (this.#copySuccessTimer) {
      clearTimeout(this.#copySuccessTimer);
      this.#copySuccessTimer = undefined;
    }
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (changedProperties.has("invoiceId") && this.invoiceId && this.#loadedInvoiceId !== this.invoiceId) {
      this.#loadedInvoiceId = this.invoiceId;
      void this._loadData();
      return;
    }

    if (
      this.invoiceId &&
      ((changedProperties.has("balanceDue") && changedProperties.get("balanceDue") !== undefined) ||
        (changedProperties.has("isCancelled") && changedProperties.get("isCancelled") !== undefined) ||
        (changedProperties.has("isChargedBack") && changedProperties.get("isChargedBack") !== undefined) ||
        (changedProperties.has("isRefunded") && changedProperties.get("isRefunded") !== undefined) ||
        (changedProperties.has("refreshTrigger") && changedProperties.get("refreshTrigger") !== undefined))
    ) {
      void this._loadData();
    }
  }

  public reload(): Promise<void> {
    return this._loadData();
  }

  private async _loadData(): Promise<void> {
    if (!this.invoiceId) return;

    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const [providersResult, linkResult] = await Promise.all([
        MerchelloApi.getPaymentLinkProviders(),
        MerchelloApi.getPaymentLink(this.invoiceId),
      ]);

      if (!this.#isConnected || requestId !== this.#loadRequestId) return;

      if (providersResult.error) {
        this._errorMessage = providersResult.error.message;
        this._isLoading = false;
        return;
      }

      this._providers = providersResult.data ?? [];

      // Set default selected provider to first one
      if (this._providers.length > 0 && !this._selectedProvider) {
        this._selectedProvider = this._providers[0].alias;
      }

      if (linkResult.error) {
        this._errorMessage = linkResult.error.message;
        this._linkInfo = null;
      } else {
        this._linkInfo = linkResult.data ?? null;
      }
    } catch (err) {
      if (!this.#isConnected || requestId !== this.#loadRequestId) return;
      this._errorMessage =
        err instanceof Error ? err.message : localizeTerm(this, "merchelloCommon_failedToLoad", "Failed to load data");
    }

    if (this.#isConnected && requestId === this.#loadRequestId) {
      this._isLoading = false;
    }
  }

  private async _generateLink(providerAliasOverride?: string): Promise<void> {
    const providerAlias = providerAliasOverride || this._selectedProvider;
    if (this._isGenerating || !this.invoiceId || !providerAlias) return;

    const isRegenerating = Boolean(this._linkInfo?.hasActiveLink);
    this._isGenerating = true;
    this._errorMessage = null;

    try {
      const result = await MerchelloApi.createPaymentLink({
        invoiceId: this.invoiceId,
        providerAlias,
      });

      if (!this.#isConnected) return;

      if (result.error) {
        await this._loadData(); // It can say why, and whether an older link is still live
        this._errorMessage = result.error.message;
      } else if (result.data) {
        this._linkInfo = result.data;
        this.#notificationContext?.peek("positive", {
          data: {
            headline: isRegenerating
              ? localizeTerm(this, "merchelloOrders_paymentLinkRegenerated", "Payment Link Regenerated")
              : localizeTerm(this, "merchelloOrders_paymentLinkCreated", "Payment Link Created"),
            message: isRegenerating
              ? localizeTerm(
                  this,
                  "merchelloOrders_paymentLinkRegeneratedMessage",
                  "A new payment link has been generated for the updated balance.",
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_paymentLinkCreatedMessage",
                  "Shareable payment link is ready to copy.",
                ),
          },
        });
        this.dispatchEvent(new CustomEvent("payment-link-created", {
          detail: { invoiceId: this.invoiceId, link: result.data },
          bubbles: true,
          composed: true
        }));
      }
    } catch (err) {
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloOrders_failedToGenerateLink", "Failed to generate link");
    }

    this._isGenerating = false;
  }

  private async _deactivateLink(): Promise<void> {
    if (this._isDeactivating || !this.invoiceId) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloOrders_deactivatePaymentLink", "Deactivate Payment Link"),
          content: localizeTerm(
            this,
            "merchelloOrders_deactivatePaymentLinkConfirm",
            "Customers who open this URL will no longer be able to pay using it. You can generate a new link later.",
          ),
          confirmLabel: localizeTerm(this, "merchelloCommon_deactivate", "Deactivate"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
      if (!this.#isConnected) return;
    }

    this._isDeactivating = true;
    this._errorMessage = null;

    try {
      const result = await MerchelloApi.deactivatePaymentLink(this.invoiceId);

      if (!this.#isConnected) return;

      if (result.error) {
        await this._loadData();
        this._errorMessage = result.error.message;
      } else {
        this._linkInfo = null;
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloOrders_paymentLinkDeactivated", "Payment Link Deactivated"),
            message: localizeTerm(
              this,
              "merchelloOrders_paymentLinkDeactivatedMessage",
              "The payment link has been deactivated.",
            ),
          },
        });
        this.dispatchEvent(new CustomEvent("payment-link-deactivated", {
          detail: { invoiceId: this.invoiceId },
          bubbles: true,
          composed: true
        }));
      }
    } catch (err) {
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloOrders_failedToDeactivateLink", "Failed to deactivate link");
    }

    this._isDeactivating = false;
  }

  /** Asks for an explicit confirmation, sends it, and shows what is true afterwards. */
  private async _confirmAndSend(
    headline: string,
    content: string,
    confirmLabel: string,
    send: () => Promise<{ error?: Error }>,
  ): Promise<void> {
    if (this._isConfirming || !this.#modalManager) return;

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: { headline, content, confirmLabel, color: "danger" },
    });
    try {
      await confirmModal.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._isConfirming = true;
    const { error } = await send();
    if (!this.#isConnected) return;

    await this._loadData();
    this._isConfirming = false;
    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.dispatchEvent(new CustomEvent("payment-hold-changed", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true,
    }));
  }

  private _allowAnotherPayment(hold: PaymentLinkHoldDto): Promise<void> {
    const action = localizeTerm(this, "merchelloOrders_allowAnotherPayment", "Allow Another Payment");
    return this._confirmAndSend(
      action,
      localizeTerm(
        this,
        "merchelloOrders_allowAnotherPaymentConfirm",
        "Continue only if you have checked %0% and the payment is not there. If it still arrives, the customer has paid twice and you must refund one payment. Your name is added to the timeline.",
        hold.providerAlias ?? "",
      ),
      action,
      () => MerchelloApi.allowAnotherPayment(this.invoiceId, hold.holdId),
    );
  }

  private _confirmLinkClosed(link: LivePaymentLinkDto): Promise<void> {
    const action = localizeTerm(this, "merchelloOrders_confirmLinkClosed", "I Closed This Link");
    return this._confirmAndSend(
      action,
      localizeTerm(
        this,
        "merchelloOrders_confirmLinkClosedMessage",
        "Continue only if you have closed link %0% at %1%. Otherwise the customer can still pay with it. Your name is added to the timeline.",
        link.linkId,
        link.providerName ?? "",
      ),
      action,
      () => MerchelloApi.confirmPaymentLinkClosed(this.invoiceId, link.linkId),
    );
  }

  private _describeHold(hold: PaymentLinkHoldDto): string {
    const provider = hold.providerAlias ?? "";
    const invoice = hold.invoiceNumber ?? "";
    switch (hold.reason) {
      case PaymentLinkHoldReason.InProgress:
        return localizeTerm(
          this,
          "merchelloOrders_paymentLinkHoldInProgress",
          "A payment via %0% for order %1% is still being processed. Wait 15 minutes, then look again.",
          provider,
          invoice,
        );
      case PaymentLinkHoldReason.Unconfirmed:
        return localizeTerm(
          this,
          "merchelloOrders_paymentLinkHoldUnconfirmed",
          "A payment via %0% for order %1% was never confirmed, so the customer could pay twice. Check %0% first. If it was not paid there, allow another payment.",
          provider,
          invoice,
        );
      case PaymentLinkHoldReason.NeedsCheck:
        return localizeTerm(
          this,
          "merchelloOrders_paymentLinkHoldNeedsCheck",
          "%0% took a payment for order %1% that could not be matched. Check it there, then record it or refund it.",
          provider,
          invoice,
        );
      case PaymentLinkHoldReason.PaidElsewhere:
        return localizeTerm(
          this,
          "merchelloOrders_paymentLinkHoldPaidElsewhere",
          "The same basket was already paid on order %0%, which is cancelled. Refund that payment first, or the customer pays twice.",
          invoice,
        );
      default:
        return hold.message;
    }
  }

  private async _copyLink(): Promise<void> {
    if (!this._linkInfo?.paymentUrl) return;

    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(this._linkInfo.paymentUrl);
      } else {
        const textarea = document.createElement("textarea");
        textarea.value = this._linkInfo.paymentUrl;
        textarea.style.position = "fixed";
        textarea.style.opacity = "0";
        document.body.appendChild(textarea);
        textarea.select();
        document.execCommand("copy");
        document.body.removeChild(textarea);
      }
      if (!this.#isConnected) return;
      this._copySuccess = true;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloOrders_paymentLinkCopiedMessage", "Payment link copied to clipboard."),
        },
      });
      if (this.#copySuccessTimer) {
        clearTimeout(this.#copySuccessTimer);
      }
      this.#copySuccessTimer = setTimeout(() => {
        this.#copySuccessTimer = undefined;
        if (this.#isConnected) {
          this._copySuccess = false;
        }
      }, 2000);
    } catch {
      if (this.#isConnected) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloOrders_failedToCopyPaymentLink",
          "Failed to copy payment link to clipboard",
        );
      }
    }
  }

  private _isSafeHttpUrl(url?: string): boolean {
    if (!url) return false;
    try {
      const parsed = new URL(url);
      return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
      return false;
    }
  }

  private _onProviderChange(e: Event): void {
    const target = e.target as HTMLSelectElement;
    this._selectedProvider = target.value;
  }

  private _renderHold(): unknown {
    const hold = this._linkInfo?.paymentHold;
    if (!hold) return nothing;

    return html`
      <div class="stale-warning" role="status">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._describeHold(hold)}</span>
        ${hold.canAllowAnotherPayment && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
          ? html`
              <uui-button
                look="secondary"
                label=${localizeTerm(this, "merchelloOrders_allowAnotherPayment", "Allow Another Payment")}
                ?disabled=${this._isConfirming}
                @click=${() => this._allowAnotherPayment(hold)}
              ></uui-button>
            `
          : nothing}
      </div>
    `;
  }

  private _renderStillLiveLinks(): unknown {
    return (this._linkInfo?.stillLiveLinks ?? []).map(
      (link) => html`
        <div class="stale-warning" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloOrders_paymentLinkStillLive",
              "The customer can still pay with link %0%, because %1% did not close it. Close it at %1%, then confirm that here.",
              link.linkId,
              link.providerName ?? "",
            )}
          </span>
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
            ? html`
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloOrders_confirmLinkClosed", "I Closed This Link")}
                  ?disabled=${this._isConfirming}
                  @click=${() => this._confirmLinkClosed(link)}
                ></uui-button>
              `
            : nothing}
        </div>
      `,
    );
  }

  private _renderActiveLink(): unknown {
    if (!this._linkInfo?.hasActiveLink) return nothing;

    const linkCurrency = this._linkInfo.currencyCode || this.currencyCode;
    const isSafeUrl = this._isSafeHttpUrl(this._linkInfo.paymentUrl);
    const regenerateProvider = this._linkInfo.providerAlias || this._selectedProvider;

    return html`
      <div class="active-link">
        <div class="link-header">
          <span class="link-status active">
            <uui-icon name="icon-check"></uui-icon>
            ${localizeTerm(this, "merchelloOrders_activePaymentLink", "Active Payment Link")}
          </span>
          ${this._linkInfo.providerDisplayName
            ? html`<span class="link-provider">${this._linkInfo.providerDisplayName}</span>`
            : nothing}
        </div>

        ${this._linkInfo.isAmountStale && this._linkInfo.amount != null
          ? html`
              <div class="stale-warning" role="status">
                <uui-icon name="icon-alert"></uui-icon>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloOrders_stalePaymentLinkWarning",
                    "This link was created for %0%, but the current balance due is %1%. Regenerate the link to match the updated balance.",
                    formatCurrency(this._linkInfo.amount, linkCurrency, this.currencySymbol),
                    formatCurrency(this.balanceDue, this.currencyCode, this.currencySymbol),
                  )}
                </span>
              </div>
            `
          : nothing}

        <div class="link-url-container">
          <uui-input
            label=${localizeTerm(this, "merchelloOrders_paymentUrlLabel", "Payment URL")}
            type="text"
            readonly
            class="link-url"
            .value=${this._linkInfo.paymentUrl ?? ""}
          ></uui-input>
          <uui-button
            look="secondary"
            compact
            label=${this._copySuccess
              ? localizeTerm(this, "merchelloOrders_copiedPaymentLinkLabel", "Copied payment link")
              : localizeTerm(this, "merchelloOrders_copyPaymentLinkLabel", "Copy payment link")}
            @click=${this._copyLink}
            ?disabled=${!this._linkInfo.paymentUrl}
          >
            ${this._copySuccess
              ? html`<uui-icon name="icon-check"></uui-icon> ${localizeTerm(this, "merchelloOrders_copiedExclamation", "Copied!")}`
              : html`<uui-icon name="icon-documents"></uui-icon> ${localizeTerm(this, "merchelloCommon_copy", "Copy")}`}
          </uui-button>
          ${isSafeUrl
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloOrders_openPaymentLinkLabel", "Open payment link in new tab")}
                  href=${this._linkInfo.paymentUrl!}
                  target="_blank"
                  rel="noopener noreferrer"
                >
                  <uui-icon name="icon-out"></uui-icon>
                  ${localizeTerm(this, "merchelloOrders_open", "Open")}
                </uui-button>
              `
            : nothing}
        </div>

        <div class="link-meta">
          ${this._linkInfo.amount != null
            ? html`<span>
                ${localizeTerm(this, "merchelloOrders_linkAmountPrefix", "Link amount:")}
                <strong>${formatCurrency(this._linkInfo.amount, linkCurrency, this.currencySymbol)}</strong>
              </span>`
            : nothing}
          ${this._linkInfo.createdBy
            ? html`<span>${localizeTerm(this, "merchelloOrders_createdByUser", "Created by %0%", this._linkInfo.createdBy)}</span>`
            : nothing}
          ${this._linkInfo.createdAt
            ? html`<span>${formatDateTime(this._linkInfo.createdAt)}</span>`
            : nothing}
        </div>

        ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
          ? html`
              <div class="link-actions">
                ${this.balanceDue > 0 && regenerateProvider && !this._linkInfo.paymentHold
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloOrders_regeneratePaymentLinkLabel", "Regenerate payment link")}
                        @click=${() => this._generateLink(regenerateProvider)}
                        ?disabled=${this._isGenerating || this._isDeactivating}
                      >
                        ${this._isGenerating
                          ? html`<uui-loader-circle></uui-loader-circle> ${localizeTerm(this, "merchelloOrders_regenerating", "Regenerating...")}`
                          : html`<uui-icon name="icon-refresh"></uui-icon> ${localizeTerm(this, "merchelloOrders_regenerateLink", "Regenerate Link")}`}
                      </uui-button>
                    `
                  : nothing}
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloOrders_deactivatePaymentLinkLabel", "Deactivate payment link")}
                  @click=${this._deactivateLink}
                  ?disabled=${this._isDeactivating || this._isGenerating}
                >
                  ${this._isDeactivating
                    ? html`<uui-loader-circle></uui-loader-circle> ${localizeTerm(this, "merchelloOrders_deactivating", "Deactivating...")}`
                    : html`<uui-icon name="icon-delete"></uui-icon> ${localizeTerm(this, "merchelloOrders_deactivateLink", "Deactivate Link")}`}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  /** Refunded, and not only money that was never a payment for this order */
  private _isRefundedForGood(): boolean {
    return !this._linkInfo?.canBePaidAgain && (this.isRefunded || Boolean(this._linkInfo?.isRefunded));
  }

  private _renderPaidStatus(): unknown {
    const isChargedBack = this.isChargedBack || Boolean(this._linkInfo?.isChargedBack);
    const isRefunded = this._isRefundedForGood();

    if (this.isCancelled || this._linkInfo?.isCancelled) {
      return html`
        <div class="no-providers">
          <uui-icon name="icon-info"></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloOrders_paymentLinkUnavailableCancelled",
              "Payment links are unavailable for cancelled invoices.",
            )}
          </span>
        </div>
      `;
    }

    if (isChargedBack) {
      return html`
        <div class="charged-back-notice" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloOrders_paymentLinkUnavailableChargedBack",
              "Payment links are unavailable for charged-back invoices.",
            )}
          </span>
        </div>
      `;
    }

    if (isRefunded) {
      return html`
        <div class="no-providers" role="status">
          <uui-icon name="icon-info"></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloOrders_paymentLinkUnavailableRefunded",
              "Payment links are unavailable for refunded invoices.",
            )}
          </span>
        </div>
      `;
    }

    if (!this._linkInfo?.isPaid && this.balanceDue > 0) return nothing;

    return html`
      <div class="paid-status">
        <uui-icon name="icon-check"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloOrders_invoicePaidInFullNoLink",
            "Invoice is paid in full. No payment link is needed.",
          )}
        </span>
      </div>
    `;
  }

  private _renderGenerator(): unknown {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)) {
      return nothing;
    }
    const isChargedBack = this.isChargedBack || Boolean(this._linkInfo?.isChargedBack);
    const isRefunded = this._isRefundedForGood();
    // Don't show generator if active link exists, invoice is paid/settled, charged back, refunded, or cancelled
    if (
      this._linkInfo?.hasActiveLink ||
      this._linkInfo?.paymentHold ||
      this._linkInfo?.isPaid ||
      this._linkInfo?.isCancelled ||
      this.isCancelled ||
      isChargedBack ||
      isRefunded ||
      this.balanceDue <= 0
    ) {
      return nothing;
    }

    // Don't show if no providers support payment links
    if (this._providers.length === 0) {
      return html`
        <div class="no-providers">
          <uui-icon name="icon-info"></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloOrders_noPaymentLinkProviders",
              "No enabled payment providers currently support payment links. Enable a compatible payment provider in Settings to use this feature.",
            )}
          </span>
        </div>
      `;
    }

    return html`
      <div class="generator">
        <div class="generator-row">
          <uui-select
            label=${localizeTerm(this, "merchelloOrders_paymentProviderLabel", "Payment Provider")}
            .options=${this._providers.map(p => ({
              name: p.displayName,
              value: p.alias,
              selected: this._selectedProvider === p.alias,
            }))}
            @change=${this._onProviderChange}
            ?disabled=${this._isGenerating}
          ></uui-select>

          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloOrders_generatePaymentLinkLabel", "Generate payment link")}
            @click=${() => this._generateLink()}
            ?disabled=${this._isGenerating || !this._selectedProvider}
          >
            ${this._isGenerating
              ? html`<uui-loader-circle></uui-loader-circle> ${localizeTerm(this, "merchelloOrders_generating", "Generating...")}`
              : html`<uui-icon name="icon-link"></uui-icon> ${localizeTerm(this, "merchelloOrders_generateLink", "Generate Link")}`}
          </uui-button>
        </div>
      </div>
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <div
          class="loading"
          role="status"
          aria-label=${localizeTerm(this, "merchelloOrders_loadingPaymentLink", "Loading payment link")}
        >
          <uui-loader></uui-loader>
        </div>
      `;
    }

    const displayAmount = this._linkInfo?.hasActiveLink && this._linkInfo.amount != null
      ? this._linkInfo.amount
      : this.balanceDue;
    const displayCurrency = this._linkInfo?.hasActiveLink && this._linkInfo.currencyCode
      ? this._linkInfo.currencyCode
      : this.currencyCode;

    const isChargedBack = this.isChargedBack || Boolean(this._linkInfo?.isChargedBack);
    const isRefunded = this._isRefundedForGood();

    return html`
      <div class="payment-link-panel">
        <div class="panel-header-row">
          <h3>${localizeTerm(this, "merchelloOrders_paymentLink", "Payment Link")}</h3>
          ${displayCurrency &&
            displayAmount > 0 &&
            !this._linkInfo?.isPaid &&
            !this.isCancelled &&
            !this._linkInfo?.isCancelled &&
            !isChargedBack &&
            !isRefunded
            ? html`<span class="link-amount-badge">
                ${localizeTerm(
                  this,
                  "merchelloOrders_chargesBadge",
                  "Charges %0% (%1%)",
                  formatCurrency(displayAmount, displayCurrency, this.currencySymbol),
                  displayCurrency,
                )}
              </span>`
            : nothing}
        </div>

        ${this._errorMessage
          ? html`
              <div class="error" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._errorMessage}</span>
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloOrders_dismissError", "Dismiss error")}
                  @click=${() => this._errorMessage = null}
                >
                  ${localizeTerm(this, "merchelloOrders_dismiss", "Dismiss")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._renderPaidStatus()}
        ${this._renderHold()}
        ${this._renderStillLiveLinks()}
        ${this._renderActiveLink()}
        ${this._renderGenerator()}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-1);
    }

    .payment-link-panel {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    h3 {
      margin: 0;
      font-size: 1rem;
      font-weight: 600;
    }

    .panel-header-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .link-amount-badge {
      font-size: 0.8125rem;
      font-weight: 500;
      color: var(--uui-color-text-alt);
    }

    .error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      font-size: 0.875rem;
    }

    .error span {
      flex: 1;
    }

    .no-providers {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .generator {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .generator-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: stretch;
    }

    .generator-row uui-select {
      flex: 1;
    }

    .active-link {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-positive);
      border-radius: var(--uui-border-radius);
    }

    .link-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
    }

    .link-status {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      font-weight: 500;
    }

    .link-status.active {
      color: var(--uui-color-positive);
    }

    .link-provider {
      font-size: 0.875rem;
      padding: 2px 8px;
      background: var(--uui-color-surface-alt);
      border-radius: 8px;
      color: var(--uui-color-text-alt);
    }

    .link-url-container {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .link-url {
      flex: 1;
      width: 100%;
      --uui-input-background-color: var(--uui-color-surface-alt);
      --uui-input-border-color: var(--uui-color-border);
    }

    .link-meta {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .link-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .stale-warning {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
    }

    .stale-warning > span {
      flex: 1;
    }

    .stale-warning uui-button {
      flex-shrink: 0;
    }

    .stale-warning uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .paid-status {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
      border-radius: var(--uui-border-radius);
    }

    .charged-back-notice {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--uui-color-danger);
      border-inline-start: 4px solid var(--uui-color-danger);
      border-radius: var(--uui-border-radius);
      font-size: 0.875rem;
    }

    .charged-back-notice uui-icon {
      color: var(--uui-color-danger);
      flex-shrink: 0;
    }
  `;
}

export default MerchelloPaymentLinkPanelElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-link-panel": MerchelloPaymentLinkPanelElement;
  }
}
