import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import {
  formatAssignmentTypeLabel,
  formatRoundingRuleLabel,
  toNumericAssignmentType,
  toNumericRoundingRule,
  type MarketDto,
  type PriceListAssignmentDto,
  type PriceListDto,
} from "@markets/types/market.types.js";

type ActiveTab = "markets" | "price-lists";
type TriState = "inherit" | "true" | "false";

function toTriState(val?: boolean | null): TriState {
  if (val === true) return "true";
  if (val === false) return "false";
  return "inherit";
}

function fromTriState(val: TriState): boolean | null {
  if (val === "true") return true;
  if (val === "false") return false;
  return null;
}

@customElement("merchello-markets-list")
export class MerchelloMarketsListElement extends UmbElementMixin(LitElement) {
  @state() private _activeTab: ActiveTab = "markets";
  @state() private _markets: MarketDto[] = [];
  @state() private _priceLists: PriceListDto[] = [];
  @state() private _isLoading = true;
  @state() private _isBusy = false;

  // Market editor state
  @state() private _editingMarketId: string | null = null;
  @state() private _showMarketForm = false;
  @state() private _mName = "";
  @state() private _mAlias = "";
  @state() private _mCurrency = "EUR";
  @state() private _mCulture = "";
  @state() private _mCountriesCsv = "";
  @state() private _mPercentage = 0;
  @state() private _mRoundingRule = 0;
  @state() private _mPricesIncludeTax: TriState = "inherit";
  @state() private _mShippingIncludeTax: TriState = "inherit";
  @state() private _mIsDefault = false;
  @state() private _mIsActive = true;
  @state() private _mSortOrder = 0;

  // Price List editor state
  @state() private _editingPriceListId: string | null = null;
  @state() private _showPriceListForm = false;
  @state() private _plName = "";
  @state() private _plAlias = "";
  @state() private _plCurrency = "USD";
  @state() private _plPriority = 100;
  @state() private _plPricesIncludeTax: TriState = "inherit";
  @state() private _plIsActive = true;
  @state() private _plAssignments: PriceListAssignmentDto[] = [];

