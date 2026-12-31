import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import type { CurrencyDto } from "@setup/types/setup.types.js";
import type { CustomerSegmentListItemDto } from "@customers/types/segment.types.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { localizeTerm } from "@localization/utils/localize.js";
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

function slugifyAlias(name: string): string {
  return name
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 64);
}

@customElement("merchello-markets-list")
export class MerchelloMarketsListElement extends UmbElementMixin(LitElement) {
  @state() private _activeTab: ActiveTab = "markets";
  @state() private _markets: MarketDto[] = [];
  @state() private _priceLists: PriceListDto[] = [];
  @state() private _currencies: CurrencyDto[] = [];
  @state() private _countries: CountryDto[] = [];
  @state() private _segments: CustomerSegmentListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _isBusy = false;

  // Market editor state
  @state() private _editingMarketId: string | null = null;
  @state() private _showMarketForm = false;
  @state() private _mName = "";
  @state() private _mAlias = "";
  @state() private _mAliasManuallyEdited = false;
  @state() private _mCurrency = "EUR";
  @state() private _mCulture = "";
  @state() private _mCountryCodes: string[] = [];
  @state() private _mCountryToAdd = "";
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
  @state() private _plAliasManuallyEdited = false;
  @state() private _plCurrency = "USD";
  @state() private _plPriority = 100;
  @state() private _plPricesIncludeTax: TriState = "inherit";
  @state() private _plIsActive = true;
  @state() private _plAssignments: PriceListAssignmentDto[] = [];

