import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  normalizeBillingInterval,
  normalizeSellingPlanDiscountType,
  type BillingInterval,
  type SellingPlanDiscountType,
  type UpdateSellingPlanDto,
} from "@subscriptions/types/subscription.types.js";
import type {
  SellingPlanGroupModalData,
  SellingPlanGroupModalValue,
} from "@subscriptions/modals/selling-plan-group-modal.token.js";

interface EditableSellingPlanRow {
  id?: string | null;
  name: string;
  description: string;
  billingInterval: 1 | 7 | 30 | 365;
  billingIntervalCount: number;
  pricingAdjustmentType: 0 | 10 | 20 | 30;
  pricingAdjustmentValue: number;
  trialDays: number;
  isZeroUpfrontTrial: boolean;
  stripePriceId: string;
  payPalPlanId: string;
  braintreePlanId: string;
  isActive: boolean;
}

function toIntervalNumber(interval: BillingInterval | number | string): 1 | 7 | 30 | 365 {
  switch (normalizeBillingInterval(interval)) {
    case "Daily":
      return 1;
    case "Weekly":
      return 7;
    case "Yearly":
      return 365;
    default:
      return 30;
  }
}

function toDiscountTypeNumber(type: SellingPlanDiscountType | number | string): 0 | 10 | 20 | 30 {
  switch (normalizeSellingPlanDiscountType(type)) {
    case "Percentage":
      return 10;
    case "FixedAmount":
      return 20;
    case "FixedPrice":
      return 30;
    default:
      return 0;
  }
}

@customElement("merchello-selling-plan-group-modal")
export class MerchelloSellingPlanGroupModalElement extends UmbModalBaseElement<
  SellingPlanGroupModalData,
  SellingPlanGroupModalValue
