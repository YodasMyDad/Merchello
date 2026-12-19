import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  normalizeSellingPlanDiscountType,
  type ProductSellingPlansDto,
  type SellingPlanGroupDto,
} from "@subscriptions/types/subscription.types.js";

@customElement("merchello-product-selling-plans-panel")
export class MerchelloProductSellingPlansPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) productRootId = "";

  @state() private _loading = false;
  @state() private _saving = false;
  @state() private _data: ProductSellingPlansDto | null = null;
  @state() private _selectedIds: string[] = [];

  #notificationContext?: UmbNotificationContext;
  #lastLoadedId = "";

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override updated(changedProps: Map<string, unknown>): void {
    if (changedProps.has("productRootId") && this.productRootId && this.productRootId !== this.#lastLoadedId) {
      this.#lastLoadedId = this.productRootId;
      void this._load();
    }
  }

  private async _load(): Promise<void> {
    if (!this.productRootId) return;
    this._loading = true;
    try {
      const { data, error } = await MerchelloApi.getProductSellingPlans(this.productRootId);
      if (!this.isConnected) return;
      if (!error && data) {
        this._data = data;
        this._selectedIds = [...data.assignedGroupIds];
      }
    } finally {
      if (this.isConnected) {
        this._loading = false;
      }
    }
  }

  private _toggleGroup(groupId: string, checked: boolean): void {
    if (checked) {
      if (!this._selectedIds.includes(groupId)) {
        this._selectedIds = [...this._selectedIds, groupId];
      }
    } else {
      this._selectedIds = this._selectedIds.filter((id) => id !== groupId);
    }
  }

  private async _save(): Promise<void> {
    if (!this.productRootId || this._saving) return;
    this._saving = true;
    try {
      const { data, error } = await MerchelloApi.saveProductSellingPlans(this.productRootId, this._selectedIds);
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToSaveProductPlans", "Unable to save selling plans."),
          },
        });
        return;
      }
      this._data = data;
      this._selectedIds = [...data.assignedGroupIds];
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
      const disc = dt === "Percentage" && p.pricingAdjustmentValue > 0 ? ` (${p.pricingAdjustmentValue}% off)` : "";
      const trial = p.trialDays && p.trialDays > 0 ? ` [${p.isZeroUpfrontTrial ? "$0 " : ""}${p.trialDays}d trial]` : "";
      return `${p.name}${disc}${trial}`;
    });
    return `${mode} — ${planBits.join(", ")}`;
  }

  override render() {
    if (!this.productRootId) return nothing;
    const available = this._data?.availableGroups ?? [];
    const hasChanges =
      this._data != null &&
      (this._selectedIds.length !== this._data.assignedGroupIds.length ||
        this._selectedIds.some((id) => !this._data!.assignedGroupIds.includes(id)));

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_productSellingPlansHeadline", "Subscribe & Save Selling Plans")}>
        ${hasChanges
          ? html`
              <div slot="header-actions">
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloSubscriptions_saveSellingPlans", "Save Selling Plans")}
                  ?disabled=${this._saving}
                  @click=${() => void this._save()}
                >
                  ${localizeTerm(this, "merchelloSubscriptions_saveSellingPlans", "Save Selling Plans")}
                </uui-button>
              </div>
            `
          : nothing}

        <p class="desc">
          ${localizeTerm(
            this,
            "merchelloSubscriptions_productSellingPlansDesc",
            "Attach reusable Subscribe & Save groups so shoppers can choose One-Time Purchase or recurring discounts. Manage groups under Subscriptions → Selling Plans.",
          )}
        </p>

        ${this._loading
          ? html`<uui-loader></uui-loader>`
          : available.length === 0
            ? html`
                <p class="empty">
                  ${localizeTerm(
                    this,
                    "merchelloSubscriptions_noAvailableSellingPlanGroups",
                    "No selling plan groups configured yet. Create one under Subscriptions → Selling Plans.",
                  )}
                </p>
              `
            : html`
                <div class="group-list">
                  ${available.map((group) => {
                    const checked = this._selectedIds.includes(group.id);
                    return html`
                      <label class="group-option">
                        <uui-checkbox
                          aria-label=${group.name}
                          .checked=${checked}
                          @change=${(e: Event) => this._toggleGroup(group.id, (e.target as HTMLInputElement).checked)}
                        ></uui-checkbox>
                        <div class="group-meta">
                          <div class="group-title">
                            <strong>${group.name}</strong>
                            ${!group.isActive
                              ? html`<uui-tag color="default">${localizeTerm(this, "merchelloCommon_inactive", "Inactive")}</uui-tag>`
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

  static override readonly styles = css`
    .desc,
    .empty {
      margin: 0 0 var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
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
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-selling-plans-panel": MerchelloProductSellingPlansPanelElement;
  }
}
