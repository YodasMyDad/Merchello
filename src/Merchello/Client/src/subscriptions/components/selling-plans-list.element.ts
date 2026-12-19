import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import {
  normalizeBillingInterval,
  normalizeSellingPlanDiscountType,
  type BillingInterval,
  type SellingPlanDiscountType,
  type SellingPlanGroupDto,
  type UpdateSellingPlanDto,
} from "@subscriptions/types/subscription.types.js";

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

function createEmptyPlanRow(): EditableSellingPlanRow {
  return {
    name: "Deliver every month (Save 10%)",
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

@customElement("merchello-selling-plans-list")
export class MerchelloSellingPlansListElement extends UmbElementMixin(LitElement) {
  @state() private _loading = true;
  @state() private _saving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _groups: SellingPlanGroupDto[] = [];
  @state() private _isEditing = false;
  @state() private _editingId: string | null = null;
  @state() private _name = "";
  @state() private _merchantCode = "";
  @state() private _description = "";
  @state() private _allowOneTimePurchase = true;
  @state() private _isActive = true;
  @state() private _sortOrder = 0;
  @state() private _plans: EditableSellingPlanRow[] = [];

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadId = 0;

  private readonly _onStoreChanged = (): void => {
    this._closeEditor();
    void this._loadGroups();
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
    window.addEventListener("merchello:store-changed", this._onStoreChanged);
    void this._loadGroups();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this._onStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
  }

  private async _loadGroups(): Promise<void> {
    const reqId = ++this.#loadId;
    this._loading = true;
    this._errorMessage = null;
    try {
      const { data, error } = await MerchelloApi.getSellingPlanGroups(true);
      if (!this.isConnected || reqId !== this.#loadId) return;
      if (error) {
        this._errorMessage = error.message;
      } else {
        this._groups = data ?? [];
      }
    } finally {
      if (this.isConnected && reqId === this.#loadId) {
        this._loading = false;
      }
    }
  }

  private _openCreate(): void {
    this._isEditing = true;
    this._editingId = null;
    this._name = "";
    this._merchantCode = "";
    this._description = "";
    this._allowOneTimePurchase = true;
    this._isActive = true;
    this._sortOrder = this._groups.length;
    this._plans = [createEmptyPlanRow()];
  }

  private _openEdit(group: SellingPlanGroupDto): void {
    this._isEditing = true;
    this._editingId = group.id;
    this._name = group.name;
    this._merchantCode = group.merchantCode ?? "";
    this._description = group.description ?? "";
    this._allowOneTimePurchase = group.allowOneTimePurchase;
    this._isActive = group.isActive;
    this._sortOrder = group.sortOrder;
    this._plans = group.sellingPlans.map((p) => ({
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
    }));
    if (this._plans.length === 0) {
      this._plans = [createEmptyPlanRow()];
    }
  }

  private _closeEditor(): void {
    this._isEditing = false;
    this._editingId = null;
    this._plans = [];
  }

  private _updatePlan(index: number, patch: Partial<EditableSellingPlanRow>): void {
    this._plans = this._plans.map((p, i) => (i === index ? { ...p, ...patch } : p));
  }

  private _addPlan(): void {
    this._plans = [...this._plans, createEmptyPlanRow()];
  }

  private _removePlan(index: number): void {
    if (this._plans.length <= 1) return;
    this._plans = this._plans.filter((_, i) => i !== index);
  }

  private async _saveGroup(): Promise<void> {
    if (this._saving || !this._canWrite) return;
    if (!this._name.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_validationError", "Validation Error"),
          message: localizeTerm(this, "merchelloSubscriptions_sellingPlanGroupNameRequired", "Group name is required."),
        },
      });
      return;
    }

    const mappedPlans: UpdateSellingPlanDto[] = this._plans.map((p, idx) => ({
      id: p.id ?? null,
      name: p.name.trim(),
      description: p.description.trim() || null,
      billingInterval: p.billingInterval,
      billingIntervalCount: Math.max(1, Number(p.billingIntervalCount) || 1),
      pricingAdjustmentType: p.pricingAdjustmentType,
      pricingAdjustmentValue: Math.max(0, Number(p.pricingAdjustmentValue) || 0),
      trialDays: p.trialDays > 0 ? p.trialDays : null,
      isZeroUpfrontTrial: p.trialDays > 0 && p.isZeroUpfrontTrial,
      stripePriceId: p.stripePriceId.trim() || null,
      payPalPlanId: p.payPalPlanId.trim() || null,
      braintreePlanId: p.braintreePlanId.trim() || null,
      isActive: p.isActive,
      sortOrder: idx,
    }));

    const payload = {
      name: this._name.trim(),
      merchantCode: this._merchantCode.trim() || null,
      description: this._description.trim() || null,
      allowOneTimePurchase: this._allowOneTimePurchase,
      isActive: this._isActive,
      sortOrder: this._sortOrder,
      sellingPlans: mappedPlans,
    };

    this._saving = true;
    try {
      const res = this._editingId
        ? await MerchelloApi.updateSellingPlanGroup(this._editingId, payload)
        : await MerchelloApi.createSellingPlanGroup(payload);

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
          headline: localizeTerm(this, "merchelloSubscriptions_sellingPlanSavedHeadline", "Selling plan group saved"),
          message: localizeTerm(this, "merchelloSubscriptions_sellingPlanSavedMessage", "Subscribe & Save options updated."),
        },
      });
      this._closeEditor();
      await this._loadGroups();
    } finally {
      if (this.isConnected) {
        this._saving = false;
      }
    }
  }

  private async _deleteGroup(group: SellingPlanGroupDto): Promise<void> {
    if (this._saving || !this._canWrite) return;
    if (this.#modalManager) {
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
      if (this._editingId === group.id) {
        this._closeEditor();
      }
      await this._loadGroups();
    } finally {
      if (this.isConnected) {
        this._saving = false;
      }
    }
  }

  private _formatDiscountSummary(type: SellingPlanDiscountType, value: number): string {
    const norm = normalizeSellingPlanDiscountType(type);
    if (norm === "Percentage" && value > 0) return `${value}% off`;
    if (norm === "FixedAmount" && value > 0) return `-${value} off`;
    if (norm === "FixedPrice") return `Fixed ${value}`;
    return localizeTerm(this, "merchelloSubscriptions_noDiscount", "Standard price");
  }

  override render() {
    return html`
      <div class="selling-plans-layout">
        <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_sellingPlanGroupsHeadline", "Subscribe & Save Selling Plan Groups (%0%)", this._groups.length)}>
          <div slot="header-actions" class="header-actions">
            ${this._canWrite
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloSubscriptions_createSellingPlanGroup", "Create Selling Plan Group")}
                    @click=${() => this._openCreate()}
                  >
                    ${localizeTerm(this, "merchelloSubscriptions_createSellingPlanGroup", "Create Selling Plan Group")}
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

          <p class="intro-note">
            ${localizeTerm(
              this,
              "merchelloSubscriptions_sellingPlanGroupsDesc",
              "Define reusable Subscribe & Save frequencies, recurring discounts, and $0 free trials, then attach groups to any product.",
            )}
          </p>

          ${this._errorMessage
            ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
            : nothing}

          ${this._loading
            ? html`<div class="loading-row"><uui-loader></uui-loader></div>`
            : this._groups.length === 0
              ? html`
                  <p class="empty-state">
                    ${localizeTerm(
                      this,
                      "merchelloSubscriptions_noSellingPlanGroups",
                      "No selling plan groups yet. Create one to offer One-Time vs Subscribe & Save options on products.",
                    )}
                  </p>
                `
              : html`
                  <div class="table-container">
                    <uui-table class="merchello-table">
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_purchaseMode", "Purchase Mode")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_plansColumn", "Plans")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_productsColumn", "Products")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._groups.map(
                        (g) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <strong>${g.name}</strong>
                              ${g.merchantCode ? html`<div class="subtext"><code>${g.merchantCode}</code></div>` : nothing}
                            </uui-table-cell>
                            <uui-table-cell>
                              <uui-tag look="secondary">
                                ${g.allowOneTimePurchase
                                  ? localizeTerm(this, "merchelloSubscriptions_oneTimeOrSubscribe", "One-Time or Subscribe")
                                  : localizeTerm(this, "merchelloSubscriptions_subscriptionOnly", "Subscription Only")}
                              </uui-tag>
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
                                          ? ` • ${p.isZeroUpfrontTrial ? "$0 " : ""}${p.trialDays}d trial`
                                          : ""}
                                      </span>
                                    </div>
                                  `,
                                )}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>${g.assignedProductCount}</uui-table-cell>
                            <uui-table-cell>
                              <uui-tag color=${g.isActive ? "positive" : "default"}>
                                ${g.isActive
                                  ? localizeTerm(this, "merchelloStatus_active", "Active")
                                  : localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
                              </uui-tag>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div class="row-actions">
                                ${this._canWrite
                                  ? html`
                                      <uui-button
                                        compact
                                        look="secondary"
                                        label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                        @click=${() => this._openEdit(g)}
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
                                    `
                                  : nothing}
                              </div>
                            </uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  </div>
                `}
        </uui-box>

        ${this._isEditing ? this._renderEditor() : nothing}
      </div>
    `;
  }

  private _renderEditor() {
    return html`
      <uui-box
        headline=${this._editingId
          ? localizeTerm(this, "merchelloSubscriptions_editSellingPlanGroup", "Edit Selling Plan Group")
          : localizeTerm(this, "merchelloSubscriptions_createSellingPlanGroup", "Create Selling Plan Group")}
      >
        <div slot="header-actions" class="header-actions">
          <uui-button
            look="outline"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => this._closeEditor()}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloCommon_save", "Save")}
            ?disabled=${this._saving}
            @click=${() => void this._saveGroup()}
          >
            ${localizeTerm(this, "merchelloCommon_save", "Save")}
          </uui-button>
        </div>

        <div class="editor-grid">
          <uui-form-layout-item>
            <uui-label slot="label" required>${localizeTerm(this, "merchelloSubscriptions_groupNameLabel", "Group Name")}</uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloSubscriptions_groupNameLabel", "Group Name")}
              placeholder="Subscribe & Save"
              .value=${this._name}
              @input=${(e: Event) => (this._name = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloSubscriptions_merchantCodeLabel", "Merchant Code (optional)")}</uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloSubscriptions_merchantCodeLabel", "Merchant Code (optional)")}
              placeholder="coffee-subscribe-save"
              .value=${this._merchantCode}
              @input=${(e: Event) => (this._merchantCode = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloCommon_description", "Description")}</uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloCommon_description", "Description")}
              placeholder="Save on auto-delivered refills. Skip or cancel anytime."
              .value=${this._description}
              @input=${(e: Event) => (this._description = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>
        </div>

        <div class="toggles-row">
          <uui-toggle
            label=${localizeTerm(this, "merchelloSubscriptions_allowOneTimeToggle", "Allow one-time purchase alongside subscription plans")}
            .checked=${this._allowOneTimePurchase}
            @change=${(e: Event) => (this._allowOneTimePurchase = (e.target as HTMLInputElement).checked)}
          ></uui-toggle>
          <uui-toggle
            label=${localizeTerm(this, "merchelloCommon_active", "Active")}
            .checked=${this._isActive}
            @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
          ></uui-toggle>
        </div>

        <div class="plans-header">
          <h4>${localizeTerm(this, "merchelloSubscriptions_sellingPlansListHeading", "Subscription Plans (%0%)", this._plans.length)}</h4>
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
                      @change=${(e: Event) => this._updatePlan(idx, { isActive: (e.target as HTMLInputElement).checked })}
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
                    <uui-label slot="label" required>${localizeTerm(this, "merchelloSubscriptions_planNameLabel", "Plan Label")}</uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloSubscriptions_planNameLabel", "Plan Label")}
                      .value=${plan.name}
                      @input=${(e: Event) => this._updatePlan(idx, { name: (e.target as HTMLInputElement).value })}
                    ></uui-input>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-label slot="label">${localizeTerm(this, "merchelloProducts_billingInterval", "Billing Interval")}</uui-label>
                    <uui-select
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
                    <uui-label slot="label">${localizeTerm(this, "merchelloProducts_intervalCount", "Interval Count")}</uui-label>
                    <uui-input
                      type="number"
                      min="1"
                      label=${localizeTerm(this, "merchelloProducts_intervalCount", "Interval Count")}
                      .value=${String(plan.billingIntervalCount)}
                      @input=${(e: Event) =>
                        this._updatePlan(idx, {
                          billingIntervalCount: Math.max(1, Number((e.target as HTMLInputElement).value) || 1),
                        })}
                    ></uui-input>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-label slot="label">${localizeTerm(this, "merchelloSubscriptions_discountTypeLabel", "Discount Type")}</uui-label>
                    <uui-select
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
                          <uui-label slot="label">${localizeTerm(this, "merchelloSubscriptions_discountValueLabel", "Discount Value")}</uui-label>
                          <uui-input
                            type="number"
                            min="0"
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
                    <uui-label slot="label">${localizeTerm(this, "merchelloProducts_freeTrialDays", "Free Trial Days")}</uui-label>
                    <uui-input
                      type="number"
                      min="0"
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
                            "merchelloSubscriptions_zeroUpfrontTrialToggle",
                            "$0 upfront free trial (collect payment method on file today, charge recurring price after trial ends)",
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
                    <uui-label slot="label">${localizeTerm(this, "merchelloProducts_stripePriceId", "Stripe Price ID (optional)")}</uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloProducts_stripePriceId", "Stripe Price ID (optional)")}
                      placeholder="price_..."
                      .value=${plan.stripePriceId}
                      @input=${(e: Event) => this._updatePlan(idx, { stripePriceId: (e.target as HTMLInputElement).value })}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">${localizeTerm(this, "merchelloProducts_payPalPlanId", "PayPal Plan ID (optional)")}</uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloProducts_payPalPlanId", "PayPal Plan ID (optional)")}
                      placeholder="P-..."
                      .value=${plan.payPalPlanId}
                      @input=${(e: Event) => this._updatePlan(idx, { payPalPlanId: (e.target as HTMLInputElement).value })}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">${localizeTerm(this, "merchelloProducts_braintreePlanId", "Braintree Plan ID")}</uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloProducts_braintreePlanId", "Braintree Plan ID")}
                      placeholder="monthly_plan"
                      .value=${plan.braintreePlanId}
                      @input=${(e: Event) => this._updatePlan(idx, { braintreePlanId: (e.target as HTMLInputElement).value })}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>
              </div>
            `,
          )}
        </div>
      </uui-box>
    `;
  }

  static override readonly styles = [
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
      .intro-note {
        margin: 0 0 var(--uui-size-space-4);
        color: var(--uui-color-text-alt);
      }
      .loading-row {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }
      .empty-state {
        color: var(--uui-color-text-alt);
        margin: var(--uui-size-space-4) 0;
      }
      .error-banner {
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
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
      .row-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        align-items: center;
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
        margin: var(--uui-size-space-4) 0;
      }
      .plans-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
        margin: var(--uui-size-space-5) 0 var(--uui-size-space-3);
      }
      .plans-header h4 {
        margin: 0;
      }
      .plan-cards {
        display: grid;
        gap: var(--uui-size-space-4);
      }
      .plan-card {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-4);
        display: grid;
        gap: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
      }
      .plan-card-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
      }
      .trial-toggle-row {
        padding-top: var(--uui-size-space-2);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-selling-plans-list": MerchelloSellingPlansListElement;
  }
}
