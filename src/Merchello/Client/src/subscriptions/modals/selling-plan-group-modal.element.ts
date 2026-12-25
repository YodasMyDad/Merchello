import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode } from "@api/store-settings.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { formatCurrency, formatNumber, getCurrencyStep } from "@shared/utils/formatting.js";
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
  billingIntervalCountInput: string;
  pricingAdjustmentType: 0 | 10 | 20 | 30;
  pricingAdjustmentValue: number;
  pricingAdjustmentValueInput: string;
  trialDays: number;
  trialDaysInput: string;
  isZeroUpfrontTrial: boolean;
  freeRenewalShipping: boolean;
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
          ? existing.sellingPlans.map((p) => {
              const count = Math.max(1, p.billingIntervalCount);
              const adjVal = p.pricingAdjustmentValue ?? 0;
              const trialDays = p.trialDays ?? 0;
              return {
                id: p.id,
                name: p.name,
                description: p.description ?? "",
                billingInterval: toIntervalNumber(p.billingInterval),
                billingIntervalCount: count,
                billingIntervalCountInput: String(count),
                pricingAdjustmentType: toDiscountTypeNumber(p.pricingAdjustmentType),
                pricingAdjustmentValue: adjVal,
                pricingAdjustmentValueInput: String(adjVal),
                trialDays,
                trialDaysInput: String(trialDays),
                isZeroUpfrontTrial: Boolean(p.isZeroUpfrontTrial),
                freeRenewalShipping: Boolean(p.freeRenewalShipping),
                stripePriceId: p.stripePriceId ?? "",
                payPalPlanId: p.payPalPlanId ?? "",
                braintreePlanId: p.braintreePlanId ?? "",
                isActive: p.isActive,
              };
            })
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
      billingIntervalCountInput: "1",
      pricingAdjustmentType: 10,
      pricingAdjustmentValue: 10,
      pricingAdjustmentValueInput: "10",
      trialDays: 0,
      trialDaysInput: "0",
      isZeroUpfrontTrial: false,
      freeRenewalShipping: false,
      stripePriceId: "",
      payPalPlanId: "",
      braintreePlanId: "",
      isActive: true,
    };
  }

  private get _currencyCode(): string {
    return this.data?.currencyCode || getCurrencyCode();
  }

  private _formatPlanSummary(plan: EditableSellingPlanRow): string {
    const count = Math.max(1, Math.floor(plan.billingIntervalCount || 1));
    let cadenceText: string;
    if (count === 1) {
      switch (plan.billingInterval) {
        case 1:
          cadenceText = localizeTerm(this, "merchelloSubscriptions_summaryBillsEveryDay", "Bills daily");
          break;
        case 7:
          cadenceText = localizeTerm(this, "merchelloSubscriptions_summaryBillsEveryWeek", "Bills weekly");
          break;
        case 365:
          cadenceText = localizeTerm(this, "merchelloSubscriptions_summaryBillsEveryYear", "Bills yearly");
          break;
        default:
          cadenceText = localizeTerm(this, "merchelloSubscriptions_summaryBillsEveryMonth", "Bills every month");
          break;
      }
    } else {
      switch (plan.billingInterval) {
        case 1:
          cadenceText = localizeTerm(
            this,
            "merchelloSubscriptions_summaryBillsEveryDays",
            "Bills every %0% days",
            formatNumber(count),
          );
          break;
        case 7:
          cadenceText = localizeTerm(
            this,
            "merchelloSubscriptions_summaryBillsEveryWeeks",
            "Bills every %0% weeks",
            formatNumber(count),
          );
          break;
        case 365:
          cadenceText = localizeTerm(
            this,
            "merchelloSubscriptions_summaryBillsEveryYears",
            "Bills every %0% years",
            formatNumber(count),
          );
          break;
        default:
          cadenceText = localizeTerm(
            this,
            "merchelloSubscriptions_summaryBillsEveryMonths",
            "Bills every %0% months",
            formatNumber(count),
          );
          break;
      }
    }

    const baseLine =
      plan.trialDays > 0
        ? plan.isZeroUpfrontTrial
          ? localizeTerm(
              this,
              "merchelloSubscriptions_summaryZeroTrialThen",
              "%0%-day %1% free trial, then %2%",
              formatNumber(plan.trialDays),
              formatCurrency(0, this._currencyCode),
              cadenceText.toLowerCase(),
            )
          : localizeTerm(
              this,
              "merchelloSubscriptions_summaryTrialThen",
              "%0%-day trial, then %1%",
              formatNumber(plan.trialDays),
              cadenceText.toLowerCase(),
            )
        : cadenceText;

    const parts = [baseLine];
    if (plan.pricingAdjustmentType === 10 && plan.pricingAdjustmentValue > 0) {
      parts.push(
        localizeTerm(
          this,
          "merchelloSubscriptions_summarySavePercent",
          "Save %0%%",
          formatNumber(plan.pricingAdjustmentValue),
        ),
      );
    } else if (plan.pricingAdjustmentType === 20 && plan.pricingAdjustmentValue > 0) {
      parts.push(
        localizeTerm(
          this,
          "merchelloSubscriptions_summarySaveAmount",
          "Save %0%",
          formatCurrency(plan.pricingAdjustmentValue, this._currencyCode),
        ),
      );
    } else if (plan.pricingAdjustmentType === 30) {
      parts.push(
        localizeTerm(
          this,
          "merchelloSubscriptions_summaryFixedPrice",
          "Fixed %0%",
          formatCurrency(plan.pricingAdjustmentValue, this._currencyCode),
        ),
      );
    }

    return parts.join(" · ");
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

    const parsedPlans: Array<{
      plan: EditableSellingPlanRow;
      intervalCount: number;
      adjustmentValue: number;
      trialDays: number;
    }> = [];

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

      const rawCount = p.billingIntervalCountInput.trim();
      const parsedCount = rawCount === "" ? NaN : Number.parseInt(rawCount, 10);
      if (!Number.isFinite(parsedCount) || parsedCount < 1 || parsedCount > 365) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planIntervalCountRangeError",
          "Plan #%0% interval count must be between 1 and 365.",
          i + 1,
        );
        return;
      }

      const rawAdjustment = p.pricingAdjustmentValueInput.trim();
      const parsedAdjustment =
        p.pricingAdjustmentType === 0
          ? 0
          : rawAdjustment === ""
            ? 0
            : Number(rawAdjustment);
      if (
        p.pricingAdjustmentType === 10 &&
        (!Number.isFinite(parsedAdjustment) || parsedAdjustment < 0 || parsedAdjustment > 100)
      ) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planPercentageRangeError",
          "Plan #%0% percentage discount must be between 0 and 100.",
          i + 1,
        );
        return;
      }

      const rawTrial = p.trialDaysInput.trim();
      const parsedTrial = rawTrial === "" ? 0 : Number.parseInt(rawTrial, 10);
      if (!Number.isFinite(parsedTrial) || parsedTrial < 0 || parsedTrial > 365) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSubscriptions_planTrialDaysRangeError",
          "Plan #%0% trial days must be between 0 and 365.",
          i + 1,
        );
        return;
      }

      parsedPlans.push({
        plan: p,
        intervalCount: parsedCount,
        adjustmentValue: Math.max(0, Number.isFinite(parsedAdjustment) ? parsedAdjustment : 0),
        trialDays: parsedTrial,
      });
    }

    const mappedPlans: UpdateSellingPlanDto[] = parsedPlans.map(({ plan: p, intervalCount, adjustmentValue, trialDays }, idx) => ({
      id: p.id ?? null,
      name: p.name.trim(),
      description: p.description.trim() || null,
      billingInterval: p.billingInterval,
      billingIntervalCount: Math.max(1, Math.min(365, Math.floor(intervalCount))),
      pricingAdjustmentType: p.pricingAdjustmentType,
      pricingAdjustmentValue: adjustmentValue,
      trialDays: trialDays > 0 ? Math.min(365, Math.floor(trialDays)) : null,
      isZeroUpfrontTrial: trialDays > 0 && p.isZeroUpfrontTrial,
      freeRenewalShipping: p.freeRenewalShipping,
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
    const currencyStep = getCurrencyStep(this._currencyCode);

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
                  ${this._plans.map((plan, idx) => {
                    const discountValueLabel =
                      plan.pricingAdjustmentType === 10
                        ? localizeTerm(this, "merchelloSubscriptions_discountPercentLabel", "Discount (%)")
                        : plan.pricingAdjustmentType === 20
                          ? localizeTerm(
                              this,
                              "merchelloSubscriptions_discountAmountLabel",
                              "Discount Amount (%0%)",
                              this._currencyCode,
                            )
                          : localizeTerm(
                              this,
                              "merchelloSubscriptions_fixedRecurringPriceLabel",
                              "Fixed Recurring Price (%0%)",
                              this._currencyCode,
                            );
                    const hasGatewayOverride = Boolean(
                      plan.stripePriceId.trim() || plan.payPalPlanId.trim() || plan.braintreePlanId.trim(),
                    );
                    return html`
                      <div class="plan-card">
                        <div class="plan-card-header">
                          <div class="plan-card-title">
                            <strong>${localizeTerm(this, "merchelloSubscriptions_planNumber", "Plan #%0%", idx + 1)}</strong>
                            <span class="plan-summary-pill">${this._formatPlanSummary(plan)}</span>
                          </div>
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
                              .value=${plan.billingIntervalCountInput}
                              @input=${(e: Event) => {
                                const raw = (e.target as HTMLInputElement).value;
                                const parsed = Number.parseInt(raw.trim(), 10);
                                this._updatePlan(idx, {
                                  billingIntervalCountInput: raw,
                                  billingIntervalCount:
                                    Number.isFinite(parsed) && parsed >= 1
                                      ? Math.min(365, parsed)
                                      : plan.billingIntervalCount,
                                });
                              }}
                              @blur=${() => {
                                const parsed = Number.parseInt(plan.billingIntervalCountInput.trim(), 10);
                                const clamped = Number.isFinite(parsed) ? Math.max(1, Math.min(365, parsed)) : 1;
                                this._updatePlan(idx, {
                                  billingIntervalCount: clamped,
                                  billingIntervalCountInput: String(clamped),
                                });
                              }}
                            ></uui-input>
                            <div slot="description" class="field-hint">
                              ${localizeTerm(
                                this,
                                "merchelloSubscriptions_intervalCountHint",
                                "How often the interval repeats (e.g., Monthly + 2 bills every 2 months).",
                              )}
                            </div>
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
                                    ${discountValueLabel}
                                  </uui-label>
                                  <uui-input
                                    id="sp-discount-val-${idx}"
                                    type="number"
                                    min="0"
                                    max=${plan.pricingAdjustmentType === 10 ? "100" : nothing}
                                    step=${plan.pricingAdjustmentType === 10 ? "0.01" : currencyStep}
                                    label=${discountValueLabel}
                                    .value=${plan.pricingAdjustmentValueInput}
                                    @input=${(e: Event) => {
                                      const raw = (e.target as HTMLInputElement).value;
                                      const parsed = Number(raw.trim());
                                      this._updatePlan(idx, {
                                        pricingAdjustmentValueInput: raw,
                                        pricingAdjustmentValue:
                                          raw.trim() === ""
                                            ? 0
                                            : Number.isFinite(parsed) && parsed >= 0
                                              ? parsed
                                              : plan.pricingAdjustmentValue,
                                      });
                                    }}
                                    @blur=${() => {
                                      const raw = plan.pricingAdjustmentValueInput.trim();
                                      const parsed = raw === "" ? 0 : Number(raw);
                                      let clamped = Number.isFinite(parsed) ? Math.max(0, parsed) : 0;
                                      if (plan.pricingAdjustmentType === 10) {
                                        clamped = Math.min(100, clamped);
                                      }
                                      this._updatePlan(idx, {
                                        pricingAdjustmentValue: clamped,
                                        pricingAdjustmentValueInput: String(clamped),
                                      });
                                    }}
                                  >
                                    ${plan.pricingAdjustmentType === 10
                                      ? html`<span slot="append" class="input-unit">%</span>`
                                      : html`<span slot="prepend" class="input-unit">${this._currencyCode}</span>`}
                                  </uui-input>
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
                              .value=${plan.trialDaysInput}
                              @input=${(e: Event) => {
                                const raw = (e.target as HTMLInputElement).value;
                                const parsed = raw.trim() === "" ? 0 : Number.parseInt(raw.trim(), 10);
                                const days = Number.isFinite(parsed) ? Math.max(0, Math.min(365, parsed)) : 0;
                                this._updatePlan(idx, {
                                  trialDaysInput: raw,
                                  trialDays: days,
                                  isZeroUpfrontTrial: days > 0 ? plan.isZeroUpfrontTrial : false,
                                });
                              }}
                              @blur=${() => {
                                const raw = plan.trialDaysInput.trim();
                                const parsed = raw === "" ? 0 : Number.parseInt(raw, 10);
                                const clamped = Number.isFinite(parsed) ? Math.max(0, Math.min(365, parsed)) : 0;
                                this._updatePlan(idx, {
                                  trialDays: clamped,
                                  trialDaysInput: String(clamped),
                                  isZeroUpfrontTrial: clamped > 0 ? plan.isZeroUpfrontTrial : false,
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
                                <p class="trial-hint">
                                  ${localizeTerm(
                                    this,
                                    "merchelloSubscriptions_zeroUpfrontTrialHint",
                                    "Vaults the shopper's payment method at checkout for %0% today and automatically charges the recurring price after the trial ends.",
                                    zeroFormatted,
                                  )}
                                </p>
                              </div>
                            `
                          : nothing}

                        <div class="trial-toggle-row">
                          <uui-toggle
                            label=${localizeTerm(this, "merchelloSubscriptions_freeRenewalShippingToggle", "Free shipping on renewals")}
                            .checked=${plan.freeRenewalShipping}
                            @change=${(e: Event) =>
                              this._updatePlan(idx, { freeRenewalShipping: (e.target as HTMLInputElement).checked })}
                          ></uui-toggle>
                          <p class="trial-hint">
                            ${localizeTerm(
                              this,
                              "merchelloSubscriptions_freeRenewalShippingHint",
                              "When off, each renewal of a physical product also charges shipping, and the customer sees the full amount before they subscribe. A Stripe price or PayPal plan of your own is always charged as it is. Existing subscriptions do not change.",
                            )}
                          </p>
                        </div>

                        <details class="advanced-disclosure">
                          <summary class="advanced-summary">
                            <span>
                              ${localizeTerm(
                                this,
                                "merchelloSubscriptions_advancedGatewayOverrides",
                                "Advanced: Payment Gateway Plan Overrides",
                              )}
                            </span>
                            ${hasGatewayOverride
                              ? html`<uui-tag look="secondary">${localizeTerm(this, "merchelloCommon_active", "Active")}</uui-tag>`
                              : nothing}
                          </summary>
                          <p class="advanced-hint">
                            ${localizeTerm(
                              this,
                              "merchelloSubscriptions_advancedGatewayOverridesHint",
                              "Leave these blank to let Merchello create and manage recurring gateway prices automatically. Only enter external IDs if you pre-created plans in your payment provider dashboard.",
                            )}
                          </p>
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
                        </details>
                      </div>
                    `;
                  })}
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
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
      }

      .plan-card-title {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .plan-summary-pill {
        display: inline-flex;
        align-items: center;
        padding: 2px 10px;
        border-radius: 999px;
        background: color-mix(in srgb, var(--uui-color-interactive) 12%, var(--uui-color-surface));
        border: 1px solid color-mix(in srgb, var(--uui-color-interactive) 30%, var(--uui-color-border));
        color: var(--uui-color-text);
        font-size: 0.78rem;
        font-weight: 600;
      }

      .field-hint {
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .input-unit {
        display: inline-flex;
        align-items: center;
        padding: 0 var(--uui-size-space-2);
        font-size: 0.8rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .row-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .trial-toggle-row {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
      }

      .trial-hint {
        margin: 0;
        font-size: 0.8rem;
        color: var(--uui-color-text-alt);
      }

      .advanced-disclosure {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        padding: var(--uui-size-space-3);
      }

      .advanced-summary {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        cursor: pointer;
        font-size: 0.85rem;
        font-weight: 600;
        color: var(--uui-color-text);
        user-select: none;
      }

      .advanced-hint {
        margin: var(--uui-size-space-2) 0 var(--uui-size-space-3);
        font-size: 0.8rem;
        color: var(--uui-color-text-alt);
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