  // Selected Price List entry editor state
  @state() private _selectedPriceList: PriceListDto | null = null;
  @state() private _entryProductId = "";
  @state() private _entryProductName = "";
  @state() private _entryProductSku = "";
  @state() private _entryCurrency = "";
  @state() private _entryPrice = "";
  /** The store price that was filled in for the product; it means nothing in another currency. */
  #offeredEntryPrice = "";
  @state() private _entryCompareAtPrice = "";
  @state() private _entryMinQty = "1";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  private readonly _onStoreChanged = () => {
    this._selectedPriceList = null;
    this._clearSelectedEntryProduct();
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
    const [marketsRes, priceListsRes, currenciesRes, countriesRes, segmentsRes] = await Promise.all([
      MerchelloApi.getMarkets(true),
      MerchelloApi.getPriceLists(true),
      MerchelloApi.getCurrencies(),
      MerchelloApi.getCountries(),
      MerchelloApi.getCustomerSegments(),
    ]);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (marketsRes.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_failedToLoadMarkets", "Failed to load markets"),
          message: marketsRes.error.message,
        },
      });
    } else {
      this._markets = marketsRes.data ?? [];
    }

    if (priceListsRes.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_failedToLoadPriceLists", "Failed to load price lists"),
          message: priceListsRes.error.message,
        },
      });
    } else {
      this._priceLists = priceListsRes.data ?? [];
      if (this._selectedPriceList) {
        this._selectedPriceList =
          this._priceLists.find((pl) => pl.id === this._selectedPriceList?.id) ?? null;
      }
    }

    this._currencies = currenciesRes.data ?? [];
    this._countries = countriesRes.data ?? [];
    this._segments = segmentsRes.data ?? [];
  }

  private _getCountryName(code: string): string {
    const match = this._countries.find((c) => c.code.toUpperCase() === code.toUpperCase());
    return match ? `${match.name} (${match.code})` : code.toUpperCase();
  }

  private _getCurrencyOptions(selectedCode: string): Array<{ name: string; value: string; selected: boolean }> {
    const normalized = (selectedCode || "USD").toUpperCase();
    if (this._currencies.length > 0) {
      return this._currencies.map((c) => ({
        name: `${c.code} (${c.symbol}) — ${c.name}`,
        value: c.code,
        selected: c.code.toUpperCase() === normalized,
      }));
    }
    return [
      {
        name: localizeTerm(this, "merchelloMarkets_currencyFallbackUsd", "USD ($) — US Dollar"),
        value: "USD",
        selected: normalized === "USD",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_currencyFallbackGbp", "GBP (£) — British Pound"),
        value: "GBP",
        selected: normalized === "GBP",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_currencyFallbackEur", "EUR (€) — Euro"),
        value: "EUR",
        selected: normalized === "EUR",
      },
    ];
  }

  private _formatAssignmentDisplay(a: PriceListAssignmentDto): string {
    const typeNum = toNumericAssignmentType(a.assignmentType);
    if (typeNum === 0 && a.marketId) {
      const market = this._markets.find((m) => m.id.toLowerCase() === a.marketId!.toLowerCase());
      return market
        ? localizeTerm(this, "merchelloMarkets_assignmentMarketNamed", "Market: %0%", market.name)
        : localizeTerm(this, "merchelloMarkets_assignmentMarket", "Market");
    }
    if (typeNum === 10 && a.customerSegmentId) {
      const segment = this._segments.find((s) => s.id.toLowerCase() === a.customerSegmentId!.toLowerCase());
      return segment
        ? localizeTerm(this, "merchelloMarkets_assignmentSegmentNamed", "Segment: %0%", segment.name)
        : localizeTerm(this, "merchelloMarkets_assignmentCustomerSegment", "Customer Segment");
    }
    if (typeNum === 20 && a.memberGroupName) {
      return localizeTerm(this, "merchelloMarkets_assignmentMemberGroupNamed", "Member Group: %0%", a.memberGroupName);
    }
    return formatAssignmentTypeLabel(a.assignmentType);
  }

  private _openCreateMarket(): void {
    this._editingMarketId = null;
    this._mName = "";
    this._mAlias = "";
    this._mAliasManuallyEdited = false;
    this._mCurrency = "EUR";
    this._mCulture = "";
    this._mCountryCodes = [];
    this._mCountryToAdd = "";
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
    this._mAliasManuallyEdited = true;
    this._mCurrency = m.currencyCode;
    this._mCulture = m.defaultCulture ?? "";
    this._mCountryCodes = [...(m.countryCodes ?? [])];
    this._mCountryToAdd = "";
    this._mPercentage = m.percentageAdjustment;
    this._mRoundingRule = toNumericRoundingRule(m.roundingRule);
    this._mPricesIncludeTax = toTriState(m.pricesIncludeTax);
    this._mShippingIncludeTax = toTriState(m.shippingPricesIncludeTax);
    this._mIsDefault = m.isDefault;
    this._mIsActive = m.isActive;
    this._mSortOrder = m.sortOrder;
    this._showMarketForm = true;
  }

  private _addMarketCountry(code: string): void {
    const normalized = code.trim().toUpperCase();
    if (!normalized || normalized.length !== 2) return;
    if (!this._mCountryCodes.includes(normalized)) {
      this._mCountryCodes = [...this._mCountryCodes, normalized];
    }
    this._mCountryToAdd = "";
  }

  private _removeMarketCountry(code: string): void {
    this._mCountryCodes = this._mCountryCodes.filter((c) => c !== code);
  }

  private async _saveMarket(): Promise<void> {
    if (!this._mName.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_validationHeadline", "Validation"),
          message: localizeTerm(this, "merchelloMarkets_marketNameRequired", "Market name is required."),
        },
      });
      return;
    }

    this._isBusy = true;
    const payload = {
      name: this._mName.trim(),
      alias: (this._mAlias.trim() || slugifyAlias(this._mName)) || null,
      currencyCode: this._mCurrency.trim().toUpperCase() || "USD",
      defaultCulture: this._mCulture.trim() || null,
      pricesIncludeTax: fromTriState(this._mPricesIncludeTax),
      shippingPricesIncludeTax: fromTriState(this._mShippingIncludeTax),
      percentageAdjustment: Number(this._mPercentage) || 0,
      roundingRule: this._mRoundingRule,
      isDefault: this._mIsDefault,
      isActive: this._mIsActive,
      sortOrder: Number(this._mSortOrder) || 0,
      countryCodes: this._mCountryCodes,
    };

    const res = this._editingMarketId
      ? await MerchelloApi.updateMarket(this._editingMarketId, payload)
      : await MerchelloApi.createMarket(payload);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (res.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_couldNotSaveMarket", "Could not save market"),
          message: res.error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMarkets_marketSaved", "Market saved"),
        message: payload.name,
      },
    });
    this._showMarketForm = false;
    await this._loadAll();
  }

  private async _confirm(
    headline: string,
    content: string,
    confirmLabel = localizeTerm(this, "merchelloCommon_delete", "Delete"),
  ): Promise<boolean> {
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
    if (
      !(await this._confirm(
        localizeTerm(this, "merchelloMarkets_deleteMarketHeadline", "Delete market"),
        localizeTerm(this, "merchelloMarkets_deleteMarketConfirm", 'Delete market "%0%"? This cannot be undone.', m.name),
      ))
    ) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deleteMarket(m.id);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_couldNotDeleteMarket", "Could not delete market"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMarkets_marketDeleted", "Market deleted"),
        message: m.name,
      },
    });
    await this._loadAll();
  }

  private _openCreatePriceList(): void {
    this._editingPriceListId = null;
    this._plName = "";
    this._plAlias = "";
    this._plAliasManuallyEdited = false;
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
    this._plAliasManuallyEdited = true;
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
        data: {
          headline: localizeTerm(this, "merchelloMarkets_validationHeadline", "Validation"),
          message: localizeTerm(this, "merchelloMarkets_priceListNameRequired", "Price list name is required."),
        },
      });
      return;
    }

    this._isBusy = true;
    const payload = {
      name: this._plName.trim(),
      alias: (this._plAlias.trim() || slugifyAlias(this._plName)) || null,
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
        data: {
          headline: localizeTerm(this, "merchelloMarkets_couldNotSavePriceList", "Could not save price list"),
          message: res.error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMarkets_priceListSaved", "Price list saved"),
        message: payload.name,
      },
    });
    this._showPriceListForm = false;
    await this._loadAll();
  }

  private async _deletePriceList(pl: PriceListDto): Promise<void> {
    if (
      !(await this._confirm(
        localizeTerm(this, "merchelloMarkets_deletePriceListHeadline", "Delete price list"),
        localizeTerm(
          this,
          "merchelloMarkets_deletePriceListConfirm",
          'Delete price list "%0%" and all its price overrides?',
          pl.name,
        ),
      ))
    ) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deletePriceList(pl.id);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_couldNotDeletePriceList", "Could not delete price list"),
          message: error.message,
        },
      });
      return;
    }

    if (this._selectedPriceList?.id === pl.id) {
      this._selectedPriceList = null;
      this._clearSelectedEntryProduct();
    }
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMarkets_priceListDeleted", "Price list deleted"),
        message: pl.name,
      },
    });
    await this._loadAll();
  }

  private _changeEntryCurrency(currencyCode: string): void {
    this._entryCurrency = currencyCode;
    this.#withdrawOfferedEntryPrice();
  }

  /** The price that was filled in belongs to one product in one currency. A price that staff typed stays. */
  #withdrawOfferedEntryPrice(): void {
    if (this._entryPrice === this.#offeredEntryPrice) this._entryPrice = "";
    this.#offeredEntryPrice = "";
  }

  private _clearSelectedEntryProduct(): void {
    this._entryProductId = "";
    this._entryProductName = "";
    this._entryProductSku = "";
    this.#withdrawOfferedEntryPrice();
  }

  private async _pickEntryProduct(pl: PriceListDto): Promise<void> {
    if (!this.#modalManager) return;
    // Product prices are in the store currency, whatever currency the price list has.
    const { currencyCode: storeCurrencyCode, currencySymbol: storeCurrencySymbol } = await getStoreSettings();
    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: storeCurrencySymbol,
          currencyCode: storeCurrencyCode,
          selectRoots: false,
          propertyEditorMode: true,
          showAddons: false,
          maxItems: 1,
          currentSelections: this._entryProductId ? [this._entryProductId] : [],
        },
      },
    });
    try {
      const value = await modal.onSubmit();
      const first = value?.selections?.[0];
      if (!first) return;
      this._entryProductId = first.productId;
      this._entryProductName = first.name || localizeTerm(this, "merchelloMarkets_columnProduct", "Product");
      this._entryProductSku = first.sku ?? "";
      this.#withdrawOfferedEntryPrice();
      const entryCurrencyCode = this._entryCurrency || pl.currencyCode;
      const isStoreCurrency = entryCurrencyCode.toUpperCase() === storeCurrencyCode.toUpperCase();
      if (!this._entryPrice && isStoreCurrency && Number.isFinite(first.price)) {
        this._entryPrice = this.#offeredEntryPrice = String(first.price);
      }
    } catch {
      // User cancelled picker
    }
  }

  private async _addOrUpdateEntry(): Promise<void> {
    if (!this._selectedPriceList) return;
    const productId = this._entryProductId.trim();
    const price = Number(this._entryPrice);
    const compareAt = this._entryCompareAtPrice.trim() ? Number(this._entryCompareAtPrice) : null;
    const minQuantity = Math.max(1, Number.parseInt(this._entryMinQty, 10) || 1);

    if (!productId || !Number.isFinite(price) || price < 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloMarkets_entryValidationMessage",
            "Please select a product and enter a non-negative price.",
          ),
        },
      });
      return;
    }

    const currencyCode = this._entryCurrency.trim().toUpperCase() || this._selectedPriceList.currencyCode;
    this._isBusy = true;
    const { error } = await MerchelloApi.upsertPriceListEntries(this._selectedPriceList.id, [
      {
        productId,
        currencyCode,
        price,
        compareAtPrice: compareAt !== null && Number.isFinite(compareAt) ? compareAt : null,
        minQuantity,
      },
    ]);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_failedToSaveOverride", "Failed to save price override"),
          message: error.message,
        },
      });
      return;
    }

    const savedLabel = this._entryProductName || localizeTerm(this, "merchelloMarkets_columnProduct", "Product");
    this._clearSelectedEntryProduct();
    this._entryPrice = "";
    this._entryCompareAtPrice = "";
    this._entryMinQty = "1";
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMarkets_overrideSaved", "Price override saved"),
        message: localizeTerm(
          this,
          "merchelloMarkets_overrideSavedMessage",
          "%0% set to %1%.",
          savedLabel,
          formatCurrency(price, currencyCode),
        ),
      },
    });
    await this._loadAll();
  }

  private async _deleteEntry(priceListId: string, entryId: string): Promise<void> {
    if (
      !(await this._confirm(
        localizeTerm(this, "merchelloMarkets_deleteOverrideHeadline", "Delete price override"),
        localizeTerm(
          this,
          "merchelloMarkets_deleteOverrideConfirm",
          "Remove this fixed price override from the price list?",
        ),
      ))
    ) {
      return;
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.deletePriceListEntry(priceListId, entryId);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMarkets_failedToDeleteEntry", "Failed to delete entry"),
          message: error.message,
        },
      });
      return;
    }

    await this._loadAll();
  }

  override render() {
    return html`
      <div class="markets-layout">
        <uui-tab-group>
          <uui-tab
            label=${localizeTerm(this, "merchelloMarkets_tabMarkets", "Markets")}
            ?active=${this._activeTab === "markets"}
            @click=${() => {
              this._activeTab = "markets";
            }}>
            ${localizeTerm(this, "merchelloMarkets_tabMarketsCount", "Markets (%0%)", this._markets.length)}
          </uui-tab>
          <uui-tab
            label=${localizeTerm(this, "merchelloMarkets_tabPriceLists", "Price Lists")}
            ?active=${this._activeTab === "price-lists"}
            @click=${() => {
              this._activeTab = "price-lists";
            }}>
            ${localizeTerm(this, "merchelloMarkets_tabPriceListsCount", "Price Lists (%0%)", this._priceLists.length)}
          </uui-tab>
        </uui-tab-group>

        ${this._isLoading
          ? html`<div class="loading-row">
              <uui-loader-circle></uui-loader-circle>
              ${localizeTerm(this, "merchelloMarkets_loading", "Loading markets & price lists...")}
            </div>`
          : this._activeTab === "markets"
            ? this._renderMarketsSection()
            : this._renderPriceListsSection()}
      </div>
    `;
  }

  private _renderMarketsSection() {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloMarkets_regionalMarketsHeadline", "Regional Markets")}>
        <div slot="header-actions">
          ${this._canWriteCatalog
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloMarkets_createMarket", "Create market")}
                  @click=${() => this._openCreateMarket()}>
                  ${localizeTerm(this, "merchelloMarkets_createMarket", "Create market")}
                </uui-button>
              `
            : nothing}
        </div>

        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloMarkets_marketsIntro",
            "Group destination countries into regional Markets (e.g. UK, EU, US, Nordics) with local currency, percentage price adjustment, psychological rounding (.99 / .95), and optional tax-inclusive overrides.",
          )}
        </p>

        ${this._showMarketForm ? this._renderMarketForm() : nothing}

        ${this._markets.length === 0
          ? html`<p class="empty">
              ${localizeTerm(
                this,
                "merchelloMarkets_noMarketsEmpty",
                "No regional markets configured yet. Store defaults and live FX conversion apply.",
              )}
            </p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_assignmentMarket", "Market")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_columnCountries", "Countries")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloCommon_currency", "Currency")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_columnAdjustmentRounding", "Adjustment & Rounding")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_columnTaxMode", "Tax Mode")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloCommon_status", "Status")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="actions-col">
                      ${localizeTerm(this, "merchelloCommon_actions", "Actions")}
                    </uui-table-head-cell>
                  </uui-table-head>
                  ${this._markets.map(
                    (m) => html`
                      <uui-table-row>
                        <uui-table-cell>
                          <strong>${m.name}</strong>
                          ${m.isDefault
                            ? html`<uui-tag color="positive" look="primary" class="badge">
                                ${localizeTerm(this, "merchelloCommon_default", "Default")}
                              </uui-tag>`
                            : nothing}
                          <div class="sub"><code>${m.alias}</code>${m.defaultCulture ? ` · ${m.defaultCulture}` : ""}</div>
                        </uui-table-cell>
                        <uui-table-cell>
                          ${m.countryCodes.length > 0
                            ? m.countryCodes.join(", ")
                            : localizeTerm(this, "merchelloMarkets_anyFallback", "Any (fallback)")}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col"><strong>${m.currencyCode}</strong></uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          ${m.percentageAdjustment !== 0 ? `${m.percentageAdjustment > 0 ? "+" : ""}${m.percentageAdjustment}% · ` : ""}
                          ${formatRoundingRuleLabel(m.roundingRule)}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          ${m.pricesIncludeTax === null || m.pricesIncludeTax === undefined
                            ? localizeTerm(this, "merchelloMarkets_inheritStore", "Inherit store")
                            : m.pricesIncludeTax
                              ? localizeTerm(this, "merchelloMarkets_grossIncTax", "Gross (Inc. Tax)")
                              : localizeTerm(this, "merchelloMarkets_netExclTax", "Net (Excl. Tax)")}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          <uui-tag color=${m.isActive ? "positive" : "default"} look="secondary">
                            ${m.isActive
                              ? localizeTerm(this, "merchelloStatus_active", "Active")
                              : localizeTerm(this, "merchelloStatus_inactive", "Inactive")}
                          </uui-tag>
                        </uui-table-cell>
                        <uui-table-cell class="actions-col">
                          <div class="actions-cell">
                            ${this._canWriteCatalog
                              ? html`
                                  <uui-button
                                    compact
                                    look="secondary"
                                    label=${localizeTerm(this, "merchelloMarkets_editItemAria", "Edit %0%", m.name)}
                                    @click=${() => this._openEditMarket(m)}>
                                    ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                  </uui-button>
                                  <uui-button
                                    compact
                                    look="outline"
                                    color="danger"
                                    label=${localizeTerm(this, "merchelloMarkets_deleteItemAria", "Delete %0%", m.name)}
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._deleteMarket(m)}>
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
    `;
  }

  private _renderMarketForm() {
    const roundingOptions = [
      {
        name: localizeTerm(this, "merchelloMarkets_roundingNoneFx", "None (Exact FX)"),
        value: "0",
        selected: this._mRoundingRule === 0,
      },
      {
        name: localizeTerm(this, "merchelloMarkets_roundingNearestWhole", "Nearest Whole (e.g. 20.00)"),
        value: "10",
        selected: this._mRoundingRule === 10,
      },
      {
        name: localizeTerm(this, "merchelloMarkets_roundingDot99Ending", ".99 Ending (e.g. 19.99)"),
        value: "20",
        selected: this._mRoundingRule === 20,
      },
      {
        name: localizeTerm(this, "merchelloMarkets_roundingDot95Ending", ".95 Ending (e.g. 19.95)"),
        value: "30",
        selected: this._mRoundingRule === 30,
      },
    ];
    const catalogTaxOptions = [
      {
        name: localizeTerm(this, "merchelloMarkets_inheritStoreSetting", "Inherit Store Setting"),
        value: "inherit",
        selected: this._mPricesIncludeTax === "inherit",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_grossPricesIncludeTax", "Gross (Prices Include Tax)"),
        value: "true",
        selected: this._mPricesIncludeTax === "true",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_netPricesExcludeTax", "Net (Prices Exclude Tax)"),
        value: "false",
        selected: this._mPricesIncludeTax === "false",
      },
    ];
    const shippingTaxOptions = [
      {
        name: localizeTerm(this, "merchelloMarkets_inheritStoreSetting", "Inherit Store Setting"),
        value: "inherit",
        selected: this._mShippingIncludeTax === "inherit",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_grossShippingIncludesTax", "Gross (Shipping Includes Tax)"),
        value: "true",
        selected: this._mShippingIncludeTax === "true",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_netShippingExcludesTax", "Net (Shipping Excludes Tax)"),
        value: "false",
        selected: this._mShippingIncludeTax === "false",
      },
    ];
    const availableCountryOptions = [
      {
        name: localizeTerm(this, "merchelloMarkets_addCountryPlaceholder", "Add a country..."),
        value: "",
        selected: !this._mCountryToAdd,
      },
      ...this._countries
        .filter((c) => !this._mCountryCodes.includes(c.code.toUpperCase()))
        .map((c) => ({
          name: `${c.name} (${c.code})`,
          value: c.code,
          selected: this._mCountryToAdd.toUpperCase() === c.code.toUpperCase(),
        })),
    ];

    return html`
      <div class="editor-panel">
        <h4>
          ${this._editingMarketId
            ? localizeTerm(this, "merchelloMarkets_editMarketHeadline", "Edit market")
            : localizeTerm(this, "merchelloMarkets_createMarket", "Create market")}
        </h4>
        <div class="form-grid">
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_nameRequiredLabel", "Name *")}</label>
            <uui-input
              label=${localizeTerm(this, "merchelloMarkets_marketNameAria", "Market name")}
              placeholder=${localizeTerm(this, "merchelloMarkets_marketNamePlaceholder", "European Union")}
              .value=${this._mName}
              @input=${(e: Event) => {
                const value = (e.target as HTMLInputElement).value;
                this._mName = value;
                if (!this._editingMarketId && !this._mAliasManuallyEdited) {
                  this._mAlias = slugifyAlias(value);
                }
              }}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</label>
            <uui-input
              label=${localizeTerm(this, "merchelloMarkets_marketAliasAria", "Market alias")}
              placeholder="eu"
              ?disabled=${Boolean(this._editingMarketId)}
              .value=${this._mAlias}
              @input=${(e: Event) => {
                const value = (e.target as HTMLInputElement).value;
                this._mAlias = value;
                this._mAliasManuallyEdited = value.trim().length > 0;
              }}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloCommon_currency", "Currency")}</label>
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_marketCurrencyAria", "Market currency")}
              .options=${this._getCurrencyOptions(this._mCurrency)}
              @change=${(e: Event) => {
                this._mCurrency = (e.target as HTMLSelectElement).value || "USD";
              }}></uui-select>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_defaultCultureOptional", "Default culture (optional)")}</label>
            <uui-input
              label=${localizeTerm(this, "merchelloCommon_culture", "Culture")}
              placeholder="de-DE"
              .value=${this._mCulture}
              @input=${(e: Event) => (this._mCulture = (e.target as HTMLInputElement).value)}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_priceAdjustmentPercent", "Price adjustment (%)")}</label>
            <uui-input
              type="number"
              step="0.5"
              label=${localizeTerm(this, "merchelloMarkets_percentageAdjustmentAria", "Percentage adjustment")}
              .value=${String(this._mPercentage)}
              @input=${(e: Event) => (this._mPercentage = Number((e.target as HTMLInputElement).value) || 0)}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_psychologicalRounding", "Psychological rounding")}</label>
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_psychologicalRounding", "Psychological rounding")}
              .options=${roundingOptions}
              @change=${(e: Event) => (this._mRoundingRule = Number((e.target as HTMLSelectElement).value))}></uui-select>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_cataloguePricingModeOverride", "Catalogue pricing mode override")}</label>
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_cataloguePricingModeAria", "Catalogue pricing mode")}
              .options=${catalogTaxOptions}
              @change=${(e: Event) => (this._mPricesIncludeTax = (e.target as HTMLSelectElement).value as TriState)}></uui-select>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_shippingPricingModeOverride", "Shipping pricing mode override")}</label>
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_shippingPricingModeAria", "Shipping pricing mode")}
              .options=${shippingTaxOptions}
              @change=${(e: Event) => (this._mShippingIncludeTax = (e.target as HTMLSelectElement).value as TriState)}></uui-select>
          </div>
          <div class="field toggles">
            <uui-toggle
              label=${localizeTerm(this, "merchelloCommon_active", "Active")}
              .checked=${this._mIsActive}
              @change=${(e: Event) => (this._mIsActive = (e.target as HTMLInputElement).checked)}></uui-toggle>
            <uui-toggle
              label=${localizeTerm(this, "merchelloMarkets_defaultMarket", "Default market")}
              .checked=${this._mIsDefault}
              @change=${(e: Event) => (this._mIsDefault = (e.target as HTMLInputElement).checked)}></uui-toggle>
          </div>
        </div>

        <div class="countries-picker">
          <label class="section-label">
            ${localizeTerm(
              this,
              "merchelloMarkets_destinationCountriesLabel",
              "Destination countries (leave empty to match any country as fallback)",
            )}
          </label>
          <div class="country-add-row">
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_selectDestinationCountry", "Select destination country")}
              .options=${availableCountryOptions}
              @change=${(e: Event) => {
                const selected = (e.target as HTMLSelectElement).value;
                if (selected) {
                  this._addMarketCountry(selected);
                }
              }}></uui-select>
          </div>
          ${this._mCountryCodes.length > 0
            ? html`
                <div class="country-chips">
                  ${this._mCountryCodes.map(
                    (code) => html`
                      <span class="country-chip">
                        <span>${this._getCountryName(code)}</span>
                        <button
                          type="button"
                          class="chip-remove"
                          aria-label=${localizeTerm(this, "merchelloMarkets_removeCountryAria", "Remove %0%", code)}
                          @click=${() => this._removeMarketCountry(code)}>
                          ×
                        </button>
                      </span>
                    `,
                  )}
                </div>
              `
            : html`<span class="field-hint">
                ${localizeTerm(
                  this,
                  "merchelloMarkets_noCountriesSelectedHint",
                  "No specific countries selected — matches as fallback market.",
                )}
              </span>`}
        </div>

        <div class="form-actions">
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloMarkets_saveMarket", "Save market")}
            ?disabled=${this._isBusy}
            @click=${() => void this._saveMarket()}>
            ${localizeTerm(this, "merchelloMarkets_saveMarket", "Save market")}
          </uui-button>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => (this._showMarketForm = false)}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderPriceListsSection() {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloMarkets_priceListsHeadline", "Fixed Multi-Currency & B2B Price Lists")}>
        <div slot="header-actions">
          ${this._canWriteCatalog
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloMarkets_createPriceList", "Create price list")}
                  @click=${() => this._openCreatePriceList()}>
                  ${localizeTerm(this, "merchelloMarkets_createPriceList", "Create price list")}
                </uui-button>
              `
            : nothing}
        </div>

        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloMarkets_priceListsIntro",
            "Assign exact presentment prices (e.g. exact $29.99 / €24.95 with zero FX rounding drift) and B2B quantity price breaks to Markets, Customer Segments, or Umbraco Member Groups.",
          )}
        </p>

        ${this._showPriceListForm ? this._renderPriceListForm() : nothing}

        ${this._priceLists.length === 0
          ? html`<p class="empty">
              ${localizeTerm(this, "merchelloMarkets_noPriceListsEmpty", "No price lists created yet.")}
            </p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_columnPriceList", "Price list")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloCommon_currency", "Currency")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloCommon_priority", "Priority")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_columnAssignments", "Assignments")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloMarkets_columnEntries", "Entries")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloCommon_status", "Status")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="actions-col">
                      ${localizeTerm(this, "merchelloCommon_actions", "Actions")}
                    </uui-table-head-cell>
                  </uui-table-head>
                  ${this._priceLists.map(
                    (pl) => html`
                      <uui-table-row class=${this._selectedPriceList?.id === pl.id ? "selected-row" : ""}>
                        <uui-table-cell>
                          <strong>${pl.name}</strong>
                          <div class="sub"><code>${pl.alias}</code></div>
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col"><strong>${pl.currencyCode}</strong></uui-table-cell>
                        <uui-table-cell class="numeric-col">${pl.priority}</uui-table-cell>
                        <uui-table-cell>
                          ${pl.assignments.length === 0
                            ? localizeTerm(this, "merchelloMarkets_unassigned", "Unassigned")
                            : pl.assignments.map((a) => this._formatAssignmentDisplay(a)).join(", ")}
                        </uui-table-cell>
                        <uui-table-cell class="numeric-col">${pl.entries.length}</uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          <uui-tag color=${pl.isActive ? "positive" : "default"} look="secondary">
                            ${pl.isActive
                              ? localizeTerm(this, "merchelloStatus_active", "Active")
                              : localizeTerm(this, "merchelloStatus_inactive", "Inactive")}
                          </uui-tag>
                        </uui-table-cell>
                        <uui-table-cell class="actions-col">
                          <div class="actions-cell">
                            <uui-button
                              compact
                              look=${this._selectedPriceList?.id === pl.id ? "primary" : "secondary"}
                              label=${localizeTerm(this, "merchelloMarkets_manageEntriesAria", "Manage entries for %0%", pl.name)}
                              @click=${() => {
                                this._selectedPriceList = pl;
                                this._entryCurrency = pl.currencyCode;
                                this._clearSelectedEntryProduct();
                              }}>
                              ${localizeTerm(this, "merchelloMarkets_entriesCount", "Entries (%0%)", pl.entries.length)}
                            </uui-button>
                            ${this._canWriteCatalog
                              ? html`
                                  <uui-button
                                    compact
                                    look="secondary"
                                    label=${localizeTerm(this, "merchelloMarkets_editItemAria", "Edit %0%", pl.name)}
                                    @click=${() => this._openEditPriceList(pl)}>
                                    ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                  </uui-button>
                                  <uui-button
                                    compact
                                    look="outline"
                                    color="danger"
                                    label=${localizeTerm(this, "merchelloMarkets_deleteItemAria", "Delete %0%", pl.name)}
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._deletePriceList(pl)}>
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

      ${this._selectedPriceList ? this._renderPriceListEntriesBox(this._selectedPriceList) : nothing}
    `;
  }

  private _renderPriceListForm() {
    const taxOptions = [
      {
        name: localizeTerm(this, "merchelloMarkets_inheritMarketStore", "Inherit Market / Store"),
        value: "inherit",
        selected: this._plPricesIncludeTax === "inherit",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_grossIncTax", "Gross (Inc. Tax)"),
        value: "true",
        selected: this._plPricesIncludeTax === "true",
      },
      {
        name: localizeTerm(this, "merchelloMarkets_netExclTax", "Net (Excl. Tax)"),
        value: "false",
        selected: this._plPricesIncludeTax === "false",
      },
    ];

    return html`
      <div class="editor-panel">
        <h4>
          ${this._editingPriceListId
            ? localizeTerm(this, "merchelloMarkets_editPriceListHeadline", "Edit price list")
            : localizeTerm(this, "merchelloMarkets_createPriceList", "Create price list")}
        </h4>
        <div class="form-grid">
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_nameRequiredLabel", "Name *")}</label>
            <uui-input
              label=${localizeTerm(this, "merchelloMarkets_priceListNameAria", "Price list name")}
              placeholder=${localizeTerm(this, "merchelloMarkets_priceListNamePlaceholder", "US Fixed Retail")}
              .value=${this._plName}
              @input=${(e: Event) => {
                const value = (e.target as HTMLInputElement).value;
                this._plName = value;
                if (!this._editingPriceListId && !this._plAliasManuallyEdited) {
                  this._plAlias = slugifyAlias(value);
                }
              }}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</label>
            <uui-input
              label=${localizeTerm(this, "merchelloMarkets_priceListAliasAria", "Price list alias")}
              placeholder="us-fixed"
              ?disabled=${Boolean(this._editingPriceListId)}
              .value=${this._plAlias}
              @input=${(e: Event) => {
                const value = (e.target as HTMLInputElement).value;
                this._plAlias = value;
                this._plAliasManuallyEdited = value.trim().length > 0;
              }}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloCommon_currency", "Currency")}</label>
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_priceListCurrencyAria", "Price list currency")}
              .options=${this._getCurrencyOptions(this._plCurrency)}
              @change=${(e: Event) => (this._plCurrency = (e.target as HTMLSelectElement).value || "USD")}></uui-select>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_priorityLowerWins", "Priority (lower wins)")}</label>
            <uui-input
              type="number"
              label=${localizeTerm(this, "merchelloCommon_priority", "Priority")}
              .value=${String(this._plPriority)}
              @input=${(e: Event) => (this._plPriority = Number((e.target as HTMLInputElement).value) || 100)}></uui-input>
          </div>
          <div class="field">
            <label>${localizeTerm(this, "merchelloMarkets_taxInclusionOverride", "Tax inclusion override")}</label>
            <uui-select
              label=${localizeTerm(this, "merchelloMarkets_taxInclusionOverride", "Tax inclusion override")}
              .options=${taxOptions}
              @change=${(e: Event) => (this._plPricesIncludeTax = (e.target as HTMLSelectElement).value as TriState)}></uui-select>
          </div>
          <div class="field toggles">
            <uui-toggle
              label=${localizeTerm(this, "merchelloCommon_active", "Active")}
              .checked=${this._plIsActive}
              @change=${(e: Event) => (this._plIsActive = (e.target as HTMLInputElement).checked)}></uui-toggle>
          </div>
        </div>

        <div class="assignments-section">
          <div class="assignments-header">
            <strong>
              ${localizeTerm(
                this,
                "merchelloMarkets_assignmentsHeader",
                "Assignments (Market, Customer Segment, or Member Group)",
              )}
            </strong>
            <uui-button
              compact
              look="secondary"
              label=${localizeTerm(this, "merchelloMarkets_addAssignment", "Add assignment")}
              @click=${() => {
                this._plAssignments = [
                  ...this._plAssignments,
                  { assignmentType: 0, marketId: this._markets[0]?.id ?? null },
                ];
              }}>
              ${localizeTerm(this, "merchelloMarkets_addAssignmentButton", "+ Add assignment")}
            </uui-button>
          </div>
          ${this._plAssignments.map((a, idx) => {
            const typeNum = toNumericAssignmentType(a.assignmentType);
            const assignmentTypeOptions = [
              {
                name: localizeTerm(this, "merchelloMarkets_assignmentMarket", "Market"),
                value: "0",
                selected: typeNum === 0,
              },
              {
                name: localizeTerm(this, "merchelloMarkets_assignmentCustomerSegment", "Customer Segment"),
                value: "10",
                selected: typeNum === 10,
              },
              {
                name: localizeTerm(this, "merchelloMarkets_assignmentUmbracoMemberGroup", "Umbraco Member Group"),
                value: "20",
                selected: typeNum === 20,
              },
            ];
            const marketOptions = [
              {
                name: localizeTerm(this, "merchelloMarkets_selectMarketPlaceholder", "Select a market..."),
                value: "",
                selected: !a.marketId,
              },
              ...this._markets.map((m) => ({
                name: `${m.name} (${m.currencyCode})`,
                value: m.id,
                selected: Boolean(a.marketId && m.id.toLowerCase() === a.marketId.toLowerCase()),
              })),
            ];
            const segmentOptions = [
              {
                name:
                  this._segments.length > 0
                    ? localizeTerm(this, "merchelloMarkets_selectSegmentPlaceholder", "Select a customer segment...")
                    : localizeTerm(this, "merchelloMarkets_noSegmentsYet", "No customer segments created yet"),
                value: "",
                selected: !a.customerSegmentId,
              },
              ...this._segments.map((s) => ({
                name: localizeTerm(this, "merchelloMarkets_segmentMemberCount", "%0% (%1% members)", s.name, s.memberCount),
                value: s.id,
                selected: Boolean(a.customerSegmentId && s.id.toLowerCase() === a.customerSegmentId.toLowerCase()),
              })),
            ];

            return html`
              <div class="assignment-row">
                <uui-select
                  label=${localizeTerm(this, "merchelloMarkets_assignmentTypeAria", "Assignment type")}
                  .options=${assignmentTypeOptions}
                  @change=${(e: Event) => {
                    const nextType = Number((e.target as HTMLSelectElement).value) as 0 | 10 | 20;
                    const next = [...this._plAssignments];
                    next[idx] = {
                      assignmentType: nextType,
                      marketId: nextType === 0 ? (this._markets[0]?.id ?? null) : null,
                      customerSegmentId: nextType === 10 ? (this._segments[0]?.id ?? null) : null,
                    };
                    this._plAssignments = next;
                  }}></uui-select>
                ${typeNum === 0
                  ? html`
                      <uui-select
                        label=${localizeTerm(this, "merchelloMarkets_assignmentMarket", "Market")}
                        .options=${marketOptions}
                        @change=${(e: Event) => {
                          const next = [...this._plAssignments];
                          next[idx] = { ...next[idx], marketId: (e.target as HTMLSelectElement).value || null };
                          this._plAssignments = next;
                        }}></uui-select>
                    `
                  : typeNum === 10
                    ? html`
                        <uui-select
                          label=${localizeTerm(this, "merchelloMarkets_assignmentCustomerSegment", "Customer Segment")}
                          .options=${segmentOptions}
                          @change=${(e: Event) => {
                            const next = [...this._plAssignments];
                            next[idx] = {
                              ...next[idx],
                              customerSegmentId: (e.target as HTMLSelectElement).value || null,
                            };
                            this._plAssignments = next;
                          }}></uui-select>
                      `
                    : html`
                        <uui-input
                          label=${localizeTerm(this, "merchelloMarkets_memberGroupNameAria", "Member group name")}
                          placeholder=${localizeTerm(this, "merchelloMarkets_memberGroupPlaceholder", "Wholesale / VIP")}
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
                  label=${localizeTerm(this, "merchelloMarkets_removeAssignmentAria", "Remove assignment")}
                  @click=${() => {
                    this._plAssignments = this._plAssignments.filter((_, i) => i !== idx);
                  }}>
                  ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                </uui-button>
              </div>
            `;
          })}
        </div>

        <div class="form-actions">
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloMarkets_savePriceList", "Save price list")}
            ?disabled=${this._isBusy}
            @click=${() => void this._savePriceList()}>
            ${localizeTerm(this, "merchelloMarkets_savePriceList", "Save price list")}
          </uui-button>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => (this._showPriceListForm = false)}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderPriceListEntriesBox(pl: PriceListDto) {
    const activeEntryCurrency = this._entryCurrency || pl.currencyCode;
    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloMarkets_priceOverridesHeadline",
          "Price Overrides — %0% (%1%)",
          pl.name,
          pl.currencyCode,
        )}>
        <div slot="header-actions">
          <uui-button
            compact
            look="outline"
            label=${localizeTerm(this, "merchelloMarkets_closeEntriesPanelAria", "Close entries panel")}
            @click=${() => (this._selectedPriceList = null)}>
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
        </div>

        ${this._canWriteCatalog
          ? html`
              <div class="entry-editor-card">
                <div class="entry-product-picker-row">
                  <div class="picked-product-slot">
                    ${this._entryProductId
                      ? html`
                          <div class="picked-product-pill">
                            <uui-icon name="icon-box"></uui-icon>
                            <div class="picked-product-meta">
                              <strong>${this._entryProductName}</strong>
                              ${this._entryProductSku ? html`<code>${this._entryProductSku}</code>` : nothing}
                            </div>
                            <uui-button
                              compact
                              look="outline"
                              label=${localizeTerm(this, "merchelloMarkets_changeProductAria", "Change product")}
                              @click=${() => void this._pickEntryProduct(pl)}>
                              ${localizeTerm(this, "merchelloMarkets_changeButton", "Change")}
                            </uui-button>
                            <uui-button
                              compact
                              look="outline"
                              color="danger"
                              label=${localizeTerm(this, "merchelloMarkets_clearSelectedProductAria", "Clear selected product")}
                              @click=${() => this._clearSelectedEntryProduct()}>
                              ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                            </uui-button>
                          </div>
                        `
                      : html`
                          <uui-button
                            look="secondary"
                            label=${localizeTerm(this, "merchelloMarkets_selectProductVariantAria", "Select product variant")}
                            @click=${() => void this._pickEntryProduct(pl)}>
                            <uui-icon name="icon-box"></uui-icon>
                            ${localizeTerm(this, "merchelloMarkets_selectProductVariantButton", "Select product variant...")}
                          </uui-button>
                        `}
                  </div>
                </div>

                <div class="entry-form">
                  <div class="field">
                    <label>${localizeTerm(this, "merchelloCommon_currency", "Currency")}</label>
                    <uui-select
                      label=${localizeTerm(this, "merchelloMarkets_overrideCurrencyAria", "Override currency")}
                      .options=${this._getCurrencyOptions(activeEntryCurrency)}
                      @change=${(e: Event) => this._changeEntryCurrency((e.target as HTMLSelectElement).value || pl.currencyCode)}></uui-select>
                  </div>
                  <div class="field">
                    <label>${localizeTerm(this, "merchelloMarkets_fixedPriceRequiredLabel", "Fixed price *")}</label>
                    <uui-input
                      type="number"
                      step="0.01"
                      label=${localizeTerm(this, "merchelloMarkets_fixedPriceLabel", "Fixed price")}
                      placeholder="29.99"
                      .value=${this._entryPrice}
                      @input=${(e: Event) => (this._entryPrice = (e.target as HTMLInputElement).value)}></uui-input>
                  </div>
                  <div class="field">
                    <label>${localizeTerm(this, "merchelloMarkets_compareAtPriceLabel", "Compare-at price")}</label>
                    <uui-input
                      type="number"
                      step="0.01"
                      label=${localizeTerm(this, "merchelloMarkets_compareAtPriceLabel", "Compare-at price")}
                      placeholder=${localizeTerm(this, "merchelloCommon_optional", "Optional")}
                      .value=${this._entryCompareAtPrice}
                      @input=${(e: Event) => (this._entryCompareAtPrice = (e.target as HTMLInputElement).value)}></uui-input>
                  </div>
                  <div class="field">
                    <label>${localizeTerm(this, "merchelloMarkets_minQtyLabel", "Min qty")}</label>
                    <uui-input
                      type="number"
                      min="1"
                      label=${localizeTerm(this, "merchelloMarkets_minQtyLabel", "Min qty")}
                      .value=${this._entryMinQty}
                      @input=${(e: Event) => (this._entryMinQty = (e.target as HTMLInputElement).value)}></uui-input>
                  </div>
                  <div class="field entry-submit">
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(this, "merchelloMarkets_saveEntryAria", "Save entry")}
                      ?disabled=${this._isBusy || !this._entryProductId}
                      @click=${() => void this._addOrUpdateEntry()}>
                      ${localizeTerm(this, "merchelloMarkets_saveOverride", "Save override")}
                    </uui-button>
                  </div>
                </div>
              </div>
            `
          : nothing}

        ${pl.entries.length === 0
          ? html`<p class="empty">
              ${localizeTerm(this, "merchelloMarkets_noOverridesEmpty", "No fixed price overrides in this price list yet.")}
            </p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloMarkets_columnProduct", "Product")}
                    </uui-table-head-cell>
                    <uui-table-head-cell>
                      ${localizeTerm(this, "merchelloCommon_currency", "Currency")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloMarkets_minQtyLabel", "Min qty")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloMarkets_fixedPriceLabel", "Fixed price")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="numeric-col">
                      ${localizeTerm(this, "merchelloMarkets_columnCompareAt", "Compare-at")}
                    </uui-table-head-cell>
                    <uui-table-head-cell class="actions-col">
                      ${localizeTerm(this, "merchelloCommon_actions", "Actions")}
                    </uui-table-head-cell>
                  </uui-table-head>
                  ${pl.entries.map(
                    (e) => html`
                      <uui-table-row>
                        <uui-table-cell>
                          <strong>${e.productName || localizeTerm(this, "merchelloMarkets_columnProduct", "Product")}</strong>
                          ${e.productSku ? html`<div class="sub"><code>${e.productSku}</code></div>` : nothing}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col">${e.currencyCode}</uui-table-cell>
                        <uui-table-cell class="numeric-col">${e.minQuantity}+</uui-table-cell>
                        <uui-table-cell class="numeric-col"><strong>${formatCurrency(e.price, e.currencyCode)}</strong></uui-table-cell>
                        <uui-table-cell class="numeric-col">${e.compareAtPrice != null ? formatCurrency(e.compareAtPrice, e.currencyCode) : "—"}</uui-table-cell>
                        <uui-table-cell class="actions-col">
                          <div class="actions-cell">
                            ${this._canWriteCatalog
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    color="danger"
                                    label=${localizeTerm(this, "merchelloMarkets_deleteEntryAria", "Delete entry")}
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._deleteEntry(pl.id, e.id)}>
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
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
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
        margin-inline-start: var(--uui-size-space-2);
      }
      .row-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-wrap: nowrap;
        white-space: nowrap;
      }
      uui-table-row.selected-row {
        background: color-mix(in srgb, var(--uui-color-selected, #3544b1) 6%, transparent);
      }
      .editor-panel,
      .entry-editor-card {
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
      .field label,
      .section-label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text);
      }
      .field uui-input,
      .field uui-select {
        width: 100%;
      }
      .field.toggles {
        justify-content: flex-end;
        gap: var(--uui-size-space-2);
      }
      .countries-picker {
        margin-top: var(--uui-size-space-4);
        padding-top: var(--uui-size-space-3);
        border-top: 1px solid var(--uui-color-divider);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }
      .country-add-row uui-select {
        max-width: 340px;
        width: 100%;
      }
      .country-chips {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }
      .country-chip {
        display: inline-flex;
        align-items: center;
        gap: 6px;
        padding: 3px 10px;
        border-radius: 999px;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        font-size: var(--uui-type-small-size);
      }
      .chip-remove {
        border: none;
        background: transparent;
        color: var(--uui-color-text-alt);
        cursor: pointer;
        font-size: 1rem;
        line-height: 1;
        padding: 0 2px;
      }
      .chip-remove:hover {
        color: var(--uui-color-danger);
      }
      .field-hint {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }
      .assignments-section {
        margin-top: var(--uui-size-space-4);
        padding-top: var(--uui-size-space-3);
        border-top: 1px solid var(--uui-color-divider);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }
      .assignments-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
        gap: var(--uui-size-space-2);
      }
      .assignment-row {
        display: grid;
        grid-template-columns: 200px 1fr auto;
        gap: var(--uui-size-space-2);
        align-items: center;
      }
      .assignment-row uui-select,
      .assignment-row uui-input {
        width: 100%;
      }
      .entry-product-picker-row {
        margin-bottom: var(--uui-size-space-3);
      }
      .picked-product-pill {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
      }
      .picked-product-meta {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex: 1;
        min-width: 160px;
      }
      .entry-form {
        display: grid;
        grid-template-columns: 1.4fr 1fr 1fr 0.7fr auto;
        gap: var(--uui-size-space-3);
        align-items: end;
      }
      @media (max-width: 900px) {
        .entry-form {
          grid-template-columns: 1fr 1fr;
        }
      }
      .entry-submit {
        justify-content: flex-end;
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