> {
  @state() private _saving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _name = "";
  @state() private _merchantCode = "";
  @state() private _description = "";
  @state() private _allowOneTimePurchase = true;
  @state() private _isActive = true;
  @state() private _sortOrder = 0;
  @state() private _plans: EditableSellingPlanRow[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    const existing = this.data?.group;
    if (existing) {
      this._name = existing.name;
      this._merchantCode = existing.merchantCode ?? "";
      this._description = existing.description ?? "";
      this._allowOneTimePurchase = existing.allowOneTimePurchase;
      this._isActive = existing.isActive;
      this._sortOrder = existing.sortOrder;
      this._plans =
        existing.sellingPlans.length > 0
          ? existing.sellingPlans.map((p) => ({
              id: p.id,
              name: p.name,
              description: p.description ?? "",
              billingInterval: toIntervalNumber(p.billingInterval),
              billingIntervalCount: Math.max(1, p.billingIntervalCount),
              pricingAdjustmentType: toDiscountTypeNumber(p.pricingAdjustmentType),
              pricingAdjustmentValue: p.pricingAdjustmentValue ?? 0,
              trialDays: p.trialDays ?? 0,
              isZeroUpfrontTrial: Boolean(p.isZeroUpfrontTrial),
              stripePriceId: p.stripePriceId ?? "",
              payPalPlanId: p.payPalPlanId ?? "",
              braintreePlanId: p.braintreePlanId ?? "",
              isActive: p.isActive,
            }))
          : [this._createEmptyPlanRow()];
    } else {
      this._sortOrder = this.data?.defaultSortOrder ?? 0;
      this._plans = [this._createEmptyPlanRow()];
    }
  }

  private _createEmptyPlanRow(): EditableSellingPlanRow {
    return {
      name: localizeTerm(
        this,
        "merchelloSubscriptions_defaultPlanName",
        "Deliver every month (Save 10%)",
      ),
      description: "",
      billingInterval: 30,
      billingIntervalCount: 1,
      pricingAdjustmentType: 10,
      pricingAdjustmentValue: 10,
      trialDays: 0,
      isZeroUpfrontTrial: false,
      stripePriceId: "",
      payPalPlanId: "",
      braintreePlanId: "",
      isActive: true,
    };
  }

  private get _currencyCode(): string {
    return this.data?.currencyCode || "USD";
  }

  private _updatePlan(index: number, patch: Partial<EditableSellingPlanRow>): void {
    this._plans = this._plans.map((p, i) => (i === index ? { ...p, ...patch } : p));
  }

  private _addPlan(): void {
    this._plans = [...this._plans, this._createEmptyPlanRow()];
  }

  private _removePlan(index: number): void {
    if (this._plans.length <= 1) return;
    this._plans = this._plans.filter((_, i) => i !== index);
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    if (this._saving) return;

    this._errorMessage = null;
    const trimmedName = this._name.trim();
    if (!trimmedName) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSubscriptions_sellingPlanGroupNameRequired",
        "Group name is required.",
      );
      return;
    }

    for (let i = 0; i < this._plans.length; i++) {
      const p = this._plans[i];
      if (!p.name.trim()) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planNameRequired",
          "Plan #%0% requires a label.",
          i + 1,
        );
        return;
      }
      if (p.pricingAdjustmentType === 10 && (p.pricingAdjustmentValue < 0 || p.pricingAdjustmentValue > 100)) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planPercentageRangeError",
          "Plan #%0% percentage discount must be between 0 and 100.",
          i + 1,
        );
        return;
      }
      if (p.billingIntervalCount < 1 || p.billingIntervalCount > 365) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planIntervalCountRangeError",
          "Plan #%0% interval count must be between 1 and 365.",
          i + 1,
        );
        return;
      }
      if (p.trialDays < 0 || p.trialDays > 365) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planTrialDaysRangeError",
          "Plan #%0% trial days must be between 0 and 365.",
          i + 1,
        );
        return;
      }
    }

    const mappedPlans: UpdateSellingPlanDto[] = this._plans.map((p, idx) => ({
      id: p.id ?? null,
      name: p.name.trim(),
      description: p.description.trim() || null,
      billingInterval: p.billingInterval,
      billingIntervalCount: Math.max(1, Math.min(365, Math.floor(Number(p.billingIntervalCount) || 1))),
      pricingAdjustmentType: p.pricingAdjustmentType,
      pricingAdjustmentValue: Math.max(0, Number(p.pricingAdjustmentValue) || 0),
      trialDays: p.trialDays > 0 ? Math.min(365, Math.floor(p.trialDays)) : null,
      isZeroUpfrontTrial: p.trialDays > 0 && p.isZeroUpfrontTrial,
      stripePriceId: p.stripePriceId.trim() || null,
      payPalPlanId: p.payPalPlanId.trim() || null,
      braintreePlanId: p.braintreePlanId.trim() || null,
      isActive: p.isActive,
      sortOrder: idx,
    }));

    const payload = {
      name: trimmedName,
      merchantCode: this._merchantCode.trim() || null,
      description: this._description.trim() || null,
      allowOneTimePurchase: this._allowOneTimePurchase,
      isActive: this._isActive,
      sortOrder: this._sortOrder,
      sellingPlans: mappedPlans,
    };

    this._saving = true;
    try {
      const editingId = this.data?.group?.id;
      const res = editingId
        ? await MerchelloApi.updateSellingPlanGroup(editingId, payload)
        : await MerchelloApi.createSellingPlanGroup(payload);

      if (!this.isConnected) return;
      if (res.error || !res.data) {
        this._errorMessage =
          res.error?.message ??
          localizeTerm(this, "merchelloStatus_error", "Error");
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_sellingPlanSavedHeadline", "Selling plan group saved"),
          message: localizeTerm(this, "merchelloSubscriptions_sellingPlanSavedMessage", "Subscribe & Save options updated."),
        },
      });
      this.value = { saved: true, group: res.data };
      this.modalContext?.submit();
    } finally {
      if (this.isConnected) {
        this._saving = false;
      }
    }
  }

  override render() {
    const isEdit = Boolean(this.data?.group?.id);
    const headline = isEdit
      ? localizeTerm(this, "merchelloSubscriptions_editSellingPlanGroup", "Edit Selling Plan Group")
      : localizeTerm(this, "merchelloSubscriptions_createSellingPlanGroup", "Create Selling Plan Group");
    const zeroFormatted = formatCurrency(0, this._currencyCode);

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <uui-form>
            <form id="selling-plan-group-form" @submit=${this._handleSubmit}>
              <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_groupDetailsHeading", "Group Details")}>
                <div class="editor-grid">
                  <uui-form-layout-item>
                    <uui-label slot="label" for="spg-name" required>
                      ${localizeTerm(this, "merchelloSubscriptions_groupNameLabel", "Group Name")}
                    </uui-label>
                    <uui-input
                      id="spg-name"
                      required
                      ${umbFocus()}
                      label=${localizeTerm(this, "merchelloSubscriptions_groupNameLabel", "Group Name")}
                      placeholder=${localizeTerm(this, "merchelloSubscriptions_groupNamePlaceholder", "Subscribe & Save")}
                      .value=${this._name}
                      @input=${(e: Event) => (this._name = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-label slot="label" for="spg-merchant-code">
                      ${localizeTerm(this, "merchelloSubscriptions_merchantCodeLabel", "Merchant Code (optional)")}
                    </uui-label>
                    <uui-input
                      id="spg-merchant-code"
                      label=${localizeTerm(this, "merchelloSubscriptions_merchantCodeLabel", "Merchant Code (optional)")}
                      placeholder=${localizeTerm(this, "merchelloSubscriptions_merchantCodePlaceholder", "coffee-subscribe-save")}
                      .value=${this._merchantCode}
                      @input=${(e: Event) => (this._merchantCode = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>

                <uui-form-layout-item class="spaced-field">
                  <uui-label slot="label" for="spg-description">
                    ${localizeTerm(this, "merchelloCommon_description", "Description")}
                  </uui-label>
                  <uui-input
                    id="spg-description"
                    label=${localizeTerm(this, "merchelloCommon_description", "Description")}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloSubscriptions_groupDescPlaceholder",
                      "Save on auto-delivered refills. Skip or cancel anytime.",
                    )}
                    .value=${this._description}
                    @input=${(e: Event) => (this._description = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </uui-form-layout-item>

                <div class="toggles-row">
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloSubscriptions_allowOneTimeToggle",
                      "Allow one-time purchase alongside subscription plans",
                    )}
                    .checked=${this._allowOneTimePurchase}
                    @change=${(e: Event) => (this._allowOneTimePurchase = (e.target as HTMLInputElement).checked)}
                  ></uui-toggle>
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloCommon_active", "Active")}
                    .checked=${this._isActive}
                    @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
                  ></uui-toggle>
                </div>
              </uui-box>

              <uui-box
                class="plans-box"
                headline=${localizeTerm(this, "merchelloSubscriptions_sellingPlansListHeading", "Subscription Plans (%0%)", this._plans.length)}
              >
                <div slot="header-actions">
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSubscriptions_addPlan", "Add Plan")}
                    @click=${() => this._addPlan()}
                  >
                    ${localizeTerm(this, "merchelloSubscriptions_addPlan", "Add Plan")}
                  </uui-button>
                </div>

                <div class="plan-cards">
                  ${this._plans.map(
                    (plan, idx) => html`
                      <div class="plan-card">
                        <div class="plan-card-header">
                          <strong>${localizeTerm(this, "merchelloSubscriptions_planNumber", "Plan #%0%", idx + 1)}</strong>
                          <div class="row-actions">
                            <uui-toggle
                              label=${localizeTerm(this, "merchelloCommon_active", "Active")}
                              .checked=${plan.isActive}
                              @change=${(e: Event) =>
                                this._updatePlan(idx, { isActive: (e.target as HTMLInputElement).checked })}
                            ></uui-toggle>
                            ${this._plans.length > 1
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    color="danger"
                                    label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                    @click=${() => this._removePlan(idx)}
                                  >
                                    ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                  </uui-button>
                                `
                              : nothing}
                          </div>
                        </div>

                        <div class="plan-grid">
                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-name-${idx}" required>
                              ${localizeTerm(this, "merchelloSubscriptions_planNameLabel", "Plan Label")}
                            </uui-label>
                            <uui-input
                              id="sp-name-${idx}"
                              required
                              label=${localizeTerm(this, "merchelloSubscriptions_planNameLabel", "Plan Label")}
                              .value=${plan.name}
                              @input=${(e: Event) =>
                                this._updatePlan(idx, { name: (e.target as HTMLInputElement).value })}
                            ></uui-input>
                          </uui-form-layout-item>

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-desc-${idx}">
                              ${localizeTerm(this, "merchelloCommon_description", "Description")}
                            </uui-label>
                            <uui-input
                              id="sp-desc-${idx}"
                              label=${localizeTerm(this, "merchelloCommon_description", "Description")}
                              placeholder=${localizeTerm(
                                this,
                                "merchelloSubscriptions_planDescPlaceholder",
                                "Optional shopper-facing note",
                              )}
                              .value=${plan.description}
                              @input=${(e: Event) =>
                                this._updatePlan(idx, { description: (e.target as HTMLInputElement).value })}
                            ></uui-input>
                          </uui-form-layout-item>

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-interval-${idx}">
                              ${localizeTerm(this, "merchelloProducts_billingInterval", "Billing Interval")}
                            </uui-label>
                            <uui-select
                              id="sp-interval-${idx}"
                              label=${localizeTerm(this, "merchelloProducts_billingInterval", "Billing Interval")}
                              .options=${[
                                { name: localizeTerm(this, "merchelloProducts_intervalDaily", "Daily"), value: "1", selected: plan.billingInterval === 1 },
                                { name: localizeTerm(this, "merchelloProducts_intervalWeekly", "Weekly"), value: "7", selected: plan.billingInterval === 7 },
                                { name: localizeTerm(this, "merchelloProducts_intervalMonthly", "Monthly"), value: "30", selected: plan.billingInterval === 30 },
                                { name: localizeTerm(this, "merchelloProducts_intervalYearly", "Yearly"), value: "365", selected: plan.billingInterval === 365 },
                              ]}
                              @change=${(e: Event) =>
                                this._updatePlan(idx, {
                                  billingInterval: Number((e.target as HTMLSelectElement).value) as 1 | 7 | 30 | 365,
                                })}
                            ></uui-select>
                          </uui-form-layout-item>

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-count-${idx}">
                              ${localizeTerm(this, "merchelloProducts_intervalCount", "Interval Count")}
                            </uui-label>
                            <uui-input
                              id="sp-count-${idx}"
                              type="number"
                              min="1"
                              max="365"
                              label=${localizeTerm(this, "merchelloProducts_intervalCount", "Interval Count")}
                              .value=${String(plan.billingIntervalCount)}
                              @input=${(e: Event) =>
                                this._updatePlan(idx, {
                                  billingIntervalCount: Math.max(1, Number((e.target as HTMLInputElement).value) || 1),
                                })}
                            ></uui-input>
                          </uui-form-layout-item>

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-discount-type-${idx}">
                              ${localizeTerm(this, "merchelloSubscriptions_discountTypeLabel", "Discount Type")}
                            </uui-label>
                            <uui-select
                              id="sp-discount-type-${idx}"
                              label=${localizeTerm(this, "merchelloSubscriptions_discountTypeLabel", "Discount Type")}
                              .options=${[
                                { name: localizeTerm(this, "merchelloSubscriptions_discountNone", "No discount"), value: "0", selected: plan.pricingAdjustmentType === 0 },
                                { name: localizeTerm(this, "merchelloSubscriptions_discountPercentage", "Percentage off (%)"), value: "10", selected: plan.pricingAdjustmentType === 10 },
                                { name: localizeTerm(this, "merchelloSubscriptions_discountFixedAmount", "Fixed amount off"), value: "20", selected: plan.pricingAdjustmentType === 20 },
                                { name: localizeTerm(this, "merchelloSubscriptions_discountFixedPrice", "Fixed recurring price"), value: "30", selected: plan.pricingAdjustmentType === 30 },
                              ]}
                              @change=${(e: Event) =>
                                this._updatePlan(idx, {
                                  pricingAdjustmentType: Number((e.target as HTMLSelectElement).value) as 0 | 10 | 20 | 30,
                                })}
                            ></uui-select>
                          </uui-form-layout-item>

                          ${plan.pricingAdjustmentType !== 0
                            ? html`
                                <uui-form-layout-item>
                                  <uui-label slot="label" for="sp-discount-val-${idx}">
                                    ${localizeTerm(this, "merchelloSubscriptions_discountValueLabel", "Discount Value")}
                                  </uui-label>
                                  <uui-input
                                    id="sp-discount-val-${idx}"
                                    type="number"
                                    min="0"
                                    max=${plan.pricingAdjustmentType === 10 ? "100" : nothing}
                                    step="0.01"
                                    label=${localizeTerm(this, "merchelloSubscriptions_discountValueLabel", "Discount Value")}
                                    .value=${String(plan.pricingAdjustmentValue)}
                                    @input=${(e: Event) =>
                                      this._updatePlan(idx, {
                                        pricingAdjustmentValue: Math.max(0, Number((e.target as HTMLInputElement).value) || 0),
                                      })}
                                  ></uui-input>
                                </uui-form-layout-item>
                              `
                            : nothing}

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-trial-${idx}">
                              ${localizeTerm(this, "merchelloProducts_freeTrialDays", "Free Trial Days")}
                            </uui-label>
                            <uui-input
                              id="sp-trial-${idx}"
                              type="number"
                              min="0"
                              max="365"
                              label=${localizeTerm(this, "merchelloProducts_freeTrialDays", "Free Trial Days")}
                              .value=${String(plan.trialDays)}
                              @input=${(e: Event) => {
                                const days = Math.max(0, Number((e.target as HTMLInputElement).value) || 0);
                                this._updatePlan(idx, {
                                  trialDays: days,
                                  isZeroUpfrontTrial: days > 0 ? plan.isZeroUpfrontTrial : false,
                                });
                              }}
                            ></uui-input>
                          </uui-form-layout-item>
                        </div>

                        ${plan.trialDays > 0
                          ? html`
                              <div class="trial-toggle-row">
                                <uui-toggle
                                  label=${localizeTerm(
                                    this,
                                    "merchelloSubscriptions_zeroUpfrontTrialToggleFormatted",
                                    "%0% upfront free trial (collect payment method on file today, charge recurring price after trial ends)",
                                    zeroFormatted,
                                  )}
                                  .checked=${plan.isZeroUpfrontTrial}
                                  @change=${(e: Event) =>
                                    this._updatePlan(idx, { isZeroUpfrontTrial: (e.target as HTMLInputElement).checked })}
                                ></uui-toggle>
                              </div>
                            `
                          : nothing}

                        <div class="gateway-grid">
                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-stripe-${idx}">
                              ${localizeTerm(this, "merchelloProducts_stripePriceId", "Stripe Price ID (optional)")}
                            </uui-label>
                            <uui-input
                              id="sp-stripe-${idx}"
                              label=${localizeTerm(this, "merchelloProducts_stripePriceId", "Stripe Price ID (optional)")}
                              placeholder="price_..."
                              .value=${plan.stripePriceId}
                              @input=${(e: Event) =>
                                this._updatePlan(idx, { stripePriceId: (e.target as HTMLInputElement).value })}
                            ></uui-input>
                          </uui-form-layout-item>

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-paypal-${idx}">
                              ${localizeTerm(this, "merchelloProducts_payPalPlanId", "PayPal Plan ID (optional)")}
                            </uui-label>
                            <uui-input
                              id="sp-paypal-${idx}"
                              label=${localizeTerm(this, "merchelloProducts_payPalPlanId", "PayPal Plan ID (optional)")}
                              placeholder="P-..."
                              .value=${plan.payPalPlanId}
                              @input=${(e: Event) =>
                                this._updatePlan(idx, { payPalPlanId: (e.target as HTMLInputElement).value })}
                            ></uui-input>
                          </uui-form-layout-item>

                          <uui-form-layout-item>
                            <uui-label slot="label" for="sp-braintree-${idx}">
                              ${localizeTerm(this, "merchelloProducts_braintreePlanId", "Braintree Plan ID")}
                            </uui-label>
                            <uui-input
                              id="sp-braintree-${idx}"
                              label=${localizeTerm(this, "merchelloProducts_braintreePlanId", "Braintree Plan ID")}
                              placeholder="monthly_plan"
                              .value=${plan.braintreePlanId}
                              @input=${(e: Event) =>
                                this._updatePlan(idx, { braintreePlanId: (e.target as HTMLInputElement).value })}
                            ></uui-input>
                          </uui-form-layout-item>
                        </div>
                      </div>
                    `,
                  )}
                </div>
              </uui-box>
            </form>
          </uui-form>
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            ?disabled=${this._saving}
            @click=${this._handleCancel}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="selling-plan-group-form"
            look="primary"
            color="positive"
            .state=${this._saving ? "waiting" : undefined}
            ?disabled=${this._saving}
            label=${localizeTerm(this, "merchelloCommon_save", "Save")}
          >
            ${localizeTerm(this, "merchelloCommon_save", "Save")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .plans-box {
        margin-top: var(--uui-size-layout-1);
      }

      .spaced-field {
        margin-top: var(--uui-size-space-4);
      }

      .editor-grid,
      .plan-grid,
      .gateway-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .toggles-row {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-5);
        margin-top: var(--uui-size-space-4);
      }

      .plan-cards {
        display: grid;
        gap: var(--uui-size-space-4);
      }

      .plan-card {
        padding: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        display: grid;
        gap: var(--uui-size-space-4);
      }

      .plan-card-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
      }

      .row-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .trial-toggle-row {
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
      }
    `,
  ];
}

export default MerchelloSellingPlanGroupModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-selling-plan-group-modal": MerchelloSellingPlanGroupModalElement;
  }
}
