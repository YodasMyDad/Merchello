import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { getEmailsListHref, getStoreSettingsTabHref } from "@shared/utils/navigation.js";
import type {
  AccountActivationInviteResultDto,
  AccountActivationSummaryDto,
} from "@customers/types/customer.types.js";
import type { CustomerSegmentBadgeDto } from "@customers/types/segment.types.js";
import type {
  AccountActivationModalData,
  AccountActivationModalValue,
} from "@customers/modals/account-activation-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const DEFAULT_EXPIRY_DAYS = 7;

@customElement("merchello-account-activation-modal")
export class MerchelloAccountActivationModalElement extends UmbModalBaseElement<
  AccountActivationModalData,
  AccountActivationModalValue
> {
  @state() private _summary: AccountActivationSummaryDto | null = null;
  @state() private _segments: CustomerSegmentBadgeDto[] = [];
  @state() private _isLoading = true;
  @state() private _isEnablingEmail = false;
  @state() private _isSending = false;
  @state() private _errorMessage: string | null = null;
  @state() private _selectedSegmentId = "";
  @state() private _onlyUninvited = true;
  @state() private _expiryDays = String(DEFAULT_EXPIRY_DAYS);
  @state() private _result: AccountActivationInviteResultDto | null = null;
  @state() private _totalSentInSession = 0;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

  private get _mode(): "bulk" | "selected" {
    return this.data?.mode === "selected" ? "selected" : "bulk";
  }

  private get _selectedIds(): string[] {
    return this.data?.customerIds ?? [];
  }

  private get _canEnableEmailTemplate(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    if (this.data?.segments) {
      this._segments = this.data.segments;
    }
    void this._loadInitialData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadInitialData(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const [summaryResp, filterOptionsResp] = await Promise.all([
      MerchelloApi.getAccountActivationSummary(),
      this._mode === "bulk" && !this.data?.segments
        ? MerchelloApi.getCustomerFilterOptions()
        : Promise.resolve({ data: undefined, error: undefined }),
    ]);

    if (!this.#isConnected) return;

    if (summaryResp.error || !summaryResp.data) {
      this._errorMessage =
        summaryResp.error?.message ||
        localizeTerm(
          this,
          "merchelloCustomers_activationSummaryLoadFailed",
          "Failed to load account activation summary.",
        );
      this._isLoading = false;
      return;
    }

    this._summary = summaryResp.data;
    if (filterOptionsResp.data?.segments) {
      this._segments = filterOptionsResp.data.segments;
    }
    this._isLoading = false;
  }

  private async _handleEnableEmailTemplate(): Promise<void> {
    if (this._isEnablingEmail) return;

    this._isEnablingEmail = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.createStarterEmails({
      topics: ["customer.account_activation"],
      enableByDefault: true,
    });

    if (!this.#isConnected) return;
    this._isEnablingEmail = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloCustomers_activationEmailEnableFailed",
          "Unable to enable the Customer Account Activation email template.",
        );
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloCustomers_activationEmailEnabledHeadline",
          "Email template enabled",
        ),
        message:
          data?.message ||
          localizeTerm(
            this,
            "merchelloCustomers_activationEmailEnabledMessage",
            "The Customer Account Activation starter email template is ready.",
          ),
      },
    });

    await this._loadInitialData();
  }

  private _parseExpiryDays(): number | null {
    const raw = this._expiryDays.trim();
    if (!raw) return DEFAULT_EXPIRY_DAYS;
    if (!/^\d+$/.test(raw)) return null;
    const parsed = Number(raw);
    if (!Number.isInteger(parsed) || parsed < 1 || parsed > 30) return null;
    return parsed;
  }

  private async _handleSend(e?: Event): Promise<void> {
    e?.preventDefault();
    if (this._isSending) return;

    const expiryDays = this._parseExpiryDays();
    if (expiryDays === null) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloCustomers_activationExpiryValidation",
        "Link expiry must be a whole number between 1 and 30 days.",
      );
      return;
    }

    if (this._mode === "selected" && this._selectedIds.length === 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloCustomers_activationNoSelection",
        "Select at least one customer before sending activation invites.",
      );
      return;
    }

    if (this._summary && !this._summary.hasEnabledEmailTemplate) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloCustomers_activationMissingEmailBody",
        "Enable the built-in Customer Account Activation email template so invited shoppers receive their account activation link.",
      );
      return;
    }

    if (this._mode === "bulk") {
      if (!this.#modalManager) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloCustomers_confirmModalUnavailable",
          "Confirmation dialog is unavailable right now. Refresh and try again.",
        );
        return;
      }
      const selectedSegmentName = this._selectedSegmentId
        ? this._segments.find((s) => s.id === this._selectedSegmentId)?.name ?? ""
        : "";
      const confirmContent = selectedSegmentName
        ? localizeTerm(
            this,
            "merchelloCustomers_activationConfirmSegmentWave",
            'Send account activation emails to up to 500 eligible customers in "%0%"?',
            selectedSegmentName,
          )
        : localizeTerm(
            this,
            "merchelloCustomers_activationConfirmAllWave",
            "Send account activation emails to up to 500 eligible unlinked customers in this store?",
          );
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloCustomers_activationConfirmBulkHeadline",
            "Confirm bulk activation wave",
          ),
          content: confirmContent,
          confirmLabel: localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites"),
          color: "positive",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
      if (!this.#isConnected) return;
    }

    this._isSending = true;
    this._errorMessage = null;

    const payload =
      this._mode === "selected"
        ? {
            customerIds: this._selectedIds,
            onlyUninvited: this._onlyUninvited,
            expiryDays,
          }
        : {
            segmentId: this._selectedSegmentId || null,
            onlyUninvited: this._onlyUninvited,
            expiryDays,
          };

    const { data, error } = await MerchelloApi.sendAccountActivationInvites(payload);
    if (!this.#isConnected) return;
    this._isSending = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(
          this,
          "merchelloCustomers_activationSendFailed",
          "Unable to send account activation invites.",
        );
      return;
    }

    this._result = data;
    this._totalSentInSession += data.sentCount;
    this.value = {
      sentCount: this._totalSentInSession,
      result: data,
    };

    const color = data.failedCount > 0 ? "warning" : data.sentCount > 0 ? "positive" : "default";
    this.#notificationContext?.peek(color, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloCustomers_activationInvitesSentHeadline",
          "Account activation invites processed",
        ),
        message: localizeTerm(
          this,
          "merchelloCustomers_activationInvitesSentSummary",
          "Sent %0% activation invite(s).",
          formatNumber(data.sentCount, 0),
        ),
      },
    });

    // Refresh summary counts so merchant sees updated pending/eligible totals
    const summaryResp = await MerchelloApi.getAccountActivationSummary();
    if (this.#isConnected && summaryResp.data) {
      this._summary = summaryResp.data;
    }
  }

  private _handleClose(): void {
    if (this._totalSentInSession > 0) {
      this.modalContext?.submit();
    } else {
      this.modalContext?.reject();
    }
  }

  private _renderReadinessWarnings(summary: AccountActivationSummaryDto): unknown {
    return html`
      ${!summary.hasEnabledEmailTemplate
        ? html`
            <div class="warning-banner" role="status">
              <uui-icon name="icon-alert"></uui-icon>
              <div class="warning-body">
                <strong>
                  ${localizeTerm(
                    this,
                    "merchelloCustomers_activationMissingEmailTitle",
                    "Activation email template is not enabled",
                  )}
                </strong>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloCustomers_activationMissingEmailBody",
                    "Enable the built-in Customer Account Activation email template so invited shoppers receive their account activation link.",
                  )}
                </p>
                <div class="warning-actions">
                  ${this._canEnableEmailTemplate
                    ? html`
                        <uui-button
                          compact
                          look="primary"
                          color="positive"
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_enableActivationEmailButton",
                            "Enable starter email template",
                          )}
                          ?disabled=${this._isEnablingEmail}
                          @click=${this._handleEnableEmailTemplate}>
                          ${this._isEnablingEmail
                            ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                            : localizeTerm(
                                this,
                                "merchelloCustomers_enableActivationEmailButton",
                                "Enable starter email template",
                              )}
                        </uui-button>
                      `
                    : nothing}
                  <uui-button
                    compact
                    look="secondary"
                    href=${getEmailsListHref()}
                    @click=${this._handleClose}
                    label=${localizeTerm(this, "merchelloCustomers_openEmails", "Open Emails")}>
                    ${localizeTerm(this, "merchelloCustomers_openEmails", "Open Emails")}
                  </uui-button>
                </div>
              </div>
            </div>
          `
        : nothing}
      ${!summary.hasStoreWebsiteUrl
        ? html`
            <div class="warning-banner" role="status">
              <uui-icon name="icon-alert"></uui-icon>
              <div class="warning-body">
                <strong>
                  ${localizeTerm(
                    this,
                    "merchelloCustomers_activationMissingUrlTitle",
                    "Store website URL is not configured",
                  )}
                </strong>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloCustomers_activationMissingUrlBody",
                    "Set Website URL in Store Settings > General so activation emails contain full clickable links.",
                  )}
                </p>
                <uui-button
                  compact
                  look="secondary"
                  href=${getStoreSettingsTabHref("general")}
                  @click=${this._handleClose}
                  label=${localizeTerm(this, "merchelloCustomers_openStoreSettingsGeneral", "Open Store Settings")}
                >
                  ${localizeTerm(this, "merchelloCustomers_openStoreSettingsGeneral", "Open Store Settings")}
                </uui-button>
              </div>
            </div>
          `
        : nothing}
    `;
  }

  private _renderResultBox(result: AccountActivationInviteResultDto): unknown {
    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloCustomers_activationResultHeadline",
          "Invitation batch summary",
        )}>
        <div class="result-grid" role="status">
          <div class="metric-card metric-card--positive">
            <span class="metric-label">${localizeTerm(this, "merchelloCustomers_activationSent", "Sent")}</span>
            <strong class="metric-value">${formatNumber(result.sentCount, 0)}</strong>
          </div>
          <div class="metric-card">
            <span class="metric-label">${localizeTerm(this, "merchelloCustomers_activationSkippedLinked", "Already linked")}</span>
            <strong class="metric-value">${formatNumber(result.skippedAlreadyLinkedCount, 0)}</strong>
          </div>
          <div class="metric-card">
            <span class="metric-label">${localizeTerm(this, "merchelloCustomers_activationSkippedInvited", "Already invited")}</span>
            <strong class="metric-value">${formatNumber(result.skippedAlreadyInvitedCount, 0)}</strong>
          </div>
          <div class="metric-card">
            <span class="metric-label">${localizeTerm(this, "merchelloCustomers_activationSkippedInvalid", "Invalid / placeholder email")}</span>
            <strong class="metric-value">${formatNumber(result.skippedInvalidEmailCount, 0)}</strong>
          </div>
        </div>

        ${result.skippedOutOfScopeCount > 0
          ? html`
              <p class="result-note">
                ${localizeTerm(
                  this,
                  "merchelloCustomers_activationSkippedOutOfScopeNote",
                  "%0% customer(s) were skipped because they belong to a different store scope.",
                  formatNumber(result.skippedOutOfScopeCount, 0),
                )}
              </p>
            `
          : nothing}

        ${result.hasMoreEligible
          ? html`
              <div class="info-banner" role="status">
                <uui-icon name="icon-info"></uui-icon>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloCustomers_activationMoreEligibleNote",
                    "More eligible customers remain beyond this wave limit. Click Send next wave to continue inviting remaining customers.",
                  )}
                </span>
              </div>
            `
          : nothing}

        ${result.emailTemplateWarning
          ? html`
              <div class="warning-banner compact-banner" role="status">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${result.emailTemplateWarning}</span>
              </div>
            `
          : nothing}

        ${result.errors.length > 0
          ? html`
              <div class="error-list" role="alert">
                <strong>${localizeTerm(this, "merchelloCustomers_activationErrorsHeading", "Issues encountered:")}</strong>
                <ul>
                  ${result.errors.slice(0, 10).map((err) => html`<li>${err}</li>`)}
                </ul>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  override render() {
    const summary = this._summary;
    const isSelectedMode = this._mode === "selected";
    const sendButtonLabel = this._result?.hasMoreEligible
      ? localizeTerm(this, "merchelloCustomers_sendNextWave", "Send next wave")
      : localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites");

    return html`
      <umb-body-layout
        headline=${localizeTerm(
          this,
          "merchelloCustomers_sendAccountActivationInvitesHeadline",
          "Send account activation invites",
        )}>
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

                ${summary ? this._renderReadinessWarnings(summary) : nothing}

                ${summary
                  ? html`
                      <uui-box
                        headline=${localizeTerm(
                          this,
                          "merchelloCustomers_activationOverviewHeadline",
                          "Store account readiness",
                        )}>
                        <p class="box-intro">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_activationOverviewIntro",
                            "Send secure, single-use activation links so migrated or guest customers can choose a password and claim their historical orders safely.",
                          )}
                        </p>
                        <div class="kpi-grid">
                          <div class="metric-card">
                            <span class="metric-label">
                              ${localizeTerm(this, "merchelloCustomers_activationEligibleUnlinked", "Eligible unlinked")}
                            </span>
                            <strong class="metric-value">${formatNumber(summary.unlinkedEligibleCount, 0)}</strong>
                          </div>
                          <div class="metric-card">
                            <span class="metric-label">
                              ${localizeTerm(this, "merchelloCustomers_activationPendingInvites", "Pending invites")}
                            </span>
                            <strong class="metric-value">${formatNumber(summary.invitedPendingCount, 0)}</strong>
                          </div>
                          <div class="metric-card">
                            <span class="metric-label">
                              ${localizeTerm(this, "merchelloCustomers_activationLinkedAccounts", "Linked accounts")}
                            </span>
                            <strong class="metric-value">${formatNumber(summary.linkedMemberCount, 0)}</strong>
                          </div>
                        </div>
                      </uui-box>
                    `
                  : nothing}

                <uui-form>
                  <form id="account-activation-form" @submit=${this._handleSend}>
                    <uui-box
                      headline=${localizeTerm(
                        this,
                        "merchelloCustomers_activationOptionsHeadline",
                        "Invitation options",
                      )}>
                      <div class="form-stack">
                        ${isSelectedMode
                          ? html`
                              <div class="info-banner">
                                <uui-icon name="icon-users"></uui-icon>
                                <span>
                                  ${localizeTerm(
                                    this,
                                    "merchelloCustomers_activationSelectedTargetInfo",
                                    "Targeting %0% selected customer(s). Customers who already have a linked member account or placeholder email will be skipped automatically.",
                                    formatNumber(this._selectedIds.length, 0),
                                  )}
                                </span>
                              </div>
                            `
                          : html`
                              <uui-form-layout-item>
                                <uui-label slot="label" for="aa-segment">
                                  ${localizeTerm(this, "merchelloCustomers_activationTargetLabel", "Target customers")}
                                </uui-label>
                                <uui-select
                                  id="aa-segment"
                                  label=${localizeTerm(this, "merchelloCustomers_activationTargetLabel", "Target customers")}
                                  .options=${[
                                    {
                                      name: localizeTerm(
                                        this,
                                        "merchelloCustomers_activationAllEligible",
                                        "All eligible unlinked customers (up to 500 per wave)",
                                      ),
                                      value: "",
                                      selected: !this._selectedSegmentId,
                                    },
                                    ...this._segments.map((seg) => ({
                                      name: seg.name,
                                      value: seg.id,
                                      selected: this._selectedSegmentId === seg.id,
                                    })),
                                  ]}
                                  @change=${(e: Event) => {
                                    this._selectedSegmentId = (e.target as HTMLSelectElement).value ?? "";
                                    this._result = null;
                                  }}>
                                </uui-select>
                              </uui-form-layout-item>
                            `}

                        <div class="toggle-row">
                          <div>
                            <strong>
                              ${localizeTerm(
                                this,
                                "merchelloCustomers_activationOnlyUninvitedLabel",
                                "Skip customers with an active invitation",
                              )}
                            </strong>
                            <div class="muted">
                              ${localizeTerm(
                                this,
                                "merchelloCustomers_activationOnlyUninvitedHint",
                                "Turn off to re-send invites and supersede any previously issued links.",
                              )}
                            </div>
                          </div>
                          <uui-toggle
                            label=${localizeTerm(
                              this,
                              "merchelloCustomers_activationOnlyUninvitedLabel",
                              "Skip customers with an active invitation",
                            )}
                            .checked=${this._onlyUninvited}
                            @change=${(e: Event) => {
                              this._onlyUninvited = (e.target as HTMLInputElement).checked;
                              this._result = null;
                            }}>
                            <uui-visually-hidden>
                              ${localizeTerm(
                                this,
                                "merchelloCustomers_activationOnlyUninvitedLabel",
                                "Skip customers with an active invitation",
                              )}
                            </uui-visually-hidden>
                          </uui-toggle>
                        </div>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="aa-expiry">
                            ${localizeTerm(this, "merchelloCustomers_activationExpiryDaysLabel", "Link expiry (days)")}
                          </uui-label>
                          <uui-input
                            id="aa-expiry"
                            type="number"
                            min="1"
                            max="30"
                            label=${localizeTerm(this, "merchelloCustomers_activationExpiryDaysLabel", "Link expiry (days)")}
                            .value=${this._expiryDays}
                            @input=${(e: Event) => {
                              this._expiryDays = (e.target as HTMLInputElement).value;
                              this._errorMessage = null;
                            }}>
                          </uui-input>
                          <span slot="description">
                            ${localizeTerm(
                              this,
                              "merchelloCustomers_activationExpiryDaysHint",
                              "Each link is single-use and valid for 1 to 30 days (default 7 days).",
                            )}
                          </span>
                        </uui-form-layout-item>
                      </div>
                    </uui-box>
                  </form>
                </uui-form>

                ${this._result ? this._renderResultBox(this._result) : nothing}
              `}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${this._totalSentInSession > 0
              ? localizeTerm(this, "merchelloCommon_done", "Done")
              : localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._handleClose}>
            ${this._totalSentInSession > 0
              ? localizeTerm(this, "merchelloCommon_done", "Done")
              : localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="account-activation-form"
            look="primary"
            color="positive"
            .state=${this._isSending ? "waiting" : undefined}
            label=${sendButtonLabel}
            ?disabled=${this._isLoading || this._isSending || summary?.hasEnabledEmailTemplate === false}>
            ${this._isSending
              ? localizeTerm(this, "merchelloCustomers_sendingActivationInvites", "Sending invites...")
              : sendButtonLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = [
    modalLayoutStyles,
    css`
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

      .box-intro {
        margin: 0 0 var(--uui-size-space-4) 0;
        color: var(--uui-color-text-alt);
        line-height: 1.5;
      }

      .kpi-grid {
        display: grid;
        grid-template-columns: repeat(3, minmax(0, 1fr));
        gap: var(--uui-size-space-3);
      }

      .result-grid {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-3);
      }

      .metric-card {
        display: flex;
        flex-direction: column;
        gap: 2px;
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .metric-card--positive {
        border-color: var(--uui-color-positive);
      }

      .metric-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .metric-value {
        font-size: 1.35rem;
        line-height: 1.2;
      }

      .form-stack {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .toggle-row {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-4);
      }

      .muted {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .warning-banner,
      .error-banner,
      .info-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
        line-height: 1.45;
      }

      .warning-banner {
        background: color-mix(in srgb, var(--uui-color-warning) 12%, var(--uui-color-surface));
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        color: var(--uui-color-text);
      }

      .warning-banner uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .compact-banner {
        margin-top: var(--uui-size-space-3);
      }

      .warning-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .warning-body p {
        margin: 0;
      }

      .warning-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        align-items: center;
      }

      .error-banner {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .info-banner {
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text);
        margin-top: var(--uui-size-space-3);
      }

      .result-note {
        margin: var(--uui-size-space-3) 0 0 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .error-list {
        margin-top: var(--uui-size-space-3);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-danger);
      }

      .error-list ul {
        margin: var(--uui-size-space-1) 0 0 0;
        padding-inline-start: 1.25rem;
      }

      uui-input,
      uui-select {
        width: 100%;
      }
    `,
  ];
}

export default MerchelloAccountActivationModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-account-activation-modal": MerchelloAccountActivationModalElement;
  }
}
