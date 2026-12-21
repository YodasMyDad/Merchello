import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";
import type {
  McpProposalReviewModalData,
  McpProposalReviewModalValue,
} from "@mcp/modals/mcp-proposal-review-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-mcp-proposal-review-modal")
export class MerchelloMcpProposalReviewModalElement extends UmbModalBaseElement<
  McpProposalReviewModalData,
  McpProposalReviewModalValue
> {
  @state() private _proposal: McpProposalDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _isApplying = false;
  @state() private _isCancelling = false;
  @state() private _errorMessage: string | null = null;
  @state() private _errorCode: string | null = null;
  @state() private _typedConfirmation = "";
  @state() private _applied = false;

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadProposal();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadProposal(): Promise<void> {
    const proposalId = this.data?.proposalId;
    if (!proposalId) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloMcp_proposalIdMissing",
        "Proposal ID is missing.",
      );
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;
    this._errorCode = null;

    const { data, error } = await MerchelloApi.getMcpProposal(proposalId);
    if (!this.#isConnected) return;
    this._isLoading = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloMcp_failedToLoadProposal", "Failed to load proposal details.");
      return;
    }

    this._proposal = data;
  }

  private get _isPending(): boolean {
    const proposal = this._proposal;
    if (!proposal) return false;
    return proposal.status === "Pending" && !proposal.isExpired;
  }

  private get _isExpiredState(): boolean {
    return (
      this._errorCode === "proposal_expired" ||
      this._proposal?.isExpired === true ||
      this._proposal?.status === "Expired"
    );
  }

  private get _isStaleState(): boolean {
    return this._errorCode === "proposal_stale";
  }

  private get _isTypedConfirmationSatisfied(): boolean {
    const proposal = this._proposal;
    if (!proposal || !proposal.requiresTypedConfirm || !proposal.confirmationPhrase) {
      return true;
    }
    return (
      this._typedConfirmation.trim().toLowerCase() ===
      proposal.confirmationPhrase.trim().toLowerCase()
    );
  }

  private get _canApply(): boolean {
    return (
      this._isPending &&
      !this._isApplying &&
      !this._isCancelling &&
      !this._isStaleState &&
      !this._isExpiredState &&
      this._isTypedConfirmationSatisfied
    );
  }

  private async _handleApply(): Promise<void> {
    if (!this._proposal || !this._canApply) return;

    this._isApplying = true;
    this._errorMessage = null;
    this._errorCode = null;

    const result = await MerchelloApi.executeMcpProposal(this._proposal.id, {
      typedConfirmation: this._proposal.requiresTypedConfirm
        ? this._typedConfirmation.trim()
        : null,
    });

    if (!this.#isConnected) return;
    this._isApplying = false;

    if (result.proposal) {
      this._proposal = result.proposal;
    }

    if (result.error || !result.data) {
      this._errorCode = result.errorCode ?? null;
      this._errorMessage =
        result.error?.message ||
        localizeTerm(this, "merchelloMcp_failedToApplyProposal", "Failed to apply proposal.");
      return;
    }

    this._proposal = result.data;
    this._applied = true;
  }

  private async _handleCancelProposal(): Promise<void> {
    if (!this._proposal || !this._isPending || this._isCancelling || this._isApplying) return;

    this._isCancelling = true;
    this._errorMessage = null;

    const result = await MerchelloApi.cancelMcpProposal(this._proposal.id);
    if (!this.#isConnected) return;
    this._isCancelling = false;

    if (result.error) {
      this._errorCode = result.errorCode ?? null;
      this._errorMessage =
        result.error.message ||
        localizeTerm(this, "merchelloMcp_failedToCancelProposal", "Failed to cancel proposal.");
      return;
    }

    if (result.data) {
      this._proposal = result.data;
    }

    this.value = { changed: true, proposal: this._proposal };
    this.modalContext?.submit();
  }

  private _handleClose(): void {
    if (this._applied) {
      this.value = { changed: true, proposal: this._proposal ?? undefined };
      this.modalContext?.submit();
      return;
    }
    this.modalContext?.reject();
  }

  private _renderStatusBadge(proposal: McpProposalDetailDto): unknown {
    const cssClass = proposal.statusCssClass || "default";
    return html`<span class="status-badge status-${cssClass}">${localizeStatusLabel(this, proposal.statusLabel || proposal.status, proposal.statusCssClass)}</span>`;
  }

  override render() {
    const proposal = this._proposal;
    const changes = proposal?.preview?.changes ?? [];
    const warnings = proposal?.preview?.warnings ?? [];
    const skipped = proposal?.preview?.skipped ?? [];
    const closeLabel = this._applied
      ? localizeTerm(this, "merchelloCommon_done", "Done")
      : localizeTerm(this, "merchelloCommon_close", "Close");
    const cancelProposalLabel = localizeTerm(this, "merchelloMcp_cancelProposalButton", "Cancel Proposal");
    const applyChangesLabel = localizeTerm(this, "merchelloMcp_applyChangesButton", "Apply Changes");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloMcp_reviewProposalHeadline", "Review AI Proposal")}>
        <div id="main">
          ${this._isLoading
            ? html`<div class="loading-center"><uui-loader></uui-loader></div>`
            : nothing}

          ${this._applied
            ? html`
                <div class="success-banner" role="status">
                  <uui-icon name="icon-check"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloMcp_proposalAppliedTitle", "Proposal applied")}</strong>
                    <div>${localizeTerm(
                      this,
                      "merchelloMcp_proposalAppliedMessage",
                      "Changes have been committed and logged to the Merchello audit trail.",
                    )}</div>
                  </div>
                </div>
              `
            : nothing}

          ${this._isStaleState
            ? html`
                <div class="warning-callout" role="alert" data-testid="stale-proposal-banner">
                  <uui-icon name="icon-alert"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloMcp_proposalStaleTitle", "Proposal is stale")}</strong>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloMcp_proposalStaleBody",
                        "The underlying store data changed after this proposal was staged. For safety, Merchello blocked execution. Ask your AI assistant to generate a fresh proposal.",
                      )}
                    </p>
                  </div>
                </div>
              `
            : nothing}

          ${this._isExpiredState
            ? html`
                <div class="warning-callout" role="alert" data-testid="expired-proposal-banner">
                  <uui-icon name="icon-time"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloMcp_proposalExpiredTitle", "Proposal expired")}</strong>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloMcp_proposalExpiredBody",
                        "This proposal passed its expiry window and can no longer be applied. Ask your AI assistant to stage a new proposal.",
                      )}
                    </p>
                  </div>
                </div>
              `
            : nothing}

          ${this._errorMessage && !this._isStaleState && !this._isExpiredState
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          ${proposal
            ? html`
                <uui-box headline=${proposal.title}>
                  <div class="proposal-header-meta">
                    ${this._renderStatusBadge(proposal)}
                    ${proposal.storeDisplayName
                      ? html`<span class="meta-pill" data-testid="proposal-target-store">${proposal.storeDisplayName}</span>`
                      : nothing}
                    <span class="meta-pill">${proposal.actionKind}</span>
                    <span class="meta-pill">${localizeTerm(
                      this,
                      "merchelloMcp_affectedCountPill",
                      "Affected: %0%",
                      formatNumber(proposal.affectedCount, 0),
                    )}</span>
                    ${proposal.createdByUserName
                      ? html`<span class="meta-pill">${localizeTerm(
                          this,
                          "merchelloMcp_stagedViaPill",
                          "Staged via %0% (%1%)",
                          proposal.credentialKind,
                          proposal.createdByUserName,
                        )}</span>`
                      : nothing}
                    <span class="meta-pill">${localizeTerm(
                      this,
                      "merchelloMcp_expiresAtPill",
                      "Expires %0%",
                      formatDateTime(proposal.expiresAtUtc),
                    )}</span>
                  </div>
                  <p class="proposal-summary">${proposal.summary}</p>
                </uui-box>

                ${warnings.length > 0
                  ? html`
                      <div class="warning-callout" role="status">
                        <uui-icon name="icon-alert"></uui-icon>
                        <div>
                          <strong>${localizeTerm(this, "merchelloMcp_warningsHeadline", "Warnings")}</strong>
                          <ul class="bullet-list">
                            ${warnings.map((w) => html`<li>${w}</li>`)}
                          </ul>
                        </div>
                      </div>
                    `
                  : nothing}

                <uui-box headline=${localizeTerm(this, "merchelloMcp_proposedChangesHeadline", "Proposed Changes")}>
                  ${changes.length === 0
                    ? html`<p class="muted-note">${localizeTerm(
                        this,
                        "merchelloMcp_noDiffEntries",
                        "No field-level diff entries provided.",
                      )}</p>`
                    : html`
                        <div class="table-container">
                          <uui-table>
                            <uui-table-head>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colEntity", "Entity")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colField", "Field")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colAction", "Action")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colBefore", "Before")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colAfter", "After")}</uui-table-head-cell>
                            </uui-table-head>
                            ${changes.map(
                              (change) => html`
                                <uui-table-row>
                                  <uui-table-cell>${change.entity}</uui-table-cell>
                                  <uui-table-cell><code>${change.field}</code></uui-table-cell>
                                  <uui-table-cell>${change.operation}</uui-table-cell>
                                  <uui-table-cell class="diff-old">${change.oldValue ?? "—"}</uui-table-cell>
                                  <uui-table-cell class="diff-new">${change.newValue ?? "—"}</uui-table-cell>
                                </uui-table-row>
                              `,
                            )}
                          </uui-table>
                        </div>
                      `}
                </uui-box>

                ${skipped.length > 0
                  ? html`
                      <uui-box headline=${localizeTerm(this, "merchelloMcp_skippedItemsHeadline", "Skipped Items")}>
                        <ul class="bullet-list">
                          ${skipped.map((item) => html`<li>${item}</li>`)}
                        </ul>
                      </uui-box>
                    `
                  : nothing}

                ${this._isPending && proposal.requiresTypedConfirm && proposal.confirmationPhrase
                  ? html`
                      <uui-box headline=${localizeTerm(this, "merchelloMcp_confirmationRequiredHeadline", "Confirmation Required")}>
                        <div class="form-row">
                          <uui-label for="proposal-typed-confirm" required>
                            ${localizeTerm(this, "merchelloMcp_typePhrasePrefix", "Type")}
                            <code>${proposal.confirmationPhrase}</code>
                            ${localizeTerm(this, "merchelloMcp_typePhraseSuffix", "to confirm")}
                          </uui-label>
                          <uui-input
                            id="proposal-typed-confirm"
                            label=${localizeTerm(this, "merchelloMcp_typedConfirmationAria", "Typed confirmation phrase")}
                            autocomplete="off"
                            placeholder=${proposal.confirmationPhrase}
                            .value=${this._typedConfirmation}
                            @input=${(e: Event) => {
                              this._typedConfirmation = (e.target as HTMLInputElement).value;
                            }}>
                          </uui-input>
                        </div>
                      </uui-box>
                    `
                  : nothing}
              `
            : nothing}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${closeLabel}
            ?disabled=${this._isApplying || this._isCancelling}
            @click=${this._handleClose}>
            ${closeLabel}
          </uui-button>

          ${this._isPending && !this._applied
            ? html`
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${cancelProposalLabel}
                  .state=${this._isCancelling ? "waiting" : undefined}
                  ?disabled=${this._isApplying || this._isCancelling}
                  @click=${this._handleCancelProposal}>
                  ${cancelProposalLabel}
                </uui-button>
                <uui-button
                  look="primary"
                  color="positive"
                  label=${applyChangesLabel}
                  data-testid="apply-proposal-button"
                  .state=${this._isApplying ? "waiting" : undefined}
                  ?disabled=${!this._canApply}
                  @click=${this._handleApply}>
                  ${applyChangesLabel}
                </uui-button>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    merchelloTableStyles,
    css`
      .loading-center {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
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

      .success-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-positive-standalone);
        background: color-mix(in srgb, var(--uui-color-positive-standalone) 12%, transparent);
      }

      .warning-callout {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 10%, transparent);
      }

      .warning-callout p {
        margin: var(--uui-size-space-1) 0 0;
        font-size: var(--uui-type-small-size);
      }

      .proposal-header-meta {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        margin-bottom: var(--uui-size-space-3);
      }

      .status-badge {
        display: inline-flex;
        align-items: center;
        padding: 2px 10px;
        border-radius: 999px;
        font-size: var(--uui-type-small-size);
        font-weight: 600;
      }

      .status-warning {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .status-positive {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .status-danger {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .status-default {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        border: 1px solid var(--uui-color-border);
      }

      .meta-pill {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        padding: 2px 8px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .proposal-summary {
        margin: 0;
      }

      .diff-old {
        color: var(--uui-color-text-alt);
        word-break: break-word;
      }

      .diff-new {
        font-weight: 600;
        word-break: break-word;
      }

      .bullet-list {
        margin: var(--uui-size-space-1) 0 0;
        padding-inline-start: var(--uui-size-space-5);
      }

      .muted-note {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloMcpProposalReviewModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-proposal-review-modal": MerchelloMcpProposalReviewModalElement;
  }
}
