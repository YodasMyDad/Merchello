import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode, getStoreSettings } from "@api/store-settings.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getProductsListHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MERCHELLO_SELLING_PLAN_GROUP_MODAL } from "@subscriptions/modals/selling-plan-group-modal.token.js";
import "@shared/components/merchello-empty-state.element.js";
import {
  normalizeSellingPlanDiscountType,
  type SellingPlanDiscountType,
  type SellingPlanGroupDto,
} from "@subscriptions/types/subscription.types.js";

@customElement("merchello-selling-plans-list")
export class MerchelloSellingPlansListElement extends UmbElementMixin(LitElement) {
  @state() private _loading = true;
  @state() private _saving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _groups: SellingPlanGroupDto[] = [];
  @state() private _currencyCode = getCurrencyCode();

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadId = 0;

  private readonly _onStoreChanged = (): void => {
    void this._loadGroups(true);
  };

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
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    void this._loadGroups();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
  }

  private async _loadGroups(forceSettings = false): Promise<void> {
    const reqId = ++this.#loadId;
    this._loading = true;
    this._errorMessage = null;
    try {
      const [settings, res] = await Promise.all([
        getStoreSettings(forceSettings),
        MerchelloApi.getSellingPlanGroups(true),
      ]);
      if (!this.isConnected || reqId !== this.#loadId) return;
      this._currencyCode = settings.currencyCode || getCurrencyCode();
      if (res.error) {
        this._errorMessage = res.error.message;
      } else {
        this._groups = res.data ?? [];
      }
    } catch (err) {
      if (this.isConnected && reqId === this.#loadId) {
        this._errorMessage =
          err instanceof Error
            ? err.message
            : localizeTerm(this, "merchelloSubscriptions_loadSellingPlansError", "Failed to load selling plan groups.");
      }
    } finally {
      if (this.isConnected && reqId === this.#loadId) {
        this._loading = false;
      }
    }
  }

  private async _openEditorModal(group?: SellingPlanGroupDto): Promise<void> {
    if (!this._canWrite) return;
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloSubscriptions_modalUnavailable",
            "Modal manager is unavailable. Please refresh and try again.",
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager.open(this, MERCHELLO_SELLING_PLAN_GROUP_MODAL, {
      data: {
        group: group ?? null,
        defaultSortOrder: this._groups.length,
        currencyCode: this._currencyCode,
      },
    });

    try {
      const result = await modal.onSubmit();
      if (result?.saved) {
        await this._loadGroups();
      }
    } catch {
      // Cancelled
    }
  }

  private async _deleteGroup(group: SellingPlanGroupDto): Promise<void> {
    if (this._saving || !this._canWrite) return;
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloSubscriptions_modalUnavailable",
            "Modal manager is unavailable. Please refresh and try again.",
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSubscriptions_deleteSellingPlanHeadline", "Delete Selling Plan Group"),
        content: localizeTerm(
          this,
          "merchelloSubscriptions_deleteSellingPlanConfirm",
          'Delete "%0%"? Existing subscriptions will continue uninterrupted, but shoppers will no longer see these plans on product pages.',
          group.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });
    try {
      await modal.onSubmit();
    } catch {
      return;
    }

    this._saving = true;
    try {
      const res = await MerchelloApi.deleteSellingPlanGroup(group.id);
      if (!this.isConnected) return;
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_sellingPlanDeletedHeadline", "Selling plan group deleted"),
          message: group.name,
        },
      });
      await this._loadGroups();
    } finally {
      if (this.isConnected) {
        this._saving = false;
      }
    }
  }

  private _formatDiscountSummary(type: SellingPlanDiscountType, value: number): string {
    const norm = normalizeSellingPlanDiscountType(type);
    if (norm === "Percentage" && value > 0) {
      return localizeTerm(this, "merchelloSubscriptions_percentOffSummary", "%0%% off", formatNumber(value));
    }
    if (norm === "FixedAmount" && value > 0) {
      return localizeTerm(
        this,
        "merchelloSubscriptions_fixedAmountOffSummary",
        "%0% off",
        formatCurrency(value, this._currencyCode),
      );
    }
    if (norm === "FixedPrice") {
      return localizeTerm(
        this,
        "merchelloSubscriptions_fixedPriceSummary",
        "Fixed %0%",
        formatCurrency(value, this._currencyCode),
      );
    }
    return localizeTerm(this, "merchelloSubscriptions_noDiscount", "Standard price");
  }

  private _formatTrialSummary(trialDays: number, isZeroUpfront: boolean): string {
    if (isZeroUpfront) {
      return localizeTerm(
        this,
        "merchelloSubscriptions_zeroUpfrontTrialSummary",
        "%0% today (%1%-day trial)",
        formatCurrency(0, this._currencyCode),
        formatNumber(trialDays),
      );
    }
    return localizeTerm(this, "merchelloSubscriptions_trialDaysSummary", "%0%-day trial", formatNumber(trialDays));
  }

  override render() {
    const zeroFormatted = formatCurrency(0, this._currencyCode);
    const createLabel = localizeTerm(
      this,
      "merchelloSubscriptions_createSellingPlanGroup",
      "Create Selling Plan Group",
    );

    return html`
      <div class="selling-plans-layout">
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloSubscriptions_sellingPlanGroupsHeadline",
            "Subscribe & Save Selling Plan Groups (%0%)",
            this._groups.length,
          )}
        >
          <div slot="header-actions" class="header-actions">
            ${this._canWrite
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${createLabel}
                    @click=${() => void this._openEditorModal()}
                  >
                    ${createLabel}
                  </uui-button>
                `
              : nothing}
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
              @click=${() => void this._loadGroups()}
            >
              ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
            </uui-button>
          </div>

          <div class="onboarding-banner" role="note">
            <uui-icon name="icon-info" class="onboarding-icon"></uui-icon>
            <div class="onboarding-text">
              <strong>
                ${localizeTerm(
                  this,
                  "merchelloSubscriptions_onboardingTitle",
                  "How Subscribe & Save Selling Plans work",
                )}
              </strong>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloSubscriptions_onboardingDesc",
                  "Create a reusable group of delivery frequencies, recurring discounts, and optional free trials here, then attach it to products via Products → [Product] → Details → Subscribe & Save.",
                )}
              </span>
            </div>
            ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogRead)
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    href=${getProductsListHref()}
                    label=${localizeTerm(this, "merchelloSubscriptions_attachToProductsAction", "Go to Products")}
                  >
                    ${localizeTerm(this, "merchelloSubscriptions_attachToProductsAction", "Go to Products")}
                  </uui-button>
                `
              : nothing}
          </div>

          <p class="intro-note">
            ${localizeTerm(
              this,
              "merchelloSubscriptions_sellingPlanGroupsDescFormatted",
              "Define reusable Subscribe & Save frequencies, recurring discounts, and %0% free trials, then attach groups to any product.",
              zeroFormatted,
            )}
          </p>

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <div class="error-content">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${this._errorMessage}</span>
                  </div>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadGroups()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : nothing}

          ${this._loading
            ? html`<div class="loading-row"><uui-loader></uui-loader></div>`
            : this._groups.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-refresh"
                    headline=${localizeTerm(
                      this,
                      "merchelloSubscriptions_noSellingPlanGroupsHeadline",
                      "No selling plan groups yet",
                    )}
                    message=${localizeTerm(
                      this,
                      "merchelloSubscriptions_noSellingPlanGroups",
                      "No selling plan groups yet. Create one to offer One-Time vs Subscribe & Save options on products.",
                    )}
                  >
                    ${this._canWrite
                      ? html`
                          <uui-button
                            slot="action"
                            look="primary"
                            color="positive"
                            label=${createLabel}
                            @click=${() => void this._openEditorModal()}
                          >
                            ${createLabel}
                          </uui-button>
                        `
                      : nothing}
                  </merchello-empty-state>
                `
              : html`
                  <div class="table-container">
                    <uui-table class="merchello-table">
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_purchaseMode", "Purchase Mode")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_plansColumn", "Plans")}</uui-table-head-cell>
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloSubscriptions_productsColumn", "Products")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        ${this._canWrite
                          ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
                          : nothing}
                      </uui-table-head>
                      ${this._groups.map(
                        (g) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <strong>${g.name}</strong>
                              ${g.merchantCode ? html`<div class="subtext"><code>${g.merchantCode}</code></div>` : nothing}
                            </uui-table-cell>
                            <uui-table-cell>
                              <span class="badge ${g.allowOneTimePurchase ? "default" : "info"}">
                                ${g.allowOneTimePurchase
                                  ? localizeTerm(this, "merchelloSubscriptions_oneTimeOrSubscribe", "One-Time or Subscribe")
                                  : localizeTerm(this, "merchelloSubscriptions_subscriptionOnly", "Subscription Only")}
                              </span>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div class="plan-pills">
                                ${g.sellingPlans.map(
                                  (p) => html`
                                    <div class="plan-pill">
                                      <span>${p.name}</span>
                                      <span class="subtext">
                                        • ${this._formatDiscountSummary(p.pricingAdjustmentType, p.pricingAdjustmentValue)}
                                        ${p.trialDays && p.trialDays > 0
                                          ? ` • ${this._formatTrialSummary(p.trialDays, Boolean(p.isZeroUpfrontTrial))}`
                                          : ""}
                                      </span>
                                    </div>
                                  `,
                                )}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(g.assignedProductCount)}</uui-table-cell>
                            <uui-table-cell>
                              <span class="badge ${g.isActive ? "positive" : "default"}">
                                ${g.isActive
                                  ? localizeTerm(this, "merchelloStatus_active", "Active")
                                  : localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
                              </span>
                            </uui-table-cell>
                            ${this._canWrite
                              ? html`
                                  <uui-table-cell class="actions-col">
                                    <div class="actions-cell">
                                      <uui-button
                                        compact
                                        look="secondary"
                                        label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                        @click=${() => void this._openEditorModal(g)}
                                      >
                                        ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                      </uui-button>
                                      <uui-button
                                        compact
                                        look="outline"
                                        color="danger"
                                        label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                        ?disabled=${this._saving}
                                        @click=${() => void this._deleteGroup(g)}
                                      >
                                        ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                      </uui-button>
                                    </div>
                                  </uui-table-cell>
                                `
                              : nothing}
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  </div>
                `}
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    merchelloTableStyles,
    css`
      .selling-plans-layout {
        display: grid;
        gap: var(--uui-size-space-5);
      }

      .header-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        align-items: center;
      }

      .onboarding-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-inline-start: 4px solid var(--uui-color-interactive);
      }

      .onboarding-icon {
        color: var(--uui-color-interactive);
        flex-shrink: 0;
      }

      .onboarding-text {
        display: flex;
        flex-direction: column;
        gap: 2px;
        flex: 1;
        min-width: 240px;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .onboarding-text span {
        color: var(--uui-color-text-alt);
      }

      .intro-note {
        margin: 0 0 var(--uui-size-space-4);
        color: var(--uui-color-text-alt);
      }

      .loading-row {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }

      .error-banner {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .error-content {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .subtext {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .plan-pills {
        display: grid;
        gap: 4px;
      }

      .plan-pill {
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-selling-plans-list": MerchelloSellingPlansListElement;
  }
}
