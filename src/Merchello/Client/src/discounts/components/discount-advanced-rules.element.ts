import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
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

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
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

  private _addRuleLeaf(): void {
    const tree = this._ensureRuleTree();
    const firstProvider = this._providers[0];
    const next: DiscountRuleNode = {
      ...tree,
      children: [
        ...(tree.children ?? []),
        {
          nodeType: "Rule",
          ruleAlias: firstProvider?.alias ?? "country",
          settings: {},
          negate: false,
        },
      ],
    };
    this._emit({ ruleTree: next });
  }

  private _updateRuleChild(index: number, patch: Partial<DiscountRuleNode>): void {
    const tree = this._ensureRuleTree();
    const children = (tree.children ?? []).map((c, i) => (i === index ? { ...c, ...patch } : c));
    this._emit({ ruleTree: { ...tree, children } });
  }

  private _removeRuleChild(index: number): void {
    const tree = this._ensureRuleTree();
    const children = (tree.children ?? []).filter((_, i) => i !== index);
    this._emit({ ruleTree: children.length > 0 ? { ...tree, children } : null });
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
        data: { headline: "Generation failed", message: error?.message ?? "Unknown error" },
      });
      return;
    }
    this.#notificationContext?.peek("positive", {
      data: { headline: "Bulk codes generated", message: `Added ${data.length} unique coupon codes.` },
    });
    this._emit({ isBulkCodePool: true });
    await this._loadBulkCodes();
  }

  private async _revokeBulkCode(codeId: string): Promise<void> {
    if (!this.discount?.id) return;
    const { error } = await MerchelloApi.revokeDiscountBulkCode(this.discount.id, codeId);
    if (!this.isConnected) return;
    if (!error) {
      await this._loadBulkCodes();
    }
  }

  override render() {
    if (!this.discount) return nothing;
    const tree = this.discount.ruleTree;
    const tiers = this.discount.tiers ?? [];
    const currencyEntries = Object.entries(this.discount.currencyValues ?? {});

    return html`
      <div class="stack">
        <!-- Reward Target & Bulk Code Pool Toggle -->
        <uui-box headline="Reward Target &amp; Pool Mode">
          <div class="grid">
            <label>
              Reward Type
              <select
                .value=${this.discount.rewardType ?? DiscountRewardType.Standard}
                @change=${(e: Event) =>
                  this._emit({ rewardType: (e.target as HTMLSelectElement).value as DiscountRewardType })}
              >
                <option value=${DiscountRewardType.Standard}>Standard (Products / Order / Shipping)</option>
                <option value=${DiscountRewardType.PaymentFee}>Payment Fee Waiver / Reduction</option>
              </select>
            </label>
            ${this.discount.method === DiscountMethod.Code
              ? html`
                  <uui-checkbox
                    label="Use Bulk Coupon Code Pool (unique single-use codes)"
                    .checked=${Boolean(this.discount.isBulkCodePool)}
                    @change=${(e: Event) => this._emit({ isBulkCodePool: (e.target as HTMLInputElement).checked })}
                  ></uui-checkbox>
                `
              : nothing}
          </div>
        </uui-box>

        <!-- Composable Rule Builder (ALL / ANY / FUNNEL) -->
        <uui-box headline="Composable Rule Builder (ALL / ANY / FUNNEL)">
          <div class="row">
            <label>
              Group Logic
              <select
                .value=${tree?.operator ?? DiscountRuleGroupOperator.All}
                @change=${(e: Event) => {
                  const base = this._ensureRuleTree();
                  this._emit({
                    ruleTree: { ...base, operator: (e.target as HTMLSelectElement).value as DiscountRuleGroupOperator },
                  });
                }}
              >
                <option value=${DiscountRuleGroupOperator.All}>Match ALL rules</option>
                <option value=${DiscountRuleGroupOperator.Any}>Match ANY rule</option>
                <option value=${DiscountRuleGroupOperator.Funnel}>Sequential FUNNEL (filter items step-by-step)</option>
              </select>
            </label>
            <uui-button look="secondary" label="+ Add Rule" @click=${() => this._addRuleLeaf()}></uui-button>
          </div>

          ${(tree?.children ?? []).map((child, idx) => {
            const provider = this._providers.find((p) => p.alias === child.ruleAlias);
            const settingKeys = provider?.settingKeys ?? ["value"];
            return html`
              <div class="rule-card">
                <select
                  .value=${child.ruleAlias ?? ""}
                  @change=${(e: Event) =>
                    this._updateRuleChild(idx, { ruleAlias: (e.target as HTMLSelectElement).value, settings: {} })}
                >
                  ${this._providers.map(
                    (p) => html`<option value=${p.alias}>${p.displayName} (${p.alias})</option>`,
                  )}
                </select>
                ${settingKeys.map(
                  (key) => html`
                    <uui-input
                      placeholder=${key}
                      .value=${child.settings?.[key] ?? ""}
                      @input=${(e: Event) =>
                        this._updateRuleChild(idx, {
                          settings: { ...(child.settings ?? {}), [key]: (e.target as HTMLInputElement).value },
                        })}
                    ></uui-input>
                  `,
                )}
                <uui-checkbox
                  label="Negate"
                  .checked=${Boolean(child.negate)}
                  @change=${(e: Event) => this._updateRuleChild(idx, { negate: (e.target as HTMLInputElement).checked })}
                ></uui-checkbox>
                <uui-button look="secondary" color="danger" label="Remove" @click=${() => this._removeRuleChild(idx)}></uui-button>
              </div>
            `;
          })}
        </uui-box>

        <!-- Tiered Volume / Spend Brackets -->
        <uui-box headline="Tiered Spend / Volume Brackets">
          ${tiers.map(
            (tier, idx) => html`
              <div class="row">
                <uui-input type="number" step="0.01" placeholder="Min threshold" .value=${String(tier.minThreshold)} @input=${(e: Event) => this._updateTier(idx, { minThreshold: Number((e.target as HTMLInputElement).value) || 0 })}></uui-input>
                <uui-input type="number" step="0.01" placeholder="Max (optional)" .value=${tier.maxThreshold != null ? String(tier.maxThreshold) : ""} @input=${(e: Event) => {
                  const v = (e.target as HTMLInputElement).value.trim();
                  this._updateTier(idx, { maxThreshold: v ? Number(v) : null });
                }}></uui-input>
                <select .value=${tier.valueType} @change=${(e: Event) => this._updateTier(idx, { valueType: (e.target as HTMLSelectElement).value as DiscountValueType })}>
                  <option value=${DiscountValueType.Percentage}>%</option>
                  <option value=${DiscountValueType.FixedAmount}>Fixed</option>
                </select>
                <uui-input type="number" step="0.01" placeholder="Value" .value=${String(tier.value)} @input=${(e: Event) => this._updateTier(idx, { value: Number((e.target as HTMLInputElement).value) || 0 })}></uui-input>
                <uui-button look="secondary" color="danger" label="×" @click=${() => this._removeTier(idx)}></uui-button>
              </div>
            `,
          )}
          <uui-button look="secondary" label="+ Add Tier" @click=${() => this._addTier()}></uui-button>
        </uui-box>

        <!-- Per-Currency Fixed Amount Overrides -->
        <uui-box headline="Per-Currency Fixed Discount Values">
          ${currencyEntries.map(
            ([code, amount]) => html`
              <div class="row">
                <strong>${code}</strong>: ${amount}
                <uui-button look="secondary" color="danger" label="Remove" @click=${() => this._removeCurrencyValue(code)}></uui-button>
              </div>
            `,
          )}
          <div class="row">
            <uui-input placeholder="Currency (e.g. GBP)" .value=${this._newCurrencyCode} @input=${(e: Event) => (this._newCurrencyCode = (e.target as HTMLInputElement).value)}></uui-input>
            <uui-input type="number" step="0.01" placeholder="Amount" .value=${this._newCurrencyValue} @input=${(e: Event) => (this._newCurrencyValue = (e.target as HTMLInputElement).value)}></uui-input>
            <uui-button look="secondary" label="Add Currency" @click=${() => this._addCurrencyValue()}></uui-button>
          </div>
        </uui-box>

        <!-- Bulk Coupon Pool Manager -->
        ${!this.isNew && this.discount.method === DiscountMethod.Code
          ? html`
              <uui-box headline="Bulk Coupon Code Generator">
                <div class="row">
                  <uui-input type="number" min="1" max="5000" label="Count" .value=${this._bulkCount} @input=${(e: Event) => (this._bulkCount = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-input placeholder="Prefix (e.g. VIP-)" .value=${this._bulkPrefix} @input=${(e: Event) => (this._bulkPrefix = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-input placeholder="Batch name" .value=${this._bulkBatch} @input=${(e: Event) => (this._bulkBatch = (e.target as HTMLInputElement).value)}></uui-input>
                  <uui-button look="primary" label="Generate Codes" ?disabled=${this._isGeneratingBulk} @click=${() => void this._generateBulkCodes()}></uui-button>
                </div>
                ${this._isLoadingBulk
                  ? html`<uui-loader-bar></uui-loader-bar>`
                  : this._bulkCodes.length > 0
                    ? html`
                        <uui-table>
                          <uui-table-head>
                            <uui-table-head-cell>Code</uui-table-head-cell>
                            <uui-table-head-cell>Batch</uui-table-head-cell>
                            <uui-table-head-cell>Redemptions</uui-table-head-cell>
                            <uui-table-head-cell>Status</uui-table-head-cell>
                            <uui-table-head-cell></uui-table-head-cell>
                          </uui-table-head>
                          ${this._bulkCodes.map(
                            (c) => html`
                              <uui-table-row>
                                <uui-table-cell><code>${c.code}</code></uui-table-cell>
                                <uui-table-cell>${c.batchName || "—"}</uui-table-cell>
                                <uui-table-cell>${c.redemptionCount} / ${c.maxRedemptions}</uui-table-cell>
                                <uui-table-cell>${c.isRevoked ? "Revoked" : c.redemptionCount >= c.maxRedemptions ? "Redeemed" : "Available"}</uui-table-cell>
                                <uui-table-cell>
                                  ${!c.isRevoked
                                    ? html`<uui-button look="secondary" color="danger" label="Revoke" @click=${() => void this._revokeBulkCode(c.id)}></uui-button>`
                                    : nothing}
                                </uui-table-cell>
                              </uui-table-row>
                            `,
                          )}
                        </uui-table>
                      `
                    : html`<p class="empty">No bulk coupon codes generated yet.</p>`}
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
