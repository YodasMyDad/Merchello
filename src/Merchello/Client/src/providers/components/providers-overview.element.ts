import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import {
  PROVIDER_CATEGORIES,
  type ProviderCategoryDefinition,
} from "@providers/types/provider-category.types.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import {
  ALL_STORES_TOKEN,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";
import { getProvidersViewHref, type ProvidersViewPathname } from "@shared/utils/navigation.js";
import { overviewHubStyles } from "@shared/styles/overview-hub.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface ProviderCategorySummary {
  statusText: string;
  isConfigured: boolean;
  hasStoreOverride: boolean;
}

@customElement("merchello-providers-overview")
export class MerchelloProvidersOverviewElement extends UmbElementMixin(LitElement) {
  @state()
  private _isSimpleMode = false;

  @state()
  private _isLoadingSummaries = true;

  @state()
  private _summaries: Partial<Record<ProvidersViewPathname, ProviderCategorySummary>> = {};

  #storeController = new MerchelloActiveStoreController(this);
  #isConnected = false;
  #loadRequestId = 0;
  #unsubscribeStoreSettings?: () => void;

  #onStoreChanged = (): void => {
    if (this.#isConnected) {
      void this._loadSummaries();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      if (this._isSimpleMode !== settings.isSimpleMode) {
        this._isSimpleMode = settings.isSimpleMode;
      }
    });
    void this._loadSummaries();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    super.disconnectedCallback();
  }

  private async _loadSummaries(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoadingSummaries = true;

    const settings = await getStoreSettings();
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;
    this._isSimpleMode = settings.isSimpleMode;

    const isMultiStore =
      this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores =
      (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const activeStore = this.#storeController.activeStore;
    const isStoreOverrideScope = Boolean(
      isMultiStore && !isAllStores && activeStore && !activeStore.isDefault,
    );

    const [
      paymentsRes,
      shippingRes,
      taxRes,
      exchangeRes,
      addressRes,
      fulfilmentRes,
      reviewsRes,
      searchRes,
      overridesRes,
    ] = await Promise.all([
      MerchelloApi.getPaymentProviders().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getShippingProviders().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getTaxProviders().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getExchangeRateProviders().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getAddressLookupProviders().catch(() => ({ data: undefined, error: undefined })),
      settings.isSimpleMode
        ? Promise.resolve({ data: undefined, error: undefined })
        : MerchelloApi.getFulfilmentProviderConfigurations().catch(() => ({
            data: undefined,
            error: undefined,
          })),
      MerchelloApi.getReviewProviders().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.getSearchProviders().catch(() => ({ data: undefined, error: undefined })),
      isStoreOverrideScope && activeStore
        ? MerchelloApi.getStoreProviderOverrides(activeStore.id).catch(() => ({
            data: undefined,
            error: undefined,
          }))
        : Promise.resolve({ data: undefined, error: undefined }),
    ]);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    const nextSummaries: Partial<Record<ProvidersViewPathname, ProviderCategorySummary>> = {};

    if (paymentsRes.data) {
      const enabled = paymentsRes.data.filter((p) => p.isEnabled);
      nextSummaries.payments = {
        statusText: this._formatMultiProviderSummary(enabled.map((p) => p.displayName)),
        isConfigured: enabled.length > 0,
        hasStoreOverride: paymentsRes.data.some((p) => p.isStoreOverride),
      };
    }

    if (shippingRes.data) {
      const enabled = shippingRes.data.filter((p) => p.isEnabled);
      nextSummaries.shipping = {
        statusText: this._formatMultiProviderSummary(enabled.map((p) => p.displayName)),
        isConfigured: enabled.length > 0,
        hasStoreOverride: shippingRes.data.some((p) => p.isStoreOverride),
      };
    }

    if (taxRes.data) {
      const active = taxRes.data.find((p) => p.isActive);
      nextSummaries.tax = {
        statusText: this._formatSingleProviderSummary(active?.displayName),
        isConfigured: Boolean(active),
        hasStoreOverride: taxRes.data.some((p) => p.isStoreOverride),
      };
    }

    if (exchangeRes.data) {
      const active = exchangeRes.data.find((p) => p.isActive);
      nextSummaries["exchange-rates"] = {
        statusText: this._formatSingleProviderSummary(active?.displayName),
        isConfigured: Boolean(active),
        hasStoreOverride: exchangeRes.data.some((p) => p.isStoreOverride),
      };
    }

    if (addressRes.data) {
      const active = addressRes.data.find((p) => p.isActive);
      nextSummaries["address-lookup"] = {
        statusText: this._formatSingleProviderSummary(active?.displayName),
        isConfigured: Boolean(active),
        hasStoreOverride: addressRes.data.some((p) => p.isStoreOverride),
      };
    }

    if (fulfilmentRes.data) {
      const enabled = fulfilmentRes.data.filter((p) => p.isEnabled);
      const hasFulfilmentOverride = Boolean(
        overridesRes.data?.some(
          (o) => o.hasStoreOverride && o.providerType.toLowerCase().includes("fulfil"),
        ),
      );
      nextSummaries.fulfilment = {
        statusText: this._formatMultiProviderSummary(enabled.map((p) => p.displayName)),
        isConfigured: enabled.length > 0,
        hasStoreOverride: hasFulfilmentOverride,
      };
    }

    if (reviewsRes.data) {
      const active = reviewsRes.data.find((p) => p.isActive);
      nextSummaries.reviews = {
        statusText: this._formatSingleProviderSummary(active?.displayName),
        isConfigured: Boolean(active),
        hasStoreOverride: reviewsRes.data.some((p) => p.isStoreOverride),
      };
    }

    if (searchRes.data) {
      const active = searchRes.data.find((p) => p.isActive);
      nextSummaries.search = {
        statusText: this._formatSingleProviderSummary(active?.displayName),
        isConfigured: Boolean(active),
        hasStoreOverride: false,
      };
    }

    this._summaries = nextSummaries;
    this._isLoadingSummaries = false;
  }

  private _formatMultiProviderSummary(enabledNames: string[]): string {
    if (enabledNames.length === 0) {
      return localizeTerm(this, "merchelloProviders_noneConfigured", "None configured");
    }
    if (enabledNames.length === 1) {
      return localizeTerm(
        this,
        "merchelloProviders_overviewActiveSingle",
        "Active: %0%",
        enabledNames[0],
      );
    }
    const preview = enabledNames.slice(0, 2).join(", ");
    const remaining = enabledNames.length - 2;
    return remaining > 0
      ? localizeTerm(
          this,
          "merchelloProviders_overviewEnabledListMore",
          "%0% enabled (%1% +%2%)",
          enabledNames.length,
          preview,
          remaining,
        )
      : localizeTerm(
          this,
          "merchelloProviders_overviewEnabledList",
          "%0% enabled (%1%)",
          enabledNames.length,
          preview,
        );
  }

  private _formatSingleProviderSummary(activeName?: string): string {
    if (!activeName) {
      return localizeTerm(this, "merchelloProviders_noneConfigured", "None configured");
    }
    return localizeTerm(
      this,
      "merchelloProviders_overviewActiveSingle",
      "Active: %0%",
      activeName,
    );
  }

  private _renderCard(category: ProviderCategoryDefinition) {
    const summary = this._summaries[category.key];
    const title = localizeTerm(this, category.labelKey, category.fallbackLabel);
    const description = localizeTerm(this, category.descriptionKey, category.fallbackDescription);

    const isMultiStore =
      this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores =
      (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const activeStore = this.#storeController.activeStore;
    const isStoreOverrideScope = Boolean(
      isMultiStore && !isAllStores && activeStore && !activeStore.isDefault,
    );

    return html`
      <a class="hub-card" href=${getProvidersViewHref(category.key)}>
        <div class="hub-card-header">
          <div class="hub-card-icon">
            <umb-icon name=${category.icon}></umb-icon>
          </div>
          <div class="hub-card-title-group">
            <h3 class="hub-card-title">${title}</h3>
          </div>
          <uui-icon class="hub-card-arrow" name="icon-navigation-right"></uui-icon>
        </div>

        <p class="hub-card-description">${description}</p>

        <div class="hub-card-footer">
          ${this._isLoadingSummaries && !summary
            ? html`
                <span class="hub-loading-dot">
                  ${localizeTerm(this, "merchelloCommon_loading", "Loading...")}
                </span>
              `
            : summary
              ? html`
                  <uui-tag
                    look="secondary"
                    color=${summary.isConfigured ? "positive" : "default"}>
                    ${summary.statusText}
                  </uui-tag>
                `
              : nothing}

          ${isMultiStore && category.isGlobalOnly
            ? html`
                <uui-tag look="outline">
                  ${localizeTerm(this, "merchelloProviders_scopeGlobal", "Global")}
                </uui-tag>
              `
            : isStoreOverrideScope && summary
              ? html`
                  <uui-tag
                    look="outline"
                    color=${summary.hasStoreOverride ? "warning" : "default"}>
                    ${summary.hasStoreOverride
                      ? localizeTerm(
                          this,
                          "merchelloProviders_scopeStoreOverride",
                          "Store Override",
                        )
                      : localizeTerm(
                          this,
                          "merchelloProviders_scopeInheritsGlobal",
                          "Inherits Global",
                        )}
                  </uui-tag>
                `
              : nothing}
        </div>
      </a>
    `;
  }

  override render() {
    const visibleCategories = PROVIDER_CATEGORIES.filter(
      (category) => !category.requiresAdvancedMode || !this._isSimpleMode,
    );

    return html`
      <div class="hub-container">
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloProviders_overviewHeadline",
            "Provider Categories",
          )}>
          <p class="hub-intro">
            ${localizeTerm(
              this,
              "merchelloProviders_overviewIntro",
              "Select a provider category below or expand Providers in the sidebar to configure integrations, credentials, and health tests.",
            )}
          </p>

          <div class="hub-grid">
            ${visibleCategories.map((category) => this._renderCard(category))}
          </div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    overviewHubStyles,
    css`
      uui-tag {
        font-size: 0.75rem;
      }
    `,
  ];
}

export default MerchelloProvidersOverviewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-providers-overview": MerchelloProvidersOverviewElement;
  }
}
