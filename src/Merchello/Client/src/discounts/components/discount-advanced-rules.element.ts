import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatDateTime } from "@shared/utils/formatting.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import "@shared/components/pagination.element.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";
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
  dateUpdated?: string;
}

@customElement("merchello-discount-advanced-rules")
export class MerchelloDiscountAdvancedRulesElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false })
  public discount!: DiscountDetailDto;

  @property({ type: Boolean })
  public isNew = false;

  @property({ type: Boolean })
  public readonly = false;

  @state() private _providers: DiscountRuleProviderDto[] = [];
  @state() private _bulkCodes: DiscountCouponCodeDto[] = [];
  @state() private _bulkPage = 1;
  @state() private _bulkTotalPages = 1;
  @state() private _bulkTotalItems = 0;
  @state() private _bulkFilterBatch = "";
  @state() private _bulkFilterStatus: "all" | "available" | "redeemed" = "all";
  @state() private _isLoadingBulk = false;
  @state() private _bulkErrorMessage: string | null = null;
  @state() private _isGeneratingBulk = false;
  @state() private _isExportingBulk = false;
  @state() private _bulkCount = "25";
  @state() private _bulkPrefix = "PROMO-";
  @state() private _bulkBatch = "";
  @state() private _bulkCodeLength = "8";
  @state() private _bulkMaxRedemptions = "1";
  @state() private _bulkExpiresAt = "";
  @state() private _newCurrencyCode = "";
  @state() private _newCurrencyValue = "";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadedBulkDiscountId?: string;
  #bulkLoadRequestId = 0;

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
      this.#loadedBulkDiscountId = this.discount.id;
      void this._loadBulkCodes(1);
    }
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("discount") || changedProperties.has("isNew")) {
      const canLoadBulk = !this.isNew && Boolean(this.discount?.id) && this.discount?.method === DiscountMethod.Code;
      if (canLoadBulk && this.discount.id !== this.#loadedBulkDiscountId) {
        this.#loadedBulkDiscountId = this.discount.id;
        this._bulkFilterBatch = "";
        this._bulkFilterStatus = "all";
        this._bulkPage = 1;
        this._bulkErrorMessage = null;
        void this._loadBulkCodes(1);
      } else if (!canLoadBulk && this.#loadedBulkDiscountId !== undefined) {
        this.#loadedBulkDiscountId = undefined;
        this._bulkCodes = [];
        this._bulkTotalItems = 0;
        this._bulkTotalPages = 1;
        this._bulkErrorMessage = null;
      }
    }
  }

  private get _canWrite(): boolean {
    return !this.readonly && this.#permissions.has(MERCHELLO_PERMISSIONS.discountsWrite);
  }

  private async _loadProviders(): Promise<void> {
    const { data } = await MerchelloApi.getDiscountRuleProviders();
    if (this.isConnected && data) {
      this._providers = data;
    }
  }

  private _getBulkFilterParams(): { batchName?: string; redeemedOnly?: boolean } {
    const batchName = this._bulkFilterBatch.trim() || undefined;
    const redeemedOnly =
      this._bulkFilterStatus === "redeemed"
        ? true
        : this._bulkFilterStatus === "available"
          ? false
          : undefined;
    return { batchName, redeemedOnly };
  }

  private async _loadBulkCodes(page = this._bulkPage): Promise<void> {
    if (!this.discount?.id) return;
    const requestId = ++this.#bulkLoadRequestId;
    this._isLoadingBulk = true;
    this._bulkErrorMessage = null;
    const filter = this._getBulkFilterParams();
    const { data, error } = await MerchelloApi.getDiscountBulkCodes(this.discount.id, {
      page,
      pageSize: 50,
      ...filter,
    });
    if (!this.isConnected || requestId !== this.#bulkLoadRequestId) return;
    this._isLoadingBulk = false;
    if (error) {
      this._bulkErrorMessage =
        error.message ||
        localizeTerm(this, "merchelloDiscounts_failedToLoadBulkCodes", "Unable to load bulk coupon codes.");
      return;
    }
    this._bulkCodes = data?.items ?? [];
    this._bulkPage = data?.pageIndex ?? page;
    this._bulkTotalPages = Math.max(1, data?.totalPages ?? 1);
    this._bulkTotalItems = data?.totalItems ?? this._bulkCodes.length;
  }

  private async _exportBulkCodesCsv(): Promise<void> {
    if (!this.discount?.id || this._isExportingBulk) return;
    this._isExportingBulk = true;
    const { data, error } = await MerchelloApi.exportDiscountBulkCodes(
      this.discount.id,
      this._getBulkFilterParams(),
    );
    if (!this.isConnected) return;
    this._isExportingBulk = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloDiscounts_exportFailed", "Export failed"),
          message: error?.message ?? localizeTerm(this, "merchelloDiscounts_unknownError", "Unknown error"),
        },
      });
      return;
    }

    triggerBlobDownload(data.blob, data.filename);
  }

  private async _copyCouponCode(code: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(code);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: code,
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(this, "merchelloCommon_copyFailed", "Unable to copy to clipboard."),
        },
      });
    }
  }

  private _emit(patch: DiscountAdvancedPatch): void {
    if (!this._canWrite) return;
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
    if (!this.discount?.id || !this._canWrite || this._isGeneratingBulk) return;
    const count = Math.max(1, Math.min(5000, Number(this._bulkCount) || 25));
    const codeLength = Math.max(4, Math.min(32, Number(this._bulkCodeLength) || 8));
    const maxRedemptions = Math.max(1, Math.min(100000, Number(this._bulkMaxRedemptions) || 1));
    let expiresAtUtc: string | null = null;
    if (this._bulkExpiresAt.trim()) {
      const parsed = new Date(this._bulkExpiresAt);
      if (!Number.isNaN(parsed.getTime())) {
        expiresAtUtc = parsed.toISOString();
      }
    }
    this._isGeneratingBulk = true;
    const loadedVersion = this.discount.dateUpdated;
    const isLoadedVersion = (await MerchelloApi.getDiscount(this.discount.id)).data?.dateUpdated === loadedVersion;
    const { data, error } = await MerchelloApi.generateDiscountBulkCodes(this.discount.id, {
      count,
      prefix: this._bulkPrefix.trim() || null,
      codeLength,
      batchName: this._bulkBatch.trim() || null,
      maxRedemptions,
      expiresAtUtc,
    });
    // The first codes also turn the pool on. That edit is ours, so the open form can still be saved.
    const newVersion = data && isLoadedVersion ? (await MerchelloApi.getDiscount(this.discount.id)).data?.dateUpdated : undefined;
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
    this._emit({ isBulkCodePool: true, dateUpdated: newVersion ?? loadedVersion });
    await this._loadBulkCodes(1);
  }

  private async _revokeBulkCode(code: DiscountCouponCodeDto): Promise<void> {
    if (!this.discount?.id || !this._canWrite) return;
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloDiscounts_modalUnavailable",
            "Confirmation modal is unavailable right now. Refresh and try again.",
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloDiscounts_revokeCodeHeadline", "Revoke Coupon Code"),
        content: localizeTerm(
          this,
          "merchelloDiscounts_revokeCodeConfirm",
          'Revoke bulk coupon code "%0%"? Customers will no longer be able to redeem this code.',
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

  private _getMinLocalDateTime(): string {
    const now = new Date();
    const y = now.getFullYear();
    const m = String(now.getMonth() + 1).padStart(2, "0");
    const d = String(now.getDate()).padStart(2, "0");
    const hh = String(now.getHours()).padStart(2, "0");
    const mm = String(now.getMinutes()).padStart(2, "0");
    return `${y}-${m}-${d}T${hh}:${mm}`;
  }

  private _getCouponStatusBadge(c: DiscountCouponCodeDto): { label: string; cssClass: string } {
    if (c.isRevoked) {
      return {
        label: localizeTerm(this, "merchelloDiscounts_bulkCodeRevoked", "Revoked"),
        cssClass: "danger",
      };
    }
    if (c.redemptionCount >= c.maxRedemptions) {
      return {
        label: localizeTerm(this, "merchelloDiscounts_bulkCodeRedeemed", "Redeemed"),
        cssClass: "default",
      };
    }
    if (c.expiresAtUtc && Date.parse(c.expiresAtUtc) <= Date.now()) {
      return {
        label: localizeTerm(this, "merchelloDiscounts_bulkCodeExpired", "Expired"),
        cssClass: "warning",
      };
    }
    return {
      label: localizeTerm(this, "merchelloDiscounts_bulkCodeAvailable", "Available"),
      cssClass: "positive",
    };
  }

  private _formatSettingKeyLabel(key: string): string {
    const normalized = key.trim();
    if (!normalized) return localizeTerm(this, "merchelloCommon_value", "Value");
    const knownKeys: Record<string, string> = {
      value: localizeTerm(this, "merchelloCommon_value", "Value"),
      values: localizeTerm(this, "merchelloDiscounts_settingValues", "Values"),
      country: localizeTerm(this, "merchelloDiscounts_settingCountry", "Country"),
      countrycode: localizeTerm(this, "merchelloDiscounts_settingCountryCode", "Country code"),
      countrycodes: localizeTerm(this, "merchelloDiscounts_settingCountryCodes", "Country codes"),
      currency: localizeTerm(this, "merchelloCommon_currency", "Currency"),
      currencycode: localizeTerm(this, "merchelloCommon_currency", "Currency"),
      minsubtotal: localizeTerm(this, "merchelloDiscounts_settingMinSubtotal", "Minimum subtotal"),
      maxsubtotal: localizeTerm(this, "merchelloDiscounts_settingMaxSubtotal", "Maximum subtotal"),
      minquantity: localizeTerm(this, "merchelloDiscounts_minimumQuantity", "Minimum quantity"),
      maxquantity: localizeTerm(this, "merchelloDiscounts_settingMaxQuantity", "Maximum quantity"),
      sku: localizeTerm(this, "merchelloCommon_sku", "SKU"),
      skus: localizeTerm(this, "merchelloDiscounts_settingSkus", "SKUs"),
      tag: localizeTerm(this, "merchelloDiscounts_settingTag", "Tag"),
      tags: localizeTerm(this, "merchelloDiscounts_settingTags", "Tags"),
      channel: localizeTerm(this, "merchelloDiscounts_settingChannel", "Sales channel"),
      paymentprovider: localizeTerm(this, "merchelloDiscounts_settingPaymentProvider", "Payment provider"),
      shippingmethod: localizeTerm(this, "merchelloDiscounts_settingShippingMethod", "Shipping method"),
    };
    const lookupKey = normalized.toLowerCase().replace(/[_-]+/g, "");
    if (knownKeys[lookupKey]) {
      return knownKeys[lookupKey];
    }
    const spaced = normalized
      .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
      .replace(/[_-]+/g, " ")
      .trim();
    return spaced.charAt(0).toUpperCase() + spaced.slice(1).toLowerCase();
  }

  private _renderRuleChildren(children: DiscountRuleNode[], parentPath: number[]): unknown {
    const canWrite = this._canWrite;
    return children.map((child, idx) => {
      const childPath = [...parentPath, idx];
      if (child.nodeType === "Group") {
        const currentOp = child.operator ?? DiscountRuleGroupOperator.All;
        return html`
          <div class="sub-group">
            <div class="row">
              <div class="field-item">
                <uui-label for="sub-group-op-${childPath.join("-")}">
                  ${localizeTerm(this, "merchelloDiscounts_nestedGroupLogic", "Nested Group Logic")}
                </uui-label>
                <uui-select
                  id="sub-group-op-${childPath.join("-")}"
                  label=${localizeTerm(this, "merchelloDiscounts_nestedGroupLogic", "Nested Group Logic")}
                  ?disabled=${!canWrite}
                  .options=${[
                    { name: localizeTerm(this, "merchelloDiscounts_matchAllRules", "Match ALL rules"), value: DiscountRuleGroupOperator.All, selected: currentOp === DiscountRuleGroupOperator.All },
                    { name: localizeTerm(this, "merchelloDiscounts_matchAnyRule", "Match ANY rule"), value: DiscountRuleGroupOperator.Any, selected: currentOp === DiscountRuleGroupOperator.Any },
                    { name: localizeTerm(this, "merchelloDiscounts_stepByStepFilter", "Step-by-step filter"), value: DiscountRuleGroupOperator.Funnel, selected: currentOp === DiscountRuleGroupOperator.Funnel },
                  ]}
                  @change=${(e: Event) =>
                    this._updateRuleNode(childPath, {
                      operator: (e.target as HTMLSelectElement).value as DiscountRuleGroupOperator,
                    })}
                ></uui-select>
              </div>
              <uui-checkbox
                label=${localizeTerm(this, "merchelloDiscounts_negateGroup", "Negate group")}
                .checked=${Boolean(child.negate)}
                ?disabled=${!canWrite}
                @change=${(e: Event) =>
                  this._updateRuleNode(childPath, { negate: (e.target as HTMLInputElement).checked })}
              ></uui-checkbox>
              ${canWrite
                ? html`
                    <uui-button look="secondary" compact label=${localizeTerm(this, "merchelloDiscounts_addRule", "+ Add Rule")} @click=${() => this._addRuleLeaf(childPath)}></uui-button>
                    <uui-button look="secondary" compact label=${localizeTerm(this, "merchelloDiscounts_addSubGroup", "+ Add Sub-Group")} @click=${() => this._addSubGroup(childPath)}></uui-button>
                    <uui-button look="secondary" compact color="danger" label=${localizeTerm(this, "merchelloDiscounts_removeGroup", "Remove Group")} @click=${() => this._removeRuleNode(childPath)}></uui-button>
                  `
                : nothing}
            </div>
            ${this._renderRuleChildren(child.children ?? [], childPath)}
          </div>
        `;
      }

      const provider = this._providers.find((p) => p.alias === child.ruleAlias);
      const settingKeys = provider?.settingKeys ?? ["value"];
      const providerLabel = localizeTerm(this, "merchelloDiscounts_ruleProviderLabel", "Rule condition");
      return html`
        <div class="rule-card">
          <uui-select
            class="rule-provider-select"
            label=${providerLabel}
            ?disabled=${!canWrite}
            .options=${this._providers.map((p) => ({
              name: p.displayName || p.alias,
              value: p.alias,
              selected: p.alias === (child.ruleAlias ?? ""),
            }))}
            @change=${(e: Event) =>
              this._updateRuleNode(childPath, { ruleAlias: (e.target as HTMLSelectElement).value, settings: {} })}
          ></uui-select>
          ${settingKeys.map((key) => {
            const friendlyLabel = this._formatSettingKeyLabel(key);
            return html`
              <uui-input
                label=${friendlyLabel}
                placeholder=${friendlyLabel}
                ?disabled=${!canWrite}
                .value=${child.settings?.[key] ?? ""}
                @input=${(e: Event) =>
                  this._updateRuleNode(childPath, {
                    settings: { ...(child.settings ?? {}), [key]: (e.target as HTMLInputElement).value },
                  })}
              ></uui-input>
            `;
          })}
          <uui-checkbox
            label=${localizeTerm(this, "merchelloDiscounts_negate", "Negate")}
            .checked=${Boolean(child.negate)}
            ?disabled=${!canWrite}
            @change=${(e: Event) =>
              this._updateRuleNode(childPath, { negate: (e.target as HTMLInputElement).checked })}
          ></uui-checkbox>
          ${canWrite
            ? html`<uui-button look="secondary" color="danger" compact label=${localizeTerm(this, "merchelloCommon_remove", "Remove")} @click=${() => this._removeRuleNode(childPath)}></uui-button>`
            : nothing}
        </div>
      `;
    });
  }

  override render() {
    if (!this.discount) return nothing;
    const canWrite = this._canWrite;
    const tree = this.discount.ruleTree;
    const tiers = this.discount.tiers ?? [];
    const currencyEntries = Object.entries(this.discount.currencyValues ?? {});
    const currentRewardType = this.discount.rewardType ?? DiscountRewardType.Standard;
    const rootOperator = tree?.operator ?? DiscountRuleGroupOperator.All;
    const hasBulkFilters = Boolean(this._bulkFilterBatch.trim() || this._bulkFilterStatus !== "all");
    const bulkPagination: PaginationState = {
      page: this._bulkPage,
      pageSize: 50,
      totalItems: this._bulkTotalItems,
      totalPages: this._bulkTotalPages,
    };

    return html`
      <div class="stack">
        <!-- Reward Target & Bulk Code Pool Toggle -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_rewardTargetPoolMode", "Reward Target & Pool Mode")}>
          <div class="grid">
            <div class="field-item">
              <uui-label for="discount-reward-type">
                ${localizeTerm(this, "merchelloDiscounts_rewardType", "Reward Type")}
              </uui-label>
              <uui-select
                id="discount-reward-type"
                label=${localizeTerm(this, "merchelloDiscounts_rewardType", "Reward Type")}
                ?disabled=${!canWrite}
                .options=${[
                  {
                    name: localizeTerm(this, "merchelloDiscounts_rewardStandard", "Standard (Products / Order / Shipping)"),
                    value: DiscountRewardType.Standard,
                    selected: currentRewardType === DiscountRewardType.Standard,
                  },
                  {
                    name: localizeTerm(this, "merchelloDiscounts_rewardPaymentFee", "Payment Fee Waiver / Reduction"),
                    value: DiscountRewardType.PaymentFee,
                    selected: currentRewardType === DiscountRewardType.PaymentFee,
                  },
                ]}
                @change=${(e: Event) =>
                  this._emit({ rewardType: (e.target as HTMLSelectElement).value as DiscountRewardType })}
              ></uui-select>
            </div>
            ${this.discount.method === DiscountMethod.Code
              ? html`
                  <uui-checkbox
                    label=${localizeTerm(this, "merchelloDiscounts_useBulkCodePool", "Use Bulk Coupon Code Pool (unique single-use codes)")}
                    .checked=${Boolean(this.discount.isBulkCodePool)}
                    ?disabled=${!canWrite}
                    @change=${(e: Event) => this._emit({ isBulkCodePool: (e.target as HTMLInputElement).checked })}
                  ></uui-checkbox>
                `
              : nothing}
          </div>
        </uui-box>

        <!-- Advanced Conditions -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_advancedConditionsHeadline", "Advanced Conditions")}>
          <div class="row">
            <div class="field-item">
              <uui-label for="discount-root-group-logic">
                ${localizeTerm(this, "merchelloDiscounts_groupLogic", "Group Logic")}
              </uui-label>
              <uui-select
                id="discount-root-group-logic"
                label=${localizeTerm(this, "merchelloDiscounts_groupLogic", "Group Logic")}
                ?disabled=${!canWrite}
                .options=${[
                  { name: localizeTerm(this, "merchelloDiscounts_matchAllRules", "Match ALL rules"), value: DiscountRuleGroupOperator.All, selected: rootOperator === DiscountRuleGroupOperator.All },
                  { name: localizeTerm(this, "merchelloDiscounts_matchAnyRule", "Match ANY rule"), value: DiscountRuleGroupOperator.Any, selected: rootOperator === DiscountRuleGroupOperator.Any },
                  { name: localizeTerm(this, "merchelloDiscounts_stepByStepFilterDetailed", "Step-by-step filter (narrow items sequentially)"), value: DiscountRuleGroupOperator.Funnel, selected: rootOperator === DiscountRuleGroupOperator.Funnel },
                ]}
                @change=${(e: Event) => {
                  const base = this._ensureRuleTree();
                  this._emit({
                    ruleTree: { ...base, operator: (e.target as HTMLSelectElement).value as DiscountRuleGroupOperator },
                  });
                }}
              ></uui-select>
            </div>
            ${canWrite
              ? html`
                  <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addRule", "+ Add Rule")} @click=${() => this._addRuleLeaf([])}></uui-button>
                  <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addSubGroup", "+ Add Sub-Group")} @click=${() => this._addSubGroup([])}></uui-button>
                `
              : nothing}
          </div>

          ${this._renderRuleChildren(tree?.children ?? [], [])}
        </uui-box>

        <!-- Tiered Volume / Spend Brackets -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_tieredBrackets", "Tiered Spend / Volume Brackets")}>
          ${tiers.map(
            (tier, idx) => html`
              <div class="row">
                <uui-input
                  type="number"
                  step="0.01"
                  ?disabled=${!canWrite}
                  label=${localizeTerm(this, "merchelloDiscounts_minThreshold", "Min threshold")}
                  placeholder=${localizeTerm(this, "merchelloDiscounts_minThreshold", "Min threshold")}
                  .value=${String(tier.minThreshold)}
                  @input=${(e: Event) => this._updateTier(idx, { minThreshold: Number((e.target as HTMLInputElement).value) || 0 })}
                ></uui-input>
                <uui-input
                  type="number"
                  step="0.01"
                  ?disabled=${!canWrite}
                  label=${localizeTerm(this, "merchelloDiscounts_maxOptional", "Max (optional)")}
                  placeholder=${localizeTerm(this, "merchelloDiscounts_maxOptional", "Max (optional)")}
                  .value=${tier.maxThreshold != null ? String(tier.maxThreshold) : ""}
                  @input=${(e: Event) => {
                    const v = (e.target as HTMLInputElement).value.trim();
                    this._updateTier(idx, { maxThreshold: v ? Number(v) : null });
                  }}
                ></uui-input>
                <uui-select
                  class="tier-type-select"
                  label=${localizeTerm(this, "merchelloDiscounts_tierValueTypeLabel", "Tier discount type")}
                  ?disabled=${!canWrite}
                  .options=${[
                    { name: "%", value: DiscountValueType.Percentage, selected: tier.valueType === DiscountValueType.Percentage },
                    { name: localizeTerm(this, "merchelloDiscounts_valueFixed", "Fixed"), value: DiscountValueType.FixedAmount, selected: tier.valueType === DiscountValueType.FixedAmount },
                  ]}
                  @change=${(e: Event) => this._updateTier(idx, { valueType: (e.target as HTMLSelectElement).value as DiscountValueType })}
                ></uui-select>
                <uui-input
                  type="number"
                  step="0.01"
                  ?disabled=${!canWrite}
                  label=${localizeTerm(this, "merchelloCommon_value", "Value")}
                  placeholder=${localizeTerm(this, "merchelloCommon_value", "Value")}
                  .value=${String(tier.value)}
                  @input=${(e: Event) => this._updateTier(idx, { value: Number((e.target as HTMLInputElement).value) || 0 })}
                ></uui-input>
                ${canWrite
                  ? html`<uui-button look="secondary" color="danger" compact label=${localizeTerm(this, "merchelloDiscounts_removeTier", "Remove tier")} @click=${() => this._removeTier(idx)}>×</uui-button>`
                  : nothing}
              </div>
            `,
          )}
          ${canWrite
            ? html`<uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addTier", "+ Add Tier")} @click=${() => this._addTier()}></uui-button>`
            : nothing}
        </uui-box>

        <!-- Per-Currency Fixed Amount Overrides -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_perCurrencyValues", "Per-Currency Fixed Discount Values")}>
          ${currencyEntries.map(
            ([code, amount]) => html`
              <div class="row currency-row">
                <span><strong>${code}</strong>: ${formatCurrency(amount, code)}</span>
                ${canWrite
                  ? html`<uui-button look="secondary" color="danger" compact label=${localizeTerm(this, "merchelloCommon_remove", "Remove")} @click=${() => this._removeCurrencyValue(code)}></uui-button>`
                  : nothing}
              </div>
            `,
          )}
          ${canWrite
            ? html`
                <div class="row">
                  <uui-input
                    label=${localizeTerm(this, "merchelloDiscounts_currencyPlaceholder", "Currency (e.g. GBP)")}
                    placeholder=${localizeTerm(this, "merchelloDiscounts_currencyPlaceholder", "Currency (e.g. GBP)")}
                    .value=${this._newCurrencyCode}
                    @input=${(e: Event) => (this._newCurrencyCode = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                  <uui-input
                    type="number"
                    step="0.01"
                    label=${localizeTerm(this, "merchelloCommon_amount", "Amount")}
                    placeholder=${localizeTerm(this, "merchelloCommon_amount", "Amount")}
                    .value=${this._newCurrencyValue}
                    @input=${(e: Event) => (this._newCurrencyValue = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                  <uui-button look="secondary" label=${localizeTerm(this, "merchelloDiscounts_addCurrency", "Add Currency")} @click=${() => this._addCurrencyValue()}></uui-button>
                </div>
              `
            : nothing}
        </uui-box>

        <!-- Bulk Coupon Pool Manager -->
        ${!this.isNew && this.discount.method === DiscountMethod.Code
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloDiscounts_bulkCouponGenerator", "Bulk Coupon Code Generator")}>
                ${canWrite
                  ? html`
                      <div class="bulk-generator-grid">
                        <uui-form-layout-item>
                          <uui-label slot="label" for="bulk-count">${localizeTerm(this, "merchelloDiscounts_count", "Count")}</uui-label>
                          <uui-input
                            id="bulk-count"
                            type="number"
                            min="1"
                            max="5000"
                            label=${localizeTerm(this, "merchelloDiscounts_count", "Count")}
                            .value=${this._bulkCount}
                            @input=${(e: Event) => (this._bulkCount = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="bulk-prefix">${localizeTerm(this, "merchelloDiscounts_prefixLabel", "Prefix")}</uui-label>
                          <uui-input
                            id="bulk-prefix"
                            label=${localizeTerm(this, "merchelloDiscounts_prefixPlaceholder", "Prefix (e.g. VIP-)")}
                            placeholder=${localizeTerm(this, "merchelloDiscounts_prefixPlaceholder", "Prefix (e.g. VIP-)")}
                            .value=${this._bulkPrefix}
                            @input=${(e: Event) => (this._bulkPrefix = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="bulk-batch">${localizeTerm(this, "merchelloDiscounts_batch", "Batch")}</uui-label>
                          <uui-input
                            id="bulk-batch"
                            label=${localizeTerm(this, "merchelloDiscounts_batchNamePlaceholder", "Batch name")}
                            placeholder=${localizeTerm(this, "merchelloDiscounts_batchNamePlaceholder", "Batch name")}
                            .value=${this._bulkBatch}
                            @input=${(e: Event) => (this._bulkBatch = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="bulk-length">${localizeTerm(this, "merchelloDiscounts_codeLengthLabel", "Code length")}</uui-label>
                          <uui-input
                            id="bulk-length"
                            type="number"
                            min="4"
                            max="32"
                            label=${localizeTerm(this, "merchelloDiscounts_codeLengthLabel", "Code length")}
                            .value=${this._bulkCodeLength}
                            @input=${(e: Event) => (this._bulkCodeLength = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="bulk-max-uses">${localizeTerm(this, "merchelloDiscounts_maxRedemptionsLabel", "Max uses / code")}</uui-label>
                          <uui-input
                            id="bulk-max-uses"
                            type="number"
                            min="1"
                            max="100000"
                            label=${localizeTerm(this, "merchelloDiscounts_maxRedemptionsLabel", "Max uses / code")}
                            .value=${this._bulkMaxRedemptions}
                            @input=${(e: Event) => (this._bulkMaxRedemptions = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="bulk-expires">
                            ${localizeTerm(this, "merchelloDiscounts_expiresAtLocalLabel", "Expires (optional, local time)")}
                          </uui-label>
                          <input
                            id="bulk-expires"
                            type="datetime-local"
                            class="datetime-input"
                            min=${this._getMinLocalDateTime()}
                            aria-label=${localizeTerm(this, "merchelloDiscounts_expiresAtLabel", "Expires (optional)")}
                            .value=${this._bulkExpiresAt}
                            @change=${(e: Event) => (this._bulkExpiresAt = (e.target as HTMLInputElement).value)}
                          />
                        </uui-form-layout-item>
                      </div>
                      <div class="bulk-generate-actions">
                        <uui-button
                          look="primary"
                          color="positive"
                          .state=${this._isGeneratingBulk ? "waiting" : undefined}
                          label=${localizeTerm(this, "merchelloDiscounts_generateCodes", "Generate Codes")}
                          ?disabled=${this._isGeneratingBulk}
                          @click=${() => void this._generateBulkCodes()}
                        >
                          ${localizeTerm(this, "merchelloDiscounts_generateCodes", "Generate Codes")}
                        </uui-button>
                      </div>
                    `
                  : nothing}

                <div class="row filter-row">
                  <uui-input
                    type="search"
                    label=${localizeTerm(this, "merchelloDiscounts_filterByBatch", "Filter by batch")}
                    placeholder=${localizeTerm(this, "merchelloDiscounts_filterByBatch", "Filter by batch")}
                    .value=${this._bulkFilterBatch}
                    @input=${(e: Event) => (this._bulkFilterBatch = (e.target as HTMLInputElement).value)}
                    @keydown=${(e: KeyboardEvent) => {
                      if (e.key === "Enter") {
                        void this._loadBulkCodes(1);
                      }
                    }}
                  >
                    <uui-icon slot="prepend" name="icon-search"></uui-icon>
                  </uui-input>
                  <uui-select
                    class="status-select"
                    label=${localizeTerm(this, "merchelloCommon_status", "Status")}
                    .options=${[
                      { name: localizeTerm(this, "merchelloDiscounts_bulkFilterAll", "All statuses"), value: "all", selected: this._bulkFilterStatus === "all" },
                      { name: localizeTerm(this, "merchelloDiscounts_bulkCodeAvailable", "Available"), value: "available", selected: this._bulkFilterStatus === "available" },
                      { name: localizeTerm(this, "merchelloDiscounts_bulkCodeRedeemed", "Redeemed"), value: "redeemed", selected: this._bulkFilterStatus === "redeemed" },
                    ]}
                    @change=${(e: Event) => {
                      this._bulkFilterStatus = (e.target as HTMLSelectElement).value as "all" | "available" | "redeemed";
                      void this._loadBulkCodes(1);
                    }}
                  ></uui-select>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_filter", "Filter")}
                    @click=${() => void this._loadBulkCodes(1)}
                  >
                    ${localizeTerm(this, "merchelloCommon_filter", "Filter")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    .state=${this._isExportingBulk ? "waiting" : undefined}
                    label=${this._isExportingBulk
                      ? localizeTerm(this, "merchelloDiscounts_exportingCsv", "Exporting...")
                      : localizeTerm(this, "merchelloDiscounts_exportCsv", "Export CSV")}
                    ?disabled=${this._isExportingBulk || this._bulkTotalItems === 0}
                    @click=${() => void this._exportBulkCodesCsv()}
                  >
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${this._isExportingBulk
                      ? localizeTerm(this, "merchelloDiscounts_exportingCsv", "Exporting...")
                      : localizeTerm(this, "merchelloDiscounts_exportCsv", "Export CSV")}
                  </uui-button>
                </div>

                ${this._isLoadingBulk
                  ? html`<div class="loading-row"><uui-loader></uui-loader></div>`
                  : this._bulkErrorMessage
                    ? html`
                        <div class="error-banner" role="alert">
                          <uui-icon name="icon-alert"></uui-icon>
                          <span>${this._bulkErrorMessage}</span>
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                            @click=${() => void this._loadBulkCodes(this._bulkPage)}>
                            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                          </uui-button>
                        </div>
                      `
                    : this._bulkCodes.length > 0
                    ? html`
                        <div class="table-container">
                          <uui-table class="merchello-table">
                            <uui-table-head>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_code", "Code")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloDiscounts_batch", "Batch")}</uui-table-head-cell>
                              <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloDiscounts_redemptions", "Redemptions")}</uui-table-head-cell>
                              <uui-table-head-cell class="nowrap-col">${localizeTerm(this, "merchelloDiscounts_bulkExpiresColumn", "Expires")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                              <uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                            </uui-table-head>
                            ${this._bulkCodes.map((c) => {
                              const statusBadge = this._getCouponStatusBadge(c);
                              return html`
                                <uui-table-row>
                                  <uui-table-cell><code>${c.code}</code></uui-table-cell>
                                  <uui-table-cell>${c.batchName || "—"}</uui-table-cell>
                                  <uui-table-cell class="numeric-col">${c.redemptionCount} / ${c.maxRedemptions}</uui-table-cell>
                                  <uui-table-cell class="nowrap-col">${c.expiresAtUtc ? formatDateTime(c.expiresAtUtc) : "—"}</uui-table-cell>
                                  <uui-table-cell>
                                    <span class="badge ${statusBadge.cssClass}">${statusBadge.label}</span>
                                  </uui-table-cell>
                                  <uui-table-cell class="actions-col">
                                    <div class="actions-cell">
                                      <uui-button
                                        look="secondary"
                                        compact
                                        label=${localizeTerm(this, "merchelloCommon_copy", "Copy")}
                                        title=${localizeTerm(this, "merchelloCommon_copy", "Copy")}
                                        @click=${() => void this._copyCouponCode(c.code)}
                                      >
                                        <uui-icon name="icon-documents"></uui-icon>
                                      </uui-button>
                                      ${canWrite && !c.isRevoked
                                        ? html`
                                            <uui-button
                                              look="secondary"
                                              color="danger"
                                              compact
                                              label=${localizeTerm(this, "merchelloDiscounts_revoke", "Revoke")}
                                              @click=${() => void this._revokeBulkCode(c)}
                                            >
                                              ${localizeTerm(this, "merchelloDiscounts_revoke", "Revoke")}
                                            </uui-button>
                                          `
                                        : nothing}
                                    </div>
                                  </uui-table-cell>
                                </uui-table-row>
                              `;
                            })}
                          </uui-table>
                        </div>
                        ${this._bulkTotalPages > 1
                          ? html`
                              <div class="pagination-wrap">
                                <merchello-pagination
                                  .state=${bulkPagination}
                                  @page-change=${(e: CustomEvent<PageChangeEventDetail>) =>
                                    void this._loadBulkCodes(e.detail.page)}
                                ></merchello-pagination>
                              </div>
                            `
                          : nothing}
                      `
                    : html`
                        <p class="empty">
                          ${hasBulkFilters
                            ? localizeTerm(this, "merchelloDiscounts_noMatchingBulkCodes", "No bulk coupon codes match the active filters.")
                            : localizeTerm(this, "merchelloDiscounts_noBulkCodes", "No bulk coupon codes generated yet.")}
                        </p>
                      `}
              </uui-box>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    merchelloTableStyles,
    css`
      .stack {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-layout-1);
      }

      .grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
        gap: var(--uui-size-space-4);
        align-items: end;
      }

      .field-item {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        min-width: 220px;
      }

      .field-item uui-select {
        width: 100%;
      }

      .bulk-generator-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
        gap: var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-3);
      }

      .bulk-generator-grid uui-input,
      .bulk-generator-grid .datetime-input {
        width: 100%;
        box-sizing: border-box;
      }

      .bulk-generate-actions {
        display: flex;
        justify-content: flex-end;
        margin-bottom: var(--uui-size-space-4);
      }

      .row {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        align-items: flex-end;
        margin-bottom: var(--uui-size-space-3);
      }

      .currency-row {
        align-items: center;
      }

      .rule-card {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        align-items: center;
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        margin-top: var(--uui-size-space-2);
      }

      .rule-provider-select {
        min-width: 220px;
      }

      .tier-type-select,
      .status-select {
        min-width: 150px;
      }

      .sub-group {
        padding: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-3);
        margin-inline-start: 14px;
        border-inline-start: 3px solid var(--uui-color-interactive);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .filter-row {
        padding-top: var(--uui-size-space-3);
        border-top: 1px solid var(--uui-color-border);
      }

      .loading-row {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }

      .pagination-wrap {
        margin-top: var(--uui-size-space-3);
      }

      .datetime-input {
        padding: 6px 10px;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        font: inherit;
      }

      .datetime-input:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 1px;
      }

      .empty {
        color: var(--uui-color-text-alt);
        margin: var(--uui-size-space-3) 0 0;
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .error-banner span {
        flex: 1;
      }
    `,
  ];
}

export default MerchelloDiscountAdvancedRulesElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-discount-advanced-rules": MerchelloDiscountAdvancedRulesElement;
  }
}
