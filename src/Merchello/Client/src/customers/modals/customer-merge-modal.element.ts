import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import {
  MergeAccountTermsStrategy,
  MergeMarketingStrategy,
  MergeMemberKeyStrategy,
  MergeNotesStrategy,
  type CustomerListItemDto,
  type CustomerMergePreviewDto,
} from "@customers/types/customer.types.js";
import type {
  CustomerMergeModalData,
  CustomerMergeModalValue,
} from "@customers/modals/customer-merge-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const MERGE_SOURCE_SLOT = "\uE000";
const MERGE_TARGET_SLOT = "\uE001";

@customElement("merchello-customer-merge-modal")
export class MerchelloCustomerMergeModalElement extends UmbModalBaseElement<
  CustomerMergeModalData,
  CustomerMergeModalValue
> {
  @state() private _sourceCustomer: CustomerListItemDto | null = null;
  @state() private _targetCustomer: CustomerListItemDto | null = null;
  @state() private _preview: CustomerMergePreviewDto | null = null;
  @state() private _isPreviewing = false;
  @state() private _isMerging = false;
  @state() private _errorMessage: string | null = null;

  @state() private _memberKeyStrategy: MergeMemberKeyStrategy | null = null;
  @state() private _marketingStrategy: MergeMarketingStrategy = MergeMarketingStrategy.OptInIfEither;
  @state() private _accountTermsStrategy: MergeAccountTermsStrategy = MergeAccountTermsStrategy.KeepTarget;
  @state() private _notesStrategy: MergeNotesStrategy = MergeNotesStrategy.AppendSource;
  @state() private _reSignDownloadLinks = true;

  #modalManager?: UmbModalManagerContext;
  #isConnected = false;
  #previewRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._sourceCustomer = this.data?.sourceCustomer ?? null;
    this._targetCustomer = this.data?.targetCustomer ?? null;
    if (this._sourceCustomer && this._targetCustomer) {
      void this._loadPreview();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _pickCustomer(role: "source" | "target"): Promise<void> {
    if (!this.#modalManager) return;

    const excludeIds: string[] = [];
    if (role === "source" && this._targetCustomer) {
      excludeIds.push(this._targetCustomer.id);
    }
    if (role === "target" && this._sourceCustomer) {
      excludeIds.push(this._sourceCustomer.id);
    }

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
      data: {
        multiSelect: false,
        excludeCustomerIds: excludeIds,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.selectedCustomerIds?.length) return;

    const pickedId = result.selectedCustomerIds[0];
    const { data, error } = await MerchelloApi.getCustomer(pickedId);
    if (!this.#isConnected) return;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloCustomers_failedToLoadSelectedCustomer", "Failed to load selected customer.");
      return;
    }

    this._errorMessage = null;
    if (role === "source") {
      this._sourceCustomer = data;
    } else {
      this._targetCustomer = data;
    }

    this._memberKeyStrategy = null;
    if (this._sourceCustomer && this._targetCustomer) {
      await this._loadPreview();
    } else {
      this._preview = null;
    }
  }

  private async _swapCustomers(): Promise<void> {
    const prevSource = this._sourceCustomer;
    this._sourceCustomer = this._targetCustomer;
    this._targetCustomer = prevSource;
    this._memberKeyStrategy = null;
    this._errorMessage = null;

    if (this._sourceCustomer && this._targetCustomer) {
      await this._loadPreview();
    } else {
      this._preview = null;
    }
  }

  private async _loadPreview(): Promise<void> {
    if (!this._sourceCustomer || !this._targetCustomer) {
      this._preview = null;
      return;
    }

    if (this._sourceCustomer.id === this._targetCustomer.id) {
      this._preview = null;
      this._errorMessage = localizeTerm(
        this,
        "merchelloCustomers_sourceAndTargetMustDiffer",
        "Source and target customers must be different records.",
      );
      return;
    }

    const requestId = ++this.#previewRequestId;
    this._isPreviewing = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.previewCustomerMerge({
      sourceCustomerId: this._sourceCustomer.id,
      targetCustomerId: this._targetCustomer.id,
    });

    if (!this.#isConnected || requestId !== this.#previewRequestId) return;
    this._isPreviewing = false;

    if (error || !data) {
      this._preview = null;
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloCustomers_unableToPreviewMerge", "Unable to preview customer merge.");
      return;
    }

    this._preview = data;
  }

  private get _hasMemberConflict(): boolean {
    return Boolean(
      this._preview?.conflicts.some(
        (c) => c.requiresExplicitResolution && c.field.toLowerCase() === "memberkey",
      ),
    );
  }

  private get _canExecuteMerge(): boolean {
    if (!this._sourceCustomer || !this._targetCustomer || !this._preview) {
      return false;
    }

    if (!this._preview.canMerge || this._isPreviewing || this._isMerging) {
      return false;
    }

    if (this._hasMemberConflict && this._memberKeyStrategy === null) {
      return false;
    }

    return true;
  }

  private async _handleMerge(): Promise<void> {
    if (!this._canExecuteMerge || !this._sourceCustomer || !this._targetCustomer) return;

    this._isMerging = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.mergeCustomers({
      sourceCustomerId: this._sourceCustomer.id,
      targetCustomerId: this._targetCustomer.id,
      resolution: {
        memberKeyStrategy: this._memberKeyStrategy,
        marketingStrategy: this._marketingStrategy,
        accountTermsStrategy: this._accountTermsStrategy,
        notesStrategy: this._notesStrategy,
        reSignDownloadLinks: this._reSignDownloadLinks,
      },
    });

    if (!this.#isConnected) return;
    this._isMerging = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloCustomers_failedToMergeCustomers", "Failed to merge customers.");
      return;
    }

    this.value = { isMerged: true, result: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getDisplayName(customer: CustomerListItemDto): string {
    const name = [customer.firstName, customer.lastName].filter(Boolean).join(" ");
    return name || customer.email;
  }

  private _renderMergePermanentWarning(sourceEmail: string, targetEmail: string): unknown {
    const template = localizeTerm(
      this,
      "merchelloCustomers_mergePermanentWarning",
      "Merging permanently deletes the source customer record (%0%) after transferring all history to %1%. This cannot be undone.",
      MERGE_SOURCE_SLOT,
      MERGE_TARGET_SLOT,
    );
    return template.split(new RegExp(`(${MERGE_SOURCE_SLOT}|${MERGE_TARGET_SLOT})`)).map((part) => {
      if (part === MERGE_SOURCE_SLOT) {
        return html`<strong>${sourceEmail}</strong>`;
      }
      if (part === MERGE_TARGET_SLOT) {
        return html`<strong>${targetEmail}</strong>`;
      }
      return part;
    });
  }

  private _renderCustomerCard(role: "source" | "target", customer: CustomerListItemDto | null): unknown {
    const isSource = role === "source";
    const title = isSource
      ? localizeTerm(this, "merchelloCustomers_sourceCustomerTitle", "Source customer (absorbed & deleted)")
      : localizeTerm(this, "merchelloCustomers_targetCustomerTitle", "Target customer (kept)");
    const buttonLabel = customer
      ? isSource
        ? localizeTerm(this, "merchelloCustomers_changeSourceCustomer", "Change source customer")
        : localizeTerm(this, "merchelloCustomers_changeTargetCustomer", "Change target customer")
      : isSource
        ? localizeTerm(this, "merchelloCustomers_selectSourceCustomer", "Select source customer")
        : localizeTerm(this, "merchelloCustomers_selectTargetCustomer", "Select target customer");

    return html`
      <div class="picker-card ${isSource ? "source-card" : "target-card"}">
        <div class="picker-card-header">
          <span class="role-label">${title}</span>
          <uui-button
            look="secondary"
            compact
            label=${buttonLabel}
            ?disabled=${this._isMerging}
            @click=${() => this._pickCustomer(role)}>
            ${customer
              ? localizeTerm(this, "merchelloCustomers_change", "Change")
              : localizeTerm(this, "merchelloCommon_select", "Select")}
          </uui-button>
        </div>
        ${customer
          ? html`
              <div class="customer-details">
                <strong>${this._getDisplayName(customer)}</strong>
                <div>${customer.email}</div>
                <div class="meta-line">
                  ${localizeTerm(
                    this,
                    "merchelloCustomers_mergeCardMeta",
                    "Orders: %0% · Member: %1% · Marketing: %2%",
                    formatNumber(customer.orderCount),
                    customer.memberKey
                      ? localizeTerm(this, "merchelloCustomers_memberLinked", "Linked")
                      : localizeTerm(this, "merchelloCustomers_memberGuest", "Guest"),
                    customer.acceptsMarketing
                      ? localizeTerm(this, "merchelloCustomers_marketingOptedIn", "Opted in")
                      : localizeTerm(this, "merchelloCommon_no", "No"),
                  )}
                </div>
              </div>
            `
          : html`<p class="hint">${localizeTerm(this, "merchelloCustomers_noCustomerSelectedYet", "No customer selected yet.")}</p>`}
      </div>
    `;
  }

  override render() {
    const preview = this._preview;

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <uui-box headline=${localizeTerm(this, "merchelloCustomers_mergeStepChoose", "1. Choose customers to merge")}>
            <div class="picker-row">
              ${this._renderCustomerCard("source", this._sourceCustomer)}
              <div class="swap-col">
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloCustomers_swapCustomersLabel", "Swap source and target customers")}
                  ?disabled=${(!this._sourceCustomer && !this._targetCustomer) || this._isMerging}
                  @click=${this._swapCustomers}>
                  ${localizeTerm(this, "merchelloCustomers_swap", "Swap")}
                </uui-button>
              </div>
              ${this._renderCustomerCard("target", this._targetCustomer)}
            </div>
          </uui-box>

          ${this._isPreviewing
            ? html`<div class="loading" role="status"><uui-loader></uui-loader></div>`
            : preview
              ? html`
                  <uui-box headline=${localizeTerm(this, "merchelloCustomers_mergeStepPreview", "2. Transfer & deduplication preview")}>
                    <div class="counts-grid">
                      <div class="count-card">
                        <span class="count-value">${formatNumber(preview.invoicesToTransfer)}</span>
                        <span class="count-label">${localizeTerm(this, "merchelloCustomers_invoicesToTransfer", "Invoices to transfer")}</span>
                      </div>
                      <div class="count-card">
                        <span class="count-value">${formatNumber(preview.addressesToTransfer)}</span>
                        <span class="count-label">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_addressesDupesSkipped",
                            "Addresses (%0% duplicates skipped)",
                            formatNumber(preview.duplicateAddressesToSkip),
                          )}
                        </span>
                      </div>
                      <div class="count-card">
                        <span class="count-value">${formatNumber(preview.savedPaymentMethodsToTransfer)}</span>
                        <span class="count-label">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_savedPaymentsDupesSkipped",
                            "Saved payments (%0% duplicates skipped)",
                            formatNumber(preview.duplicatePaymentMethodsToSkip),
                          )}
                        </span>
                      </div>
                      <div class="count-card">
                        <span class="count-value">${formatNumber(preview.segmentMembershipsToTransfer)}</span>
                        <span class="count-label">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_segmentsDupesSkipped",
                            "Segments (%0% duplicates skipped)",
                            formatNumber(preview.duplicateSegmentMembershipsToSkip),
                          )}
                        </span>
                      </div>
                      <div class="count-card">
                        <span class="count-value">${formatNumber(preview.downloadLinksToTransfer)}</span>
                        <span class="count-label">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_downloadLinksToReSign",
                            "Download links (%0% to re-sign)",
                            formatNumber(preview.downloadLinksToReSignCount),
                          )}
                        </span>
                      </div>
                      <div class="count-card">
                        <span class="count-value">
                          ${formatNumber(
                            preview.basketsToTransfer +
                              preview.abandonedCheckoutsToTransfer +
                              preview.returnsToTransfer +
                              preview.subscriptionsToTransfer +
                              preview.giftCardsToTransfer,
                          )}
                        </span>
                        <span class="count-label">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_basketsReturnsSubsGiftCards",
                            "Baskets, returns, subscriptions & gift cards",
                          )}
                        </span>
                      </div>
                    </div>

                    ${preview.warnings.length > 0
                      ? html`
                          <div class="warning-banner" role="status">
                            <uui-icon name="icon-alert"></uui-icon>
                            <div>
                              <strong>${localizeTerm(this, "merchelloCustomers_mergeNotices", "Merge notices")}</strong>
                              <ul>
                                ${preview.warnings.map((w) => html`<li>${w}</li>`)}
                              </ul>
                            </div>
                          </div>
                        `
                      : nothing}
                  </uui-box>

                  <uui-box headline=${localizeTerm(this, "merchelloCustomers_mergeStepConflictResolution", "3. Conflict resolution")}>
                    <div class="resolution-grid">
                      ${this._hasMemberConflict
                        ? html`
                            <div class="warning-banner" role="alert">
                              <uui-icon name="icon-alert"></uui-icon>
                              <div>
                                <strong>
                                  ${localizeTerm(
                                    this,
                                    "merchelloCustomers_memberConflictTitle",
                                    "Linked Umbraco member conflict (resolution required)",
                                  )}
                                </strong>
                                <p>
                                  ${localizeTerm(
                                    this,
                                    "merchelloCustomers_memberConflictDescription",
                                    "Both customers are linked to different Umbraco member accounts. Choose which MemberKey the surviving customer should keep.",
                                  )}
                                </p>
                              </div>
                            </div>
                            <uui-form-layout-item>
                              <uui-label slot="label" for="merge-member-strategy" required>
                                ${localizeTerm(this, "merchelloCustomers_umbracoMemberLink", "Umbraco member link")}
                              </uui-label>
                              <uui-select
                                id="merge-member-strategy"
                                label=${localizeTerm(
                                  this,
                                  "merchelloCustomers_umbracoMemberLinkResolution",
                                  "Umbraco member link resolution",
                                )}
                                .options=${[
                                  {
                                    name: localizeTerm(this, "merchelloCustomers_selectResolution", "Select resolution..."),
                                    value: "",
                                    selected: this._memberKeyStrategy === null,
                                  },
                                  {
                                    name: localizeTerm(
                                      this,
                                      "merchelloCustomers_keepTargetMember",
                                      "Keep target member (%0%)",
                                      preview.targetCustomer.memberKey ?? "",
                                    ),
                                    value: String(MergeMemberKeyStrategy.KeepTarget),
                                    selected: this._memberKeyStrategy === MergeMemberKeyStrategy.KeepTarget,
                                  },
                                  {
                                    name: localizeTerm(
                                      this,
                                      "merchelloCustomers_useSourceMember",
                                      "Use source member (%0%)",
                                      preview.sourceCustomer.memberKey ?? "",
                                    ),
                                    value: String(MergeMemberKeyStrategy.TakeSource),
                                    selected: this._memberKeyStrategy === MergeMemberKeyStrategy.TakeSource,
                                  },
                                  {
                                    name: localizeTerm(
                                      this,
                                      "merchelloCustomers_clearMemberLink",
                                      "Clear member link on surviving customer",
                                    ),
                                    value: String(MergeMemberKeyStrategy.Clear),
                                    selected: this._memberKeyStrategy === MergeMemberKeyStrategy.Clear,
                                  },
                                ]}
                                @change=${(e: Event) => {
                                  const raw = (e.target as HTMLSelectElement).value;
                                  this._memberKeyStrategy =
                                    raw === "" ? null : (Number(raw) as MergeMemberKeyStrategy);
                                }}>
                              </uui-select>
                            </uui-form-layout-item>
                          `
                        : nothing}

                      <uui-form-layout-item>
                        <uui-label slot="label" for="merge-marketing-strategy">
                          ${localizeTerm(this, "merchelloCustomers_marketingPreference", "Marketing preference")}
                        </uui-label>
                        <uui-select
                          id="merge-marketing-strategy"
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_marketingPreferenceResolution",
                            "Marketing preference resolution",
                          )}
                          .options=${[
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_marketingOptInIfEither",
                                "Opt in if either opted in and did not opt out later",
                              ),
                              value: String(MergeMarketingStrategy.OptInIfEither),
                              selected: this._marketingStrategy === MergeMarketingStrategy.OptInIfEither,
                            },
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_marketingKeepTarget",
                                "Keep target customer's preference",
                              ),
                              value: String(MergeMarketingStrategy.KeepTarget),
                              selected: this._marketingStrategy === MergeMarketingStrategy.KeepTarget,
                            },
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_marketingUseSource",
                                "Use source customer's preference",
                              ),
                              value: String(MergeMarketingStrategy.TakeSource),
                              selected: this._marketingStrategy === MergeMarketingStrategy.TakeSource,
                            },
                          ]}
                          @change=${(e: Event) => {
                            this._marketingStrategy = Number(
                              (e.target as HTMLSelectElement).value,
                            ) as MergeMarketingStrategy;
                          }}>
                        </uui-select>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="merge-terms-strategy">
                          ${localizeTerm(this, "merchelloCustomers_accountTermsAndTaxExemption", "Account terms & tax exemption")}
                        </uui-label>
                        <uui-select
                          id="merge-terms-strategy"
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_accountTermsResolution",
                            "Account terms resolution",
                          )}
                          .options=${[
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_accountTermsKeepTarget",
                                "Keep target customer's account terms & tax settings",
                              ),
                              value: String(MergeAccountTermsStrategy.KeepTarget),
                              selected: this._accountTermsStrategy === MergeAccountTermsStrategy.KeepTarget,
                            },
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_accountTermsUseSource",
                                "Use source customer's account terms & tax settings",
                              ),
                              value: String(MergeAccountTermsStrategy.TakeSource),
                              selected: this._accountTermsStrategy === MergeAccountTermsStrategy.TakeSource,
                            },
                          ]}
                          @change=${(e: Event) => {
                            this._accountTermsStrategy = Number(
                              (e.target as HTMLSelectElement).value,
                            ) as MergeAccountTermsStrategy;
                          }}>
                        </uui-select>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="merge-notes-strategy">
                          ${localizeTerm(this, "merchelloCustomers_internalNotes", "Internal notes")}
                        </uui-label>
                        <uui-select
                          id="merge-notes-strategy"
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_internalNotesResolution",
                            "Internal notes resolution",
                          )}
                          .options=${[
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_notesAppendSource",
                                "Append source notes beneath target notes",
                              ),
                              value: String(MergeNotesStrategy.AppendSource),
                              selected: this._notesStrategy === MergeNotesStrategy.AppendSource,
                            },
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_notesKeepTarget",
                                "Keep target notes only",
                              ),
                              value: String(MergeNotesStrategy.KeepTarget),
                              selected: this._notesStrategy === MergeNotesStrategy.KeepTarget,
                            },
                            {
                              name: localizeTerm(
                                this,
                                "merchelloCustomers_notesReplaceWithSource",
                                "Replace with source notes",
                              ),
                              value: String(MergeNotesStrategy.TakeSource),
                              selected: this._notesStrategy === MergeNotesStrategy.TakeSource,
                            },
                          ]}
                          @change=${(e: Event) => {
                            this._notesStrategy = Number(
                              (e.target as HTMLSelectElement).value,
                            ) as MergeNotesStrategy;
                          }}>
                        </uui-select>
                      </uui-form-layout-item>

                      <div class="checkbox-row">
                        <uui-checkbox
                          id="merge-resign-downloads"
                          label=${localizeTerm(
                            this,
                            "merchelloCustomers_reSignDownloadLinks",
                            "Re-sign HMAC tokens for migrated digital download links",
                          )}
                          .checked=${this._reSignDownloadLinks}
                          @change=${(e: Event) => {
                            this._reSignDownloadLinks = (e.target as HTMLInputElement).checked;
                          }}>
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_reSignDownloadLinks",
                            "Re-sign HMAC tokens for migrated digital download links",
                          )}
                        </uui-checkbox>
                        <p class="hint">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_reSignDownloadLinksHint",
                            "Keeps digital download access working under the target customer ID after migration.",
                          )}
                        </p>
                      </div>
                    </div>
                  </uui-box>

                  <div class="warning-banner" role="status">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>
                      ${this._renderMergePermanentWarning(
                        preview.sourceCustomer.email,
                        preview.targetCustomer.email,
                      )}
                    </span>
                  </div>
                `
              : nothing}
        </div>

        <uui-button
          slot="actions"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          look="secondary"
          ?disabled=${this._isMerging}
          @click=${this._handleCancel}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          label=${localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}
          look="primary"
          color="danger"
          ?disabled=${!this._canExecuteMerge}
          @click=${this._handleMerge}>
          ${this._isMerging
            ? localizeTerm(this, "merchelloCustomers_merging", "Merging...")
            : localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}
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

      .error-banner,
      .warning-banner {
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
        margin-top: var(--uui-size-space-3);
      }

      .warning-banner uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .warning-banner p,
      .warning-banner ul {
        margin: var(--uui-size-space-1) 0 0 0;
      }

      .picker-row {
        display: grid;
        grid-template-columns: 1fr auto 1fr;
        gap: var(--uui-size-space-3);
        align-items: stretch;
      }

      .swap-col {
        display: flex;
        align-items: center;
        justify-content: center;
      }

      .picker-card {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .picker-card.source-card {
        border-top: 3px solid var(--uui-color-danger);
      }

      .picker-card.target-card {
        border-top: 3px solid var(--uui-color-positive);
      }

      .picker-card-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
      }

      .role-label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .customer-details {
        display: flex;
        flex-direction: column;
        gap: 2px;
        font-size: var(--uui-type-small-size);
      }

      .meta-line {
        color: var(--uui-color-text-alt);
      }

      .counts-grid {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(170px, 1fr));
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

      .resolution-grid {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .checkbox-row {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      uui-select {
        width: 100%;
      }

      .hint {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      @media (max-width: 768px) {
        .picker-row {
          grid-template-columns: 1fr;
        }
      }
    `,
  ];
}

export default MerchelloCustomerMergeModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-merge-modal": MerchelloCustomerMergeModalElement;
  }
}
