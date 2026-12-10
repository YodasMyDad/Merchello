import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  DiscountMethod,
  DiscountRewardType,
  DiscountRuleGroupOperator,
  DiscountValueType,
  type DiscountCouponCodeDto,
  type DiscountDetailDto,
  type DiscountRuleNode,
  type DiscountRuleProviderDto,
  type DiscountTier,
} from "@discounts/types/discount.types.js";

export interface DiscountAdvancedPatch {
  ruleTree?: DiscountRuleNode | null;
  currencyValues?: Record<string, number> | null;
  tiers?: DiscountTier[] | null;
  isBulkCodePool?: boolean;
  rewardType?: DiscountRewardType;
}

@customElement("merchello-discount-advanced-rules")
export class MerchelloDiscountAdvancedRulesElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false })
  public discount!: DiscountDetailDto;

  @property({ type: Boolean })
  public isNew = false;

  @state() private _providers: DiscountRuleProviderDto[] = [];
  @state() private _bulkCodes: DiscountCouponCodeDto[] = [];
  @state() private _isLoadingBulk = false;
  @state() private _isGeneratingBulk = false;
  @state() private _bulkCount = "25";
  @state() private _bulkPrefix = "PROMO-";
  @state() private _bulkBatch = "";
  @state() private _newCurrencyCode = "";
  @state() private _newCurrencyValue = "";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;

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
    void this._loadProviders();
    if (!this.isNew && this.discount?.id && this.discount.method === DiscountMethod.Code) {
      void this._loadBulkCodes();
    }
  }

  private async _loadProviders(): Promise<void> {
    const { data } = await MerchelloApi.getDiscountRuleProviders();
    if (this.isConnected && data) {
      this._providers = data;
    }
  }

  private async _loadBulkCodes(): Promise<void> {
    if (!this.discount?.id) return;
    this._isLoadingBulk = true;
    const { data } = await MerchelloApi.getDiscountBulkCodes(this.discount.id, { page: 1, pageSize: 50 });
    if (!this.isConnected) return;
    this._isLoadingBulk = false;
    this._bulkCodes = data?.items ?? [];
  }

  private _emit(patch: DiscountAdvancedPatch): void {
    this.dispatchEvent(
      new CustomEvent<DiscountAdvancedPatch>("advanced-change", {
        detail: patch,
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _ensureRuleTree(): DiscountRuleNode {
    return (
      this.discount.ruleTree ?? {
        nodeType: "Group",
        operator: DiscountRuleGroupOperator.All,
        children: [],
      }
    );
  }

  private _updateNodeAtPath(
    node: DiscountRuleNode,
    path: number[],
    updater: (target: DiscountRuleNode) => DiscountRuleNode | null,
  ): DiscountRuleNode | null {
    if (path.length === 0) {
      return updater(node);
    }
    const [head, ...rest] = path;
    const children = node.children ?? [];
    const nextChildren: DiscountRuleNode[] = [];
    for (let i = 0; i < children.length; i++) {
      if (i === head) {
        const updated = this._updateNodeAtPath(children[i], rest, updater);
        if (updated !== null) {
          nextChildren.push(updated);
        }
      } else {
        nextChildren.push(children[i]);
      }
    }
    return { ...node, children: nextChildren };
  }

  private _addRuleLeaf(groupPath: number[] = []): void {
    const tree = this._ensureRuleTree();
    const firstProvider = this._providers[0];
    const newLeaf: DiscountRuleNode = {
      nodeType: "Rule",
      ruleAlias: firstProvider?.alias ?? "country",
      settings: {},
      negate: false,
    };
    const next = this._updateNodeAtPath(tree, groupPath, (group) => ({
      ...group,
      children: [...(group.children ?? []), newLeaf],
    }));
    this._emit({ ruleTree: next });
  }

  private _addSubGroup(groupPath: number[] = []): void {
    const tree = this._ensureRuleTree();
    const newGroup: DiscountRuleNode = {
      nodeType: "Group",
      operator: DiscountRuleGroupOperator.Any,
      negate: false,
      children: [],
    };
    const next = this._updateNodeAtPath(tree, groupPath, (group) => ({
      ...group,
      children: [...(group.children ?? []), newGroup],
    }));
    this._emit({ ruleTree: next });
  }

  private _updateRuleNode(path: number[], patch: Partial<DiscountRuleNode>): void {
    const tree = this._ensureRuleTree();
    const next = this._updateNodeAtPath(tree, path, (target) => ({ ...target, ...patch }));
    this._emit({ ruleTree: next });
  }

  private _removeRuleNode(path: number[]): void {
    const tree = this._ensureRuleTree();
    const next = this._updateNodeAtPath(tree, path, () => null);
    this._emit({ ruleTree: next && (next.children?.length ?? 0) > 0 ? next : null });
  }

  private _addTier(): void {
    const existing = this.discount.tiers ?? [];
    this._emit({
      tiers: [
        ...existing,
        { minThreshold: 50, maxThreshold: null, valueType: DiscountValueType.Percentage, value: 10 },
      ],
    });
  }

  private _updateTier(index: number, patch: Partial<DiscountTier>): void {
    const next = (this.discount.tiers ?? []).map((t, i) => (i === index ? { ...t, ...patch } : t));
    this._emit({ tiers: next });
  }

  private _removeTier(index: number): void {
    const next = (this.discount.tiers ?? []).filter((_, i) => i !== index);
    this._emit({ tiers: next.length > 0 ? next : null });
  }

  private _addCurrencyValue(): void {
    const code = this._newCurrencyCode.trim().toUpperCase();
    const val = Number(this._newCurrencyValue);
    if (!code || !Number.isFinite(val) || val <= 0) return;
    const next = { ...(this.discount.currencyValues ?? {}), [code]: val };
    this._newCurrencyCode = "";
    this._newCurrencyValue = "";
    this._emit({ currencyValues: next });
  }

  private _removeCurrencyValue(code: string): void {
    const next = { ...(this.discount.currencyValues ?? {}) };
    delete next[code];
    this._emit({ currencyValues: Object.keys(next).length > 0 ? next : null });
  }

  private async _generateBulkCodes(): Promise<void> {
    if (!this.discount?.id) return;
    const count = Math.max(1, Math.min(5000, Number(this._bulkCount) || 25));
    this._isGeneratingBulk = true;
    const { data, error } = await MerchelloApi.generateDiscountBulkCodes(this.discount.id, {
      count,
      prefix: this._bulkPrefix.trim() || null,
      batchName: this._bulkBatch.trim() || null,
      maxRedemptions: 1,
    });
    if (!this.isConnected) return;
    this._isGeneratingBulk = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloDiscounts_generationFailed", "Generation failed"),
          message: error?.message ?? localizeTerm(this, "merchelloDiscounts_unknownError", "Unknown error"),
        },
      });
      return;
    }
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloDiscounts_bulkCodesGenerated", "Bulk codes generated"),
        message: localizeTerm(
          this,
          "merchelloDiscounts_bulkCodesGeneratedMessage",
          "Added %0% unique coupon codes.",
          data.length,
        ),
      },
    });
    this._emit({ isBulkCodePool: true });
    await this._loadBulkCodes();
  }

  private async _revokeBulkCode(code: DiscountCouponCodeDto): Promise<void> {
    if (!this.discount?.id) return;
    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloDiscounts_revokeCodeHeadline", "Revoke Coupon Code"),
          content: localizeTerm(
            this,
            "merchelloDiscounts_revokeCodeConfirm",
            "Revoke bulk coupon code \"%0%\"? Customers will no longer be able to redeem this code.",
            code.code,
          ),
          confirmLabel: localizeTerm(this, "merchelloDiscounts_revoke", "Revoke"),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }
    const { error } = await MerchelloApi.revokeDiscountBulkCode(this.discount.id, code.id);
    if (!this.isConnected) return;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloDiscounts_revokeCodeFailed", "Failed to revoke code"), message: error.message },
      });
      return;
    }
    await this._loadBulkCodes();
  }

  private _renderRuleChildren(children: DiscountRuleNode[], parentPath: number[]): unknown {
    return children.map((child, idx) => {
      const childPath = [...parentPath, idx];
      if (child.nodeType === "Group") {
        return html`
          <div class="sub-group">
            <div class="row">
              <label>
                ${localizeTerm(this, "merchelloDiscounts_nestedGroupLogic", "Nested Group Logic")}
                <select
                  .value=${child.operator ?? DiscountRuleGroupOperator.All}
                  @change=${(e: Event) =>
                    this._updateRuleNode(childPath, {
                      operator: (e.target as HTMLSelectElement).value as DiscountRuleGroupOperator,
                    })}
                >
                  <option value=${DiscountRuleGroupOperator.All}>${localizeTerm(this, "merchelloDiscounts_matchAllRules", "Match ALL rules")}</option>
                  <option value=${DiscountRuleGroupOperator.Any}>${localizeTerm(this, "merchelloDiscounts_matchAnyRule", "Match ANY rule")}</option>
                  <option value=${DiscountRuleGroupOperator.Funnel}>${localizeTerm(this, "merchelloDiscounts_sequentialFunnel", "Sequential FUNNEL")}</option>
                </select>
              </label>
              <uui-checkbox
                label=${localizeTerm(this, "merchelloDiscounts_negateGroup", "Negate group")}
                .checked=${Boolean(child.negate)}
                @change=${(e: Event) =>
                  this._updateRuleNode(childPath, { negate: (e.target as HTMLInputElement).checked })}
              ></uui-checkbox>
              <uui-button look="secondary" compact label=${localizeTerm(this, "merchelloDiscounts_addRule", "+ Add Rule")} @click=${() => this._addRuleLeaf(childPath)}></uui-button>
              <uui-button look="secondary" compact label=${localizeTerm(this, "merchelloDiscounts_addSubGroup", "+ Add Sub-Group")} @click=${() => this._addSubGroup(childPath)}></uui-button>
              <uui-button look="secondary" compact color="danger" label=${localizeTerm(this, "merchelloDiscounts_removeGroup", "Remove Group")} @click=${() => this._removeRuleNode(childPath)}></uui-button>
            </div>
            ${this._renderRuleChildren(child.children ?? [], childPath)}
          </div>
        `;
      }

      const provider = this._providers.find((p) => p.alias === child.ruleAlias);
      const settingKeys = provider?.settingKeys ?? ["value"];
      return html`
        <div class="rule-card">
          <select
            .value=${child.ruleAlias ?? ""}
            @change=${(e: Event) =>
              this._updateRuleNode(childPath, { ruleAlias: (e.target as HTMLSelectElement).value, settings: {} })}
          >
            ${this._providers.map(
              (p) => html`<option value=${p.alias}>${p.displayName} (${p.alias})</option>`,
            )}
          </select>
          ${settingKeys.map(
            (key) => html`
              <uui-input
                label=${key}
                placeholder=${key}
                .value=${child.settings?.[key] ?? ""}
                @input=${(e: Event) =>
                  this._updateRuleNode(childPath, {
                    settings: { ...(child.settings ?? {}), [key]: (e.target as HTMLInputElement).value },
                  })}
              ></uui-input>
            `,
          )}
          <uui-checkbox
            label=${localizeTerm(this, "merchelloDiscounts_negate", "Negate")}
            .checked=${Boolean(child.negate)}
            @change=${(e: Event) =>
              this._updateRuleNode(childPath, { negate: (e.target as HTMLInputElement).checked })}
          ></uui-checkbox>
          <uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloCommon_remove", "Remove")} @click=${() => this._removeRuleNode(childPath)}></uui-button>
        </div>
      `;
    });
  }

  override render() {
    if (!this.discount) return nothing;
    const tree = this.discount.ruleTree;
    const tiers = this.discount.tiers ?? [];
    const currencyEntries = Object.entries(this.discount.currencyValues ?? {});

    return html`
      <div class="stack">
        <!-- Reward Target & Bulk Code Pool Toggle -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_rewardTargetPoolMode", "Reward Target & Pool Mode")}>
          <div class="grid">
            <label>
              ${localizeTerm(this, "merchelloDiscounts_rewardType", "Reward Type")}
              <select
                .value=${this.discount.rewardType ?? DiscountRewardType.Standard}
                @change=${(e: Event) =>
                  this._emit({ rewardType: (e.target as HTMLSelectElement).value as DiscountRewardType })}
              >
                <option value=${DiscountRewardType.Standard}>${localizeTerm(this, "merchelloDiscounts_rewardStandard", "Standard (Products / Order / Shipping)")}</option>
                <option value=${DiscountRewardType.PaymentFee}>${localizeTerm(this, "merchelloDiscounts_rewardPaymentFee", "Payment Fee Waiver / Reduction")}</option>
              </select>
            </label>
            ${this.discount.method === DiscountMethod.Code
              ? html`
                  <uui-checkbox
                    label=${localizeTerm(this, "merchelloDiscounts_useBulkCodePool", "Use Bulk Coupon Code Pool (unique single-use codes)")}
                    .checked=${Boolean(this.discount.isBulkCodePool)}
                    @change=${(e: Event) => this._emit({ isBulkCodePool: (e.target as HTMLInputElement).checked })}
                  ></uui-checkbox>
                `
              : nothing}
          </div>
        </uui-box>

        <!-- Composable Rule Builder (ALL / ANY / FUNNEL) -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_composableRuleBuilder", "Composable Rule Builder (ALL / ANY / FUNNEL)")}>
          <div class="row">
            <label>
              ${localizeTerm(this, "merchelloDiscounts_groupLogic", "Group Logic")}
              <select
                .value=${tree?.operator ?? DiscountRuleGroupOperator.All}
                @change=${(e: Event) => {
                  const base = this._ensureRuleTree();
                  this._emit({
                    ruleTree: { ...base, operator: (e.target as HTMLSelectElement).value as DiscountRuleGroupOperator },
                  });
                }}
              >
                <option value=${DiscountRuleGroupOperator.All}>${localizeTerm(this, "merchelloDiscounts_matchAllRules", "Match ALL rules")}</option>
                <option value=${DiscountRuleGroupOperator.Any}>${localizeTerm(this, "merchelloDiscounts_matchAnyRule", "Match ANY rule")}</option>
                <option value=${DiscountRuleGroupOperator.Funnel}>${localizeTerm(this, "merchelloDiscounts_sequentialFunnelDetailed", "Sequential FUNNEL (filter items step-by-step)")}</option>
              </select>
            </label>
            <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addRule", "+ Add Rule")} @click=${() => this._addRuleLeaf([])}></uui-button>
            <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addSubGroup", "+ Add Sub-Group")} @click=${() => this._addSubGroup([])}></uui-button>
          </div>

          ${this._renderRuleChildren(tree?.children ?? [], [])}
        </uui-box>

        <!-- Tiered Volume / Spend Brackets -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_tieredBrackets", "Tiered Spend / Volume Brackets")}>
          ${tiers.map(
            (tier, idx) => html`
              <div class="row">
                <uui-input type="number" step="0.01" label=${localizeTerm(this, "merchelloDiscounts_minThreshold", "Min threshold")} placeholder=${localizeTerm(this, "merchelloDiscounts_minThreshold", "Min threshold")} .value=${String(tier.minThreshold)} @input=${(e: Event) => this._updateTier(idx, { minThreshold: Number((e.target as HTMLInputElement).value) || 0 })}></uui-input>
                <uui-input type="number" step="0.01" label=${localizeTerm(this, "merchelloDiscounts_maxOptional", "Max (optional)")} placeholder=${localizeTerm(this, "merchelloDiscounts_maxOptional", "Max (optional)")} .value=${tier.maxThreshold != null ? String(tier.maxThreshold) : ""} @input=${(e: Event) => {
                  const v = (e.target as HTMLInputElement).value.trim();
                  this._updateTier(idx, { maxThreshold: v ? Number(v) : null });
                }}></uui-input>
                <select .value=${tier.valueType} @change=${(e: Event) => this._updateTier(idx, { valueType: (e.target as HTMLSelectElement).value as DiscountValueType })}>
                  <option value=${DiscountValueType.Percentage}>%</option>
                  <option value=${DiscountValueType.FixedAmount}>${localizeTerm(this, "merchelloDiscounts_valueFixed", "Fixed")}</option>
                </select>
                <uui-input type="number" step="0.01" label=${localizeTerm(this, "merchelloCommon_value", "Value")} placeholder=${localizeTerm(this, "merchelloCommon_value", "Value")} .value=${String(tier.value)} @input=${(e: Event) => this._updateTier(idx, { value: Number((e.target as HTMLInputElement).value) || 0 })}></uui-input>
                <uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloDiscounts_removeTier", "Remove tier")} @click=${() => this._removeTier(idx)}>×</uui-button>
              </div>
            `,
          )}
          <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addTier", "+ Add Tier")} @click=${() => this._addTier()}></uui-button>
        </uui-box>

        <!-- Per-Currency Fixed Amount Overrides -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_perCurrencyValues", "Per-Currency Fixed Discount Values")}>
          ${currencyEntries.map(
            ([code, amount]) => html`
              <div class="row">
                <strong>${code}</strong>: ${formatCurrency(amount, code)}
                <uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloCommon_remove", "Remove")} @click=${() => this._removeCurrencyValue(code)}></uui-button>
              </div>
            `,
          )}
          <div class="row">
            <uui-input label=${localizeTerm(this, "merchelloDiscounts_currencyPlaceholder", "Currency (e.g. GBP)")} placeholder=${localizeTerm(this, "merchelloDiscounts_currencyPlaceholder", "Currency (e.g. GBP)")} .value=${this._newCurrencyCode} @input=${(e: Event) => (this._newCurrencyCode = (e.target as HTMLInputElement).value)}></uui-input>
            <uui-input type="number" step="0.01" label=${localizeTerm(this, "merchelloCommon_amount", "Amount")} placeholder=${localizeTerm(this, "merchelloCommon_amount", "Amount")} .value=${this._newCurrencyValue} @input=${(e: Event) => (this._newCurrencyValue = (e.target as HTMLInputElement).value)}></uui-input>
            <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addCurrency", "Add Currency")} @click=${() => this._addCurrencyValue()}></uui-button>
          </div>
        </uui-box>

        <!-- Bulk Coupon Pool Manager -->
        ${!this.isNew && this.discount.method === DiscountMethod.Code
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloDiscounts_bulkCouponGenerator", "Bulk Coupon Code Generator")}>
                <div class="row">
                  <uui-input type="number" min="1" max="5000" label=${localizeTerm(this, "merchelloDiscounts_count", "Count")} .value=${this._bulkCount} @input=${(e: Event) => (this._bulkCount = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-input label=${localizeTerm(this, "merchelloDiscounts_prefixPlaceholder", "Prefix (e.g. VIP-)")} placeholder=${localizeTerm(this, "merchelloDiscounts_prefixPlaceholder", "Prefix (e.g. VIP-)")} .value=${this._bulkPrefix} @input=${(e: Event) => (this._bulkPrefix = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-input label=${localizeTerm(this, "merchelloDiscounts_batchNamePlaceholder", "Batch name")} placeholder=${localizeTerm(this, "merchelloDiscounts_batchNamePlaceholder", "Batch name")} .value=${this._bulkBatch} @input=${(e: Event) => (this._bulkBatch = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="primary" label=${localizeTerm(this, "merchelloDiscounts_generateCodes", "Generate Codes")} ?disabled=${this._isGeneratingBulk} @click=${() => void this._generateBulkCodes()}></uui-button>
                </div>
                ${this._isLoadingBulk
                  ? html`<uui-loader-bar></uui-loader-bar>`
                  : this._bulkCodes.length > 0
                    ? html`
                        <uui-table>
                          <uui-table-head>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_code", "Code")}</uui-table-head-cell>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloDiscounts_batch", "Batch")}</uui-table-head-cell>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloDiscounts_redemptions", "Redemptions")}</uui-table-head-cell>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                            <uui-table-head-cell></uui-table-head-cell>
                          </uui-table-head>
                          ${this._bulkCodes.map(
                            (c) => html`
                              <uui-table-row>
                                <uui-table-cell><code>${c.code}</code></uui-table-cell>
                                <uui-table-cell>${c.batchName || "—"}</uui-table-cell>
                                <uui-table-cell>${c.redemptionCount} / ${c.maxRedemptions}</uui-table-cell>
                                <uui-table-cell>
                                  ${c.isRevoked
                                    ? localizeTerm(this, "merchelloDiscounts_bulkCodeRevoked", "Revoked")
                                    : c.redemptionCount >= c.maxRedemptions
                                      ? localizeTerm(this, "merchelloDiscounts_bulkCodeRedeemed", "Redeemed")
                                      : localizeTerm(this, "merchelloDiscounts_bulkCodeAvailable", "Available")}
                                </uui-table-cell>
                                <uui-table-cell>
                                  ${!c.isRevoked
                                    ? html`<uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloDiscounts_revoke", "Revoke")} @click=${() => void this._revokeBulkCode(c)}></uui-button>`
                                    : nothing}
                                </uui-table-cell>
                              </uui-table-row>
                            `,
                          )}
                        </uui-table>
                      `
                    : html`<p class="empty">${localizeTerm(this, "merchelloDiscounts_noBulkCodes", "No bulk coupon codes generated yet.")}</p>`}
              </uui-box>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [
    css`
      .stack { display: flex; flex-direction: column; gap: 16px; }
      .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; align-items: center; }
      .grid label, .row label { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
      select { padding: 6px 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface); color: var(--uui-color-text); }
      .row { display: flex; gap: 8px; flex-wrap: wrap; align-items: flex-end; margin-bottom: 10px; }
      .rule-card { display: flex; gap: 8px; flex-wrap: wrap; align-items: center; padding: 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); margin-top: 8px; }
      .sub-group { padding: 12px; margin-top: 10px; margin-inline-start: 14px; border-inline-start: 3px solid var(--uui-color-interactive); background: var(--uui-color-surface-alt); border-radius: var(--uui-border-radius); }
      .empty { color: var(--uui-color-text-alt); }
    `,
  ];
}

export default MerchelloDiscountAdvancedRulesElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-discount-advanced-rules": MerchelloDiscountAdvancedRulesElement;
  }
}