  // Selected Price List entry editor state
  @state() private _selectedPriceList: PriceListDto | null = null;
  @state() private _entryProductId = "";
  @state() private _entryCurrency = "";
  @state() private _entryPrice = "";
  @state() private _entryCompareAtPrice = "";
  @state() private _entryMinQty = "1";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  private readonly _onStoreChanged = () => {
    this._selectedPriceList = null;
    void this._loadAll();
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
    void this._loadAll();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this._onStoreChanged);
  }

  private get _canWriteCatalog(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
  }

  private async _loadAll(): Promise<void> {
    this._isLoading = true;
    const [marketsRes, priceListsRes] = await Promise.all([
      MerchelloApi.getMarkets(true),
      MerchelloApi.getPriceLists(true),
    ]);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (marketsRes.error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to load markets", message: marketsRes.error.message },
      });
    } else {
      this._markets = marketsRes.data ?? [];
    }

    if (priceListsRes.error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to load price lists", message: priceListsRes.error.message },
      });
    } else {
      this._priceLists = priceListsRes.data ?? [];
      if (this._selectedPriceList) {
        this._selectedPriceList =
          this._priceLists.find((pl) => pl.id === this._selectedPriceList?.id) ?? null;
      }
    }
  }

  private _openCreateMarket(): void {
    this._editingMarketId = null;
    this._mName = "";
    this._mAlias = "";
    this._mCurrency = "EUR";
    this._mCulture = "";
    this._mCountriesCsv = "";
    this._mPercentage = 0;
    this._mRoundingRule = 0;
    this._mPricesIncludeTax = "inherit";
    this._mShippingIncludeTax = "inherit";
    this._mIsDefault = false;
    this._mIsActive = true;
    this._mSortOrder = 0;
    this._showMarketForm = true;
  }

  private _openEditMarket(m: MarketDto): void {
    this._editingMarketId = m.id;
    this._mName = m.name;
    this._mAlias = m.alias;
    this._mCurrency = m.currencyCode;
    this._mCulture = m.defaultCulture ?? "";
    this._mCountriesCsv = (m.countryCodes ?? []).join(", ");
    this._mPercentage = m.percentageAdjustment;
    this._mRoundingRule = toNumericRoundingRule(m.roundingRule);
    this._mPricesIncludeTax = toTriState(m.pricesIncludeTax);
    this._mShippingIncludeTax = toTriState(m.shippingPricesIncludeTax);
    this._mIsDefault = m.isDefault;
    this._mIsActive = m.isActive;
    this._mSortOrder = m.sortOrder;
    this._showMarketForm = true;
  }

  private async _saveMarket(): Promise<void> {
    if (!this._mName.trim()) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Market name is required." },
      });
      return;
    }

    const countryCodes = this._mCountriesCsv
      .split(/[\s,;]+/)
      .map((s) => s.trim().toUpperCase())
      .filter((s) => s.length === 2);

    this._isBusy = true;
    const payload = {
      name: this._mName.trim(),
      alias: this._mAlias.trim() || null,
      currencyCode: this._mCurrency.trim().toUpperCase() || "USD",
      defaultCulture: this._mCulture.trim() || null,
      pricesIncludeTax: fromTriState(this._mPricesIncludeTax),
      shippingPricesIncludeTax: fromTriState(this._mShippingIncludeTax),
      percentageAdjustment: Number(this._mPercentage) || 0,
      roundingRule: this._mRoundingRule,
      isDefault: this._mIsDefault,
      isActive: this._mIsActive,
      sortOrder: Number(this._mSortOrder) || 0,
      countryCodes,
    };

    const res = this._editingMarketId
      ? await MerchelloApi.updateMarket(this._editingMarketId, payload)
      : await MerchelloApi.createMarket(payload);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (res.error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Could not save market", message: res.error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Market saved", message: payload.name },
    });
    this._showMarketForm = false;
    await this._loadAll();
  }

  private async _confirm(headline: string, content: string, confirmLabel = "Delete"): Promise<boolean> {
    if (!this.#modalManager) return true;
    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: { headline, content, confirmLabel, color: "danger" },
    });
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private async _deleteMarket(m: MarketDto): Promise<void> {
    if (!(await this._confirm("Delete Market", `Delete market "${m.name}"? This cannot be undone.`))) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deleteMarket(m.id);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Could not delete market", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Market deleted", message: m.name },
    });
    await this._loadAll();
  }

  private _openCreatePriceList(): void {
    this._editingPriceListId = null;
    this._plName = "";
    this._plAlias = "";
    this._plCurrency = "USD";
    this._plPriority = 100;
    this._plPricesIncludeTax = "inherit";
    this._plIsActive = true;
    this._plAssignments = [];
    this._showPriceListForm = true;
  }

  private _openEditPriceList(pl: PriceListDto): void {
    this._editingPriceListId = pl.id;
    this._plName = pl.name;
    this._plAlias = pl.alias;
    this._plCurrency = pl.currencyCode;
    this._plPriority = pl.priority;
    this._plPricesIncludeTax = toTriState(pl.pricesIncludeTax);
    this._plIsActive = pl.isActive;
    this._plAssignments = (pl.assignments ?? []).map((a) => ({
      ...a,
      assignmentType: toNumericAssignmentType(a.assignmentType) as 0 | 10 | 20,
    }));
    this._showPriceListForm = true;
  }

  private async _savePriceList(): Promise<void> {
    if (!this._plName.trim()) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Price list name is required." },
      });
      return;
    }

    this._isBusy = true;
    const payload = {
      name: this._plName.trim(),
      alias: this._plAlias.trim() || null,
      currencyCode: this._plCurrency.trim().toUpperCase() || "USD",
      pricesIncludeTax: fromTriState(this._plPricesIncludeTax),
      priority: Number.isFinite(Number(this._plPriority)) ? Number(this._plPriority) : 100,
      isActive: this._plIsActive,
      assignments: this._plAssignments,
    };

    const res = this._editingPriceListId
      ? await MerchelloApi.updatePriceList(this._editingPriceListId, payload)
      : await MerchelloApi.createPriceList(payload);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (res.error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Could not save price list", message: res.error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Price list saved", message: payload.name },
    });
    this._showPriceListForm = false;
    await this._loadAll();
  }

  private async _deletePriceList(pl: PriceListDto): Promise<void> {
    if (!(await this._confirm("Delete Price List", `Delete price list "${pl.name}" and all its price overrides?`))) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deletePriceList(pl.id);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Could not delete price list", message: error.message },
      });
      return;
    }

    if (this._selectedPriceList?.id === pl.id) {
      this._selectedPriceList = null;
    }
    this.#notificationContext?.peek("positive", {
      data: { headline: "Price list deleted", message: pl.name },
    });
    await this._loadAll();
  }

  private async _addOrUpdateEntry(): Promise<void> {
    if (!this._selectedPriceList) return;
    const productId = this._entryProductId.trim();
    const price = Number(this._entryPrice);
    const compareAt = this._entryCompareAtPrice.trim() ? Number(this._entryCompareAtPrice) : null;
    const minQuantity = Math.max(1, Number.parseInt(this._entryMinQty, 10) || 1);

    if (!productId || !Number.isFinite(price) || price < 0) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Valid Product GUID and non-negative Price are required." },
      });
      return;
    }

    this._isBusy = true;
    const { error } = await MerchelloApi.upsertPriceListEntries(this._selectedPriceList.id, [
      {
        productId,
        currencyCode: this._entryCurrency.trim().toUpperCase() || this._selectedPriceList.currencyCode,
        price,
        compareAtPrice: compareAt !== null && Number.isFinite(compareAt) ? compareAt : null,
        minQuantity,
      },
    ]);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to save price override", message: error.message },
      });
      return;
    }

    this._entryProductId = "";
    this._entryPrice = "";
    this._entryCompareAtPrice = "";
    this._entryMinQty = "1";
    this.#notificationContext?.peek("positive", {
      data: { headline: "Price override saved", message: `Fixed price ${price} saved.` },
    });
    await this._loadAll();
  }

  private async _deleteEntry(priceListId: string, entryId: string): Promise<void> {
    if (!(await this._confirm("Delete Price Override", "Remove this fixed price override from the price list?"))) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deletePriceListEntry(priceListId, entryId);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to delete entry", message: error.message },
      });
      return;
    }

    await this._loadAll();
  }

  override render() {
    return html`
      <div class="markets-layout">
        <div class="tab-bar">
          <uui-button
            look=${this._activeTab === "markets" ? "primary" : "secondary"}
            label="Markets"
            @click=${() => {
              this._activeTab = "markets";
            }}>
            Markets (${this._markets.length})
          </uui-button>
          <uui-button
            look=${this._activeTab === "price-lists" ? "primary" : "secondary"}
            label="Price Lists"
            @click=${() => {
              this._activeTab = "price-lists";
            }}>
            Price Lists (${this._priceLists.length})
          </uui-button>
        </div>

        ${this._isLoading
          ? html`<div class="loading-row"><uui-loader-circle></uui-loader-circle> Loading markets &amp; price lists...</div>`
          : this._activeTab === "markets"
            ? this._renderMarketsSection()
            : this._renderPriceListsSection()}
      </div>
    `;
  }

  private _renderMarketsSection() {
    return html`
      <uui-box headline="Regional Markets">
        <div slot="header-actions">
          ${this._canWriteCatalog
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Create Market"
                  @click=${() => this._openCreateMarket()}>
                  Create Market
                </uui-button>
              `
            : nothing}
        </div>

        <p class="intro">
          Group destination countries into regional Markets (e.g. UK, EU, US, Nordics) with local currency,
          percentage price adjustment, psychological rounding (.99 / .95), and optional tax-inclusive overrides.
        </p>

        ${this._showMarketForm ? this._renderMarketForm() : nothing}

        ${this._markets.length === 0
          ? html`<p class="empty">No regional markets configured yet. Store defaults and live FX conversion apply.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Market</uui-table-head-cell>
                  <uui-table-head-cell>Countries</uui-table-head-cell>
                  <uui-table-head-cell>Currency</uui-table-head-cell>
                  <uui-table-head-cell>Adjustment &amp; Rounding</uui-table-head-cell>
                  <uui-table-head-cell>Tax Mode</uui-table-head-cell>
                  <uui-table-head-cell>Status</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
                </uui-table-head>
                ${this._markets.map(
                  (m) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <strong>${m.name}</strong>
                        ${m.isDefault ? html`<uui-tag color="positive" look="primary" class="badge">Default</uui-tag>` : nothing}
                        <div class="sub"><code>${m.alias}</code>${m.defaultCulture ? ` · ${m.defaultCulture}` : ""}</div>
                      </uui-table-cell>
                      <uui-table-cell>${m.countryCodes.length > 0 ? m.countryCodes.join(", ") : "Any (fallback)"}</uui-table-cell>
                      <uui-table-cell><strong>${m.currencyCode}</strong></uui-table-cell>
                      <uui-table-cell>
                        ${m.percentageAdjustment !== 0 ? `${m.percentageAdjustment > 0 ? "+" : ""}${m.percentageAdjustment}% · ` : ""}
                        ${formatRoundingRuleLabel(m.roundingRule)}
                      </uui-table-cell>
                      <uui-table-cell>
                        ${m.pricesIncludeTax === null || m.pricesIncludeTax === undefined
                          ? "Inherit store"
                          : m.pricesIncludeTax
                            ? "Gross (Inc. Tax)"
                            : "Net (Excl. Tax)"}
                      </uui-table-cell>
                      <uui-table-cell>
                        <uui-tag color=${m.isActive ? "positive" : "default"} look="secondary">
                          ${m.isActive ? "Active" : "Inactive"}
                        </uui-tag>
                      </uui-table-cell>
                      <uui-table-cell>
                        <div class="row-actions">
                          ${this._canWriteCatalog
                            ? html`
                                <uui-button compact look="secondary" label="Edit ${m.name}" @click=${() => this._openEditMarket(m)}>
                                  Edit
                                </uui-button>
                                <uui-button
                                  compact
                                  look="outline"
                                  color="danger"
                                  label="Delete ${m.name}"
                                  ?disabled=${this._isBusy}
                                  @click=${() => void this._deleteMarket(m)}>
                                  Delete
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      </uui-table-cell>
                    </uui-table-row>
                  `,
                )}
              </uui-table>
            `}
      </uui-box>
    `;
  }

  private _renderMarketForm() {
    return html`
      <div class="editor-panel">
        <h4>${this._editingMarketId ? "Edit Market" : "Create Market"}</h4>
        <div class="form-grid">
          <div class="field">
            <label>Name *</label>
            <uui-input label="Market name" placeholder="European Union" .value=${this._mName} @input=${(e: Event) => (this._mName = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Alias</label>
            <uui-input label="Market alias" placeholder="eu" ?disabled=${Boolean(this._editingMarketId)} .value=${this._mAlias} @input=${(e: Event) => (this._mAlias = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Currency (ISO-4217)</label>
            <uui-input label="Currency" maxlength="3" .value=${this._mCurrency} @input=${(e: Event) => (this._mCurrency = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Default Culture (optional)</label>
            <uui-input label="Culture" placeholder="de-DE" .value=${this._mCulture} @input=${(e: Event) => (this._mCulture = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Country ISO-2 Codes (comma-separated)</label>
            <uui-input label="Countries" placeholder="DE, FR, NL, DK" .value=${this._mCountriesCsv} @input=${(e: Event) => (this._mCountriesCsv = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Price Adjustment (%)</label>
            <uui-input type="number" step="0.5" label="Percentage adjustment" .value=${String(this._mPercentage)} @input=${(e: Event) => (this._mPercentage = Number((e.target as HTMLInputElement).value) || 0)}></uui-input>
          </div>
          <div class="field">
            <label>Psychological Rounding</label>
            <select class="native-select" .value=${String(this._mRoundingRule)} @change=${(e: Event) => (this._mRoundingRule = Number((e.target as HTMLSelectElement).value))}>
              <option value="0">None (Exact FX)</option>
              <option value="10">Nearest Whole (e.g. 20.00)</option>
              <option value="20">.99 Ending (e.g. 19.99)</option>
              <option value="30">.95 Ending (e.g. 19.95)</option>
            </select>
          </div>
          <div class="field">
            <label>Catalog Pricing Mode Override</label>
            <select class="native-select" .value=${this._mPricesIncludeTax} @change=${(e: Event) => (this._mPricesIncludeTax = (e.target as HTMLSelectElement).value as TriState)}>
              <option value="inherit">Inherit Store Setting</option>
              <option value="true">Gross (Prices Include Tax)</option>
              <option value="false">Net (Prices Exclude Tax)</option>
            </select>
          </div>
          <div class="field">
            <label>Shipping Pricing Mode Override</label>
            <select class="native-select" .value=${this._mShippingIncludeTax} @change=${(e: Event) => (this._mShippingIncludeTax = (e.target as HTMLSelectElement).value as TriState)}>
              <option value="inherit">Inherit Store Setting</option>
              <option value="true">Gross (Shipping Includes Tax)</option>
              <option value="false">Net (Shipping Excludes Tax)</option>
            </select>
          </div>
          <div class="field toggles">
            <uui-toggle label="Active" .checked=${this._mIsActive} @change=${(e: Event) => (this._mIsActive = (e.target as HTMLInputElement).checked)}></uui-toggle>
            <uui-toggle label="Default Market" .checked=${this._mIsDefault} @change=${(e: Event) => (this._mIsDefault = (e.target as HTMLInputElement).checked)}></uui-toggle>
          </div>
        </div>
        <div class="form-actions">
          <uui-button look="primary" color="positive" label="Save Market" ?disabled=${this._isBusy} @click=${() => void this._saveMarket()}>
            Save Market
          </uui-button>
          <uui-button look="secondary" label="Cancel" @click=${() => (this._showMarketForm = false)}>
            Cancel
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderPriceListsSection() {
    return html`
      <uui-box headline="Fixed Multi-Currency &amp; B2B Price Lists">
        <div slot="header-actions">
          ${this._canWriteCatalog
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Create Price List"
                  @click=${() => this._openCreatePriceList()}>
                  Create Price List
                </uui-button>
              `
            : nothing}
        </div>

        <p class="intro">
          Assign exact presentment prices (e.g. exact $29.99 / €24.95 with zero FX rounding drift) and B2B
          quantity price breaks to Markets, Customer Segments, or Umbraco Member Groups.
        </p>

        ${this._showPriceListForm ? this._renderPriceListForm() : nothing}

        ${this._priceLists.length === 0
          ? html`<p class="empty">No price lists created yet.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Price List</uui-table-head-cell>
                  <uui-table-head-cell>Currency</uui-table-head-cell>
                  <uui-table-head-cell>Priority</uui-table-head-cell>
                  <uui-table-head-cell>Assignments</uui-table-head-cell>
                  <uui-table-head-cell>Entries</uui-table-head-cell>
                  <uui-table-head-cell>Status</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
                </uui-table-head>
                ${this._priceLists.map(
                  (pl) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <strong>${pl.name}</strong>
                        <div class="sub"><code>${pl.alias}</code></div>
                      </uui-table-cell>
                      <uui-table-cell><strong>${pl.currencyCode}</strong></uui-table-cell>
                      <uui-table-cell>${pl.priority}</uui-table-cell>
                      <uui-table-cell>
                        ${pl.assignments.length === 0
                          ? "Unassigned"
                          : pl.assignments.map((a) => formatAssignmentTypeLabel(a.assignmentType)).join(", ")}
                      </uui-table-cell>
                      <uui-table-cell>${pl.entries.length}</uui-table-cell>
                      <uui-table-cell>
                        <uui-tag color=${pl.isActive ? "positive" : "default"} look="secondary">
                          ${pl.isActive ? "Active" : "Inactive"}
                        </uui-tag>
                      </uui-table-cell>
                      <uui-table-cell>
                        <div class="row-actions">
                          <uui-button compact look="secondary" label="Manage entries for ${pl.name}" @click=${() => (this._selectedPriceList = pl)}>
                            Entries (${pl.entries.length})
                          </uui-button>
                          ${this._canWriteCatalog
                            ? html`
                                <uui-button compact look="secondary" label="Edit ${pl.name}" @click=${() => this._openEditPriceList(pl)}>
                                  Edit
                                </uui-button>
                                <uui-button
                                  compact
                                  look="outline"
                                  color="danger"
                                  label="Delete ${pl.name}"
                                  ?disabled=${this._isBusy}
                                  @click=${() => void this._deletePriceList(pl)}>
                                  Delete
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      </uui-table-cell>
                    </uui-table-row>
                  `,
                )}
              </uui-table>
            `}
      </uui-box>

      ${this._selectedPriceList ? this._renderPriceListEntriesBox(this._selectedPriceList) : nothing}
    `;
  }

  private _renderPriceListForm() {
    return html`
      <div class="editor-panel">
        <h4>${this._editingPriceListId ? "Edit Price List" : "Create Price List"}</h4>
        <div class="form-grid">
          <div class="field">
            <label>Name *</label>
            <uui-input label="Price list name" placeholder="US Fixed Retail" .value=${this._plName} @input=${(e: Event) => (this._plName = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Alias</label>
            <uui-input label="Price list alias" placeholder="us-fixed" ?disabled=${Boolean(this._editingPriceListId)} .value=${this._plAlias} @input=${(e: Event) => (this._plAlias = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Currency (ISO-4217)</label>
            <uui-input label="Currency" maxlength="3" .value=${this._plCurrency} @input=${(e: Event) => (this._plCurrency = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>Priority (lower wins)</label>
            <uui-input type="number" label="Priority" .value=${String(this._plPriority)} @input=${(e: Event) => (this._plPriority = Number((e.target as HTMLInputElement).value) || 100)}></uui-input>
          </div>
          <div class="field">
            <label>Tax Inclusion Override</label>
            <select class="native-select" .value=${this._plPricesIncludeTax} @change=${(e: Event) => (this._plPricesIncludeTax = (e.target as HTMLSelectElement).value as TriState)}>
              <option value="inherit">Inherit Market / Store</option>
              <option value="true">Gross (Inc. Tax)</option>
              <option value="false">Net (Excl. Tax)</option>
            </select>
          </div>
          <div class="field toggles">
            <uui-toggle label="Active" .checked=${this._plIsActive} @change=${(e: Event) => (this._plIsActive = (e.target as HTMLInputElement).checked)}></uui-toggle>
          </div>
        </div>

        <div class="assignments-section">
          <div class="assignments-header">
            <strong>Assignments (Market, Customer Segment, or Member Group)</strong>
            <uui-button
              compact
              look="secondary"
              label="Add Assignment"
              @click=${() => {
                this._plAssignments = [
                  ...this._plAssignments,
                  { assignmentType: 0, marketId: this._markets[0]?.id ?? null },
                ];
              }}>
              + Add Assignment
            </uui-button>
          </div>
          ${this._plAssignments.map((a, idx) => {
            const typeNum = toNumericAssignmentType(a.assignmentType);
            return html`
              <div class="assignment-row">
                <select
                  class="native-select"
                  .value=${String(typeNum)}
                  @change=${(e: Event) => {
                    const nextType = Number((e.target as HTMLSelectElement).value) as 0 | 10 | 20;
                    const next = [...this._plAssignments];
                    next[idx] = { assignmentType: nextType };
                    this._plAssignments = next;
                  }}>
                  <option value="0">Market</option>
                  <option value="10">Customer Segment</option>
                  <option value="20">Umbraco Member Group</option>
                </select>
                ${typeNum === 0
                  ? html`
                      <select
                        class="native-select"
                        .value=${a.marketId ?? ""}
                        @change=${(e: Event) => {
                          const next = [...this._plAssignments];
                          next[idx] = { ...next[idx], marketId: (e.target as HTMLSelectElement).value || null };
                          this._plAssignments = next;
                        }}>
                        <option value="">Select a market...</option>
                        ${this._markets.map(
                          (m) => html`<option value=${m.id}>${m.name} (${m.currencyCode})</option>`,
                        )}
                      </select>
                    `
                  : typeNum === 10
                    ? html`
                        <uui-input
                          label="Customer Segment GUID"
                          placeholder="Customer Segment GUID"
                          .value=${a.customerSegmentId ?? ""}
                          @input=${(e: Event) => {
                            const next = [...this._plAssignments];
                            next[idx] = { ...next[idx], customerSegmentId: (e.target as HTMLInputElement).value || null };
                            this._plAssignments = next;
                          }}></uui-input>
                      `
                    : html`
                        <uui-input
                          label="Member Group Name"
                          placeholder="Wholesale / VIP"
                          .value=${a.memberGroupName ?? ""}
                          @input=${(e: Event) => {
                            const next = [...this._plAssignments];
                            next[idx] = { ...next[idx], memberGroupName: (e.target as HTMLInputElement).value || null };
                            this._plAssignments = next;
                          }}></uui-input>
                      `}
                <uui-button
                  compact
                  look="outline"
                  color="danger"
                  label="Remove assignment"
                  @click=${() => {
                    this._plAssignments = this._plAssignments.filter((_, i) => i !== idx);
                  }}>
                  Remove
                </uui-button>
              </div>
            `;
          })}
        </div>

        <div class="form-actions">
          <uui-button look="primary" color="positive" label="Save Price List" ?disabled=${this._isBusy} @click=${() => void this._savePriceList()}>
            Save Price List
          </uui-button>
          <uui-button look="secondary" label="Cancel" @click=${() => (this._showPriceListForm = false)}>
            Cancel
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderPriceListEntriesBox(pl: PriceListDto) {
    return html`
      <uui-box headline=${`Price Overrides — ${pl.name} (${pl.currencyCode})`}>
        ${this._canWriteCatalog
          ? html`
              <div class="entry-form">
                <uui-input label="Product Variant GUID" placeholder="Product Variant GUID" .value=${this._entryProductId} @input=${(e: Event) => (this._entryProductId = (e.target as HTMLInputElement).value)}></uui-input>
                <uui-input label="Currency" placeholder=${pl.currencyCode} maxlength="3" .value=${this._entryCurrency} @input=${(e: Event) => (this._entryCurrency = (e.target as HTMLInputElement).value)}></uui-input>
                <uui-input type="number" step="0.01" label="Fixed Price" placeholder="29.99" .value=${this._entryPrice} @input=${(e: Event) => (this._entryPrice = (e.target as HTMLInputElement).value)}></uui-input>
                <uui-input type="number" step="0.01" label="Compare-At Price" placeholder="Compare-at (opt)" .value=${this._entryCompareAtPrice} @input=${(e: Event) => (this._entryCompareAtPrice = (e.target as HTMLInputElement).value)}></uui-input>
                <uui-input type="number" min="1" label="Min Qty" placeholder="Min Qty" .value=${this._entryMinQty} @input=${(e: Event) => (this._entryMinQty = (e.target as HTMLInputElement).value)}></uui-input>
                <uui-button look="primary" color="positive" label="Save Entry" ?disabled=${this._isBusy} @click=${() => void this._addOrUpdateEntry()}>
                  Save Override
                </uui-button>
              </div>
            `
          : nothing}

        ${pl.entries.length === 0
          ? html`<p class="empty">No fixed price overrides in this price list yet.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Product ID</uui-table-head-cell>
                  <uui-table-head-cell>Currency</uui-table-head-cell>
                  <uui-table-head-cell>Min Qty</uui-table-head-cell>
                  <uui-table-head-cell>Fixed Price</uui-table-head-cell>
                  <uui-table-head-cell>Compare-At</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
                </uui-table-head>
                ${pl.entries.map(
                  (e) => html`
                    <uui-table-row>
                      <uui-table-cell><code>${e.productId}</code></uui-table-cell>
                      <uui-table-cell>${e.currencyCode}</uui-table-cell>
                      <uui-table-cell>${e.minQuantity}+</uui-table-cell>
                      <uui-table-cell><strong>${formatCurrency(e.price, e.currencyCode)}</strong></uui-table-cell>
                      <uui-table-cell>${e.compareAtPrice != null ? formatCurrency(e.compareAtPrice, e.currencyCode) : "—"}</uui-table-cell>
                      <uui-table-cell>
                        ${this._canWriteCatalog
                          ? html`
                              <uui-button
                                compact
                                look="outline"
                                color="danger"
                                label="Delete entry"
                                ?disabled=${this._isBusy}
                                @click=${() => void this._deleteEntry(pl.id, e.id)}>
                                Delete
                              </uui-button>
                            `
                          : nothing}
                      </uui-table-cell>
                    </uui-table-row>
                  `,
                )}
              </uui-table>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
        padding: var(--uui-size-layout-1);
      }
      .markets-layout {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-layout-1);
      }
      .tab-bar {
        display: flex;
        gap: var(--uui-size-space-2);
      }
      .intro,
      .empty {
        margin: 0 0 var(--uui-size-space-4);
        color: var(--uui-color-text-alt);
      }
      .loading-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
      }
      .sub {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }
      .badge {
        margin-left: var(--uui-size-space-2);
      }
      .row-actions {
        display: flex;
        gap: var(--uui-size-space-2);
      }
      .editor-panel {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
      }
      .editor-panel h4 {
        margin: 0 0 var(--uui-size-space-3);
      }
      .form-grid {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(220px, 1fr));
        gap: var(--uui-size-space-3);
      }
      .field {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }
      .field label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
      }
      .toggles {
        justify-content: center;
        gap: var(--uui-size-space-2);
      }
      .native-select {
        height: 36px;
        padding: 0 var(--uui-size-space-2);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
      }
      .assignments-section {
        margin-top: var(--uui-size-space-4);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }
      .assignments-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
      }
      .assignment-row {
        display: grid;
        grid-template-columns: 180px 1fr auto;
        gap: var(--uui-size-space-2);
        align-items: center;
      }
      .entry-form {
        display: grid;
        grid-template-columns: 2fr 90px 110px 130px 90px auto;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-4);
        align-items: center;
      }
      .form-actions {
        margin-top: var(--uui-size-space-4);
        display: flex;
        gap: var(--uui-size-space-2);
      }
    `,
  ];
}

export default MerchelloMarketsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-markets-list": MerchelloMarketsListElement;
  }
}
