import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getSubscriptionsListHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { applyIdChanges, getIdChanges } from "@stores/utils/store-changes.js";
import {
  normalizeSellingPlanDiscountType,
  type ProductSellingPlansDto,
  type SellingPlanGroupDto,
} from "@subscriptions/types/subscription.types.js";

export interface SellingPlansChangeDetail {
  selectedGroupIds: string[];
  isDirty: boolean;
}

export interface SellingPlansLoadedDetail {
  assignedGroupIds: string[];
}

@customElement("merchello-product-selling-plans-panel")
export class MerchelloProductSellingPlansPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) productRootId = "";
  /** Controlled selection from parent product-detail so tab switches never drop edits. */
  @property({ type: Array }) selectedGroupIds?: string[];
  /** The groups that were assigned when the user started to edit `selectedGroupIds`. */
  @property({ type: Array }) originalGroupIds?: string[];

  @state() private _loading = false;
  @state() private _saving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _currencyCode = "USD";
  @state() private _data: ProductSellingPlansDto | null = null;
  @state() private _selectedIds: string[] = [];

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #lastLoadedId = "";
  #loadSeq = 0;

  private readonly _onStoreChanged = (): void => {
    if (this.productRootId) {
      void this._load(true);
    }
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    super.disconnectedCallback();
  }

  override willUpdate(changedProps: Map<string, unknown>): void {
    // The page saved the groups itself, so compare with what it saved
    if (changedProps.has("originalGroupIds") && this.originalGroupIds && this._data) {
      this._data = { ...this._data, assignedGroupIds: [...this.originalGroupIds] };
    }
  }

  override updated(changedProps: Map<string, unknown>): void {
    if (changedProps.has("productRootId") && this.productRootId && this.productRootId !== this.#lastLoadedId) {
      this.#lastLoadedId = this.productRootId;
      void this._load();
    } else if (changedProps.has("selectedGroupIds") && this.selectedGroupIds === undefined && this._data) {
      this._selectedIds = [...this._data.assignedGroupIds];
    }
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
  }

  private get _effectiveSelectedIds(): string[] {
    return this.selectedGroupIds ?? this._selectedIds;
  }

  public get hasUnsavedChanges(): boolean {
    if (!this._data) return false;
    const current = this._effectiveSelectedIds;
    return (
      current.length !== this._data.assignedGroupIds.length ||
      current.some((id) => !this._data!.assignedGroupIds.includes(id))
    );
  }

  private _emitDirtyChange(selectedGroupIds?: string[]): void {
    const ids = selectedGroupIds ?? this._effectiveSelectedIds;
    const isDirty = this._data
      ? ids.length !== this._data.assignedGroupIds.length ||
        ids.some((id) => !this._data!.assignedGroupIds.includes(id))
      : false;
    this.dispatchEvent(
      new CustomEvent<{ isDirty: boolean }>("selling-plans-dirty-change", {
        detail: { isDirty },
        bubbles: true,
        composed: true,
      }),
    );
    this.dispatchEvent(
      new CustomEvent<SellingPlansChangeDetail>("selling-plans-change", {
        detail: { selectedGroupIds: [...ids], isDirty },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _emitLoaded(assignedGroupIds: string[], eventName: "selling-plans-loaded" | "selling-plans-saved"): void {
    this.dispatchEvent(
      new CustomEvent<SellingPlansLoadedDetail>(eventName, {
        detail: { assignedGroupIds: [...assignedGroupIds] },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private async _load(forceSettings = false): Promise<void> {
    if (!this.productRootId) return;
    const seq = ++this.#loadSeq;
    this._loading = true;
    this._errorMessage = null;
    try {
      const [settings, res] = await Promise.all([
        getStoreSettings(forceSettings),
        MerchelloApi.getProductSellingPlans(this.productRootId),
      ]);
      if (!this.isConnected || seq !== this.#loadSeq) return;
      this._currencyCode = settings.currencyCode || "USD";
      if (res.error || !res.data) {
        this._errorMessage =
          res.error?.message ??
          localizeTerm(this, "merchelloSubscriptions_loadSellingPlansError", "Failed to load selling plan groups.");
        return;
      }
      this._data = res.data;
      // Keep the user's own edits, on top of what a colleague saved since
      this._selectedIds = this.selectedGroupIds !== undefined && this.originalGroupIds !== undefined
        ? applyIdChanges(res.data.assignedGroupIds, getIdChanges(this.originalGroupIds, this.selectedGroupIds))
        : [...res.data.assignedGroupIds];
      this._emitLoaded(res.data.assignedGroupIds, "selling-plans-loaded");
      this._emitDirtyChange(this._selectedIds);
    } catch (err) {
      if (this.isConnected && seq === this.#loadSeq) {
        this._errorMessage =
          err instanceof Error
            ? err.message
            : localizeTerm(this, "merchelloSubscriptions_loadSellingPlansError", "Failed to load selling plan groups.");
      }
    } finally {
      if (this.isConnected && seq === this.#loadSeq) {
        this._loading = false;
      }
    }
  }

  private _toggleGroup(groupId: string, checked: boolean): void {
    if (!this._canWrite) return;
    const base = this._effectiveSelectedIds;
    let nextIds: string[];
    if (checked) {
      nextIds = base.includes(groupId) ? [...base] : [...base, groupId];
    } else {
      nextIds = base.filter((id) => id !== groupId);
    }
    this._selectedIds = nextIds;
    this._emitDirtyChange(nextIds);
  }

  public async saveIfDirty(showToast = false): Promise<{ saved: boolean; error?: string }> {
    if (!this.hasUnsavedChanges || !this.productRootId || !this._canWrite) {
      return { saved: true };
    }
    if (this._saving) {
      return { saved: false, error: localizeTerm(this, "merchelloCommon_saving", "Saving...") };
    }

    this._saving = true;
    try {
      const { added, removed } = getIdChanges(this._data?.assignedGroupIds, this._effectiveSelectedIds);
      const { data, error } = await MerchelloApi.changeProductSellingPlans(this.productRootId, {
        addSellingPlanGroupIds: added,
        removeSellingPlanGroupIds: removed,
      });
      if (!this.isConnected) return { saved: false };
      if (error || !data) {
        const message =
          error?.message ??
          localizeTerm(this, "merchelloSubscriptions_unableToSaveProductPlans", "Unable to save selling plans.");
        if (showToast) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloStatus_error", "Error"),
              message,
            },
          });
        }
        return { saved: false, error: message };
      }

      this._data = data;
      this._selectedIds = [...data.assignedGroupIds];
      this._emitLoaded(data.assignedGroupIds, "selling-plans-saved");
      this._emitDirtyChange(this._selectedIds);
      if (showToast) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_productPlansSavedHeadline", "Selling plans updated"),
            message: localizeTerm(
              this,
              "merchelloSubscriptions_productPlansSavedMessage",
              "Subscribe & Save options updated for this product.",
            ),
          },
        });
      }
      return { saved: true };
    } finally {
      if (this.isConnected) {
        this._saving = false;
      }
    }
  }

  private _describeGroup(group: SellingPlanGroupDto): string {
    const mode = group.allowOneTimePurchase
      ? localizeTerm(this, "merchelloSubscriptions_oneTimeOrSubscribe", "One-Time or Subscribe")
      : localizeTerm(this, "merchelloSubscriptions_subscriptionOnly", "Subscription Only");
    const planBits = group.sellingPlans.map((p) => {
      const dt = normalizeSellingPlanDiscountType(p.pricingAdjustmentType);
      let disc = "";
      if (dt === "Percentage" && p.pricingAdjustmentValue > 0) {
        disc = ` (${localizeTerm(this, "merchelloSubscriptions_percentOffSummary", "%0%% off", formatNumber(p.pricingAdjustmentValue))})`;
      } else if (dt === "FixedAmount" && p.pricingAdjustmentValue > 0) {
        disc = ` (${localizeTerm(this, "merchelloSubscriptions_fixedAmountOffSummary", "%0% off", formatCurrency(p.pricingAdjustmentValue, this._currencyCode))})`;
      } else if (dt === "FixedPrice") {
        disc = ` (${localizeTerm(this, "merchelloSubscriptions_fixedPriceSummary", "Fixed %0%", formatCurrency(p.pricingAdjustmentValue, this._currencyCode))})`;
      }
      const trial =
        p.trialDays && p.trialDays > 0
          ? ` [${
              p.isZeroUpfrontTrial
                ? localizeTerm(
                    this,
                    "merchelloSubscriptions_zeroUpfrontTrialSummary",
                    "%0% today (%1%-day trial)",
                    formatCurrency(0, this._currencyCode),
                    formatNumber(p.trialDays),
                  )
                : localizeTerm(
                    this,
                    "merchelloSubscriptions_trialDaysSummary",
                    "%0%-day trial",
                    formatNumber(p.trialDays),
                  )
            }]`
          : "";
      return `${p.name}${disc}${trial}`;
    });
    return `${mode} — ${planBits.join(", ")}`;
  }

  override render() {
    if (!this.productRootId) return nothing;
    const available = this._data?.availableGroups ?? [];
    const hasChanges = this.hasUnsavedChanges;
    const manageHref = getSubscriptionsListHref("selling-plans");
    const manageLabel = localizeTerm(this, "merchelloSubscriptions_manageSellingPlans", "Manage Selling Plans");

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_productSellingPlansHeadline", "Subscribe & Save Selling Plans")}>
        <div slot="header-actions" class="header-actions">
          <uui-button compact look="secondary" label=${manageLabel} href=${manageHref}>
            ${manageLabel}
          </uui-button>
          ${hasChanges && this._canWrite
            ? html`
                <uui-button
                  compact
                  look="primary"
                  color="positive"
                  .state=${this._saving ? "waiting" : undefined}
                  label=${localizeTerm(this, "merchelloSubscriptions_saveSellingPlans", "Save Selling Plans")}
                  ?disabled=${this._saving}
                  @click=${() => void this.saveIfDirty(true)}
                >
                  ${localizeTerm(this, "merchelloSubscriptions_saveSellingPlans", "Save Selling Plans")}
                </uui-button>
              `
            : nothing}
        </div>

        <p class="desc">
          ${localizeTerm(
            this,
            "merchelloSubscriptions_productSellingPlansDesc",
            "Attach reusable Subscribe & Save groups so shoppers can choose One-Time Purchase or recurring discounts. Manage groups under Subscriptions → Selling Plans.",
          )}
        </p>

        ${this._errorMessage
          ? html`
              <div class="error-banner" role="alert">
                <span>${this._errorMessage}</span>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${() => void this._load()}
                >
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            `
          : this._loading
            ? html`<div class="loading-row"><uui-loader></uui-loader></div>`
            : available.length === 0
              ? html`
                  <p class="empty">
                    ${localizeTerm(
                      this,
                      "merchelloSubscriptions_noAvailableSellingPlanGroups",
                      "No selling plan groups configured yet. Create one under Subscriptions → Selling Plans.",
                    )}
                    <a class="manage-link" href=${manageHref}>${manageLabel}</a>
                  </p>
                `
              : html`
                  <div class="group-list">
                    ${available.map((group) => {
                      const checked = this._effectiveSelectedIds.includes(group.id);
                      return html`
                        <label class="group-option ${!this._canWrite ? "readonly" : ""}">
                          <uui-checkbox
                            label=${group.name}
                            .checked=${live(checked)}
                            ?disabled=${!this._canWrite || this._saving}
                            @change=${(e: Event) =>
                              this._toggleGroup(group.id, (e.target as HTMLInputElement).checked)}
                          >
                            <uui-visually-hidden>${group.name}</uui-visually-hidden>
                          </uui-checkbox>
                          <div class="group-meta">
                            <div class="group-title">
                              <strong>${group.name}</strong>
                              ${!group.isActive
                                ? html`<span class="badge default">${localizeTerm(this, "merchelloCommon_inactive", "Inactive")}</span>`
                                : nothing}
                            </div>
                            <div class="group-subtext">${this._describeGroup(group)}</div>
                          </div>
                        </label>
                      `;
                    })}
                  </div>
                `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
      .header-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .desc,
      .empty {
        margin: 0 0 var(--uui-size-space-3);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .manage-link {
        margin-inline-start: var(--uui-size-space-2);
        color: var(--uui-color-interactive);
        font-weight: 600;
      }

      .loading-row {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-4);
      }

      .error-banner {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .group-list {
        display: grid;
        gap: var(--uui-size-space-3);
      }

      .group-option {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        cursor: pointer;
      }

      .group-option.readonly {
        cursor: default;
        opacity: 0.85;
      }

      .group-meta {
        display: grid;
        gap: 2px;
      }

      .group-title {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .group-subtext {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-selling-plans-panel": MerchelloProductSellingPlansPanelElement;
  }
}
