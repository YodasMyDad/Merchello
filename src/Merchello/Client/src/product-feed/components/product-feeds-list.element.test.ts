import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getProductFeeds: vi.fn(),
  rebuildProductFeed: vi.fn(),
  deleteProductFeed: vi.fn(),
}));

const storeSettingsMock = vi.hoisted(() => ({
  getStoreSettings: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({
      strings: [...strings],
      values,
    }),
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => storeSettingsMock);

vi.mock("@shared/utils/formatting.js", () => ({
  formatRelativeDate: (value: string) => value,
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getProductFeedCreateHref: () => "/merchello/product-feeds/create",
  getProductFeedDetailHref: (id: string) => `/merchello/product-feeds/${id}`,
  navigateToProductFeedDetail: vi.fn(),
}));

vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));
vi.mock("@shared/components/pagination.element.js", () => ({}));
vi.mock("@shared/styles/collection-layout.styles.js", () => ({
  collectionLayoutStyles: "",
}));
vi.mock("@product-feed/modals/product-feed-validation-modal.token.js", () => ({
  MERCHELLO_PRODUCT_FEED_VALIDATION_MODAL: Symbol("MERCHELLO_PRODUCT_FEED_VALIDATION_MODAL"),
}));

import { createDefaultProductFeedOptions } from "@product-feed/types/product-feed.types.js";
import type { ProductFeedListItemDto } from "@product-feed/types/product-feed.types.js";
import { MerchelloProductFeedsListElement } from "@product-feed/components/product-feeds-list.element.js";

function createSampleFeeds(): ProductFeedListItemDto[] {
  return [
    {
      id: "feed-google",
      name: "Google US Main",
      slug: "ab12-google-us",
      isEnabled: true,
      channel: "google-shopping",
      channelLabel: "Google Shopping",
      format: "xml",
      formatLabel: "XML (RSS 2.0)",
      endpointPath: "/api/merchello/feeds/ab12-google-us.xml",
      supportsPromotions: true,
      countryCode: "US",
      currencyCode: "USD",
      languageCode: "en",
      includeTaxInPrice: false,
      lastGeneratedUtc: "2026-12-07T10:00:00Z",
      lastGenerationError: null,
      hasProductSnapshot: true,
      hasPromotionsSnapshot: true,
    },
    {
      id: "feed-openai",
      name: "ChatGPT Shopping UK",
      slug: "cd34-openai-uk",
      isEnabled: true,
      channel: "openai",
      channelLabel: "OpenAI (ChatGPT Shopping)",
      format: "jsonl",
      formatLabel: "JSON Lines (.jsonl)",
      endpointPath: "/api/merchello/feeds/cd34-openai-uk.jsonl",
      supportsPromotions: false,
      countryCode: "GB",
      currencyCode: "GBP",
      languageCode: "en",
      includeTaxInPrice: true,
      lastGeneratedUtc: "2026-12-07T10:05:00Z",
      lastGenerationError: null,
      hasProductSnapshot: true,
      hasPromotionsSnapshot: false,
    },
    {
      id: "feed-openai-disabled",
      name: "OpenAI CSV Draft",
      slug: "ef56-openai-csv",
      isEnabled: false,
      channel: "openai",
      channelLabel: "OpenAI (ChatGPT Shopping)",
      format: "csv",
      formatLabel: "CSV (.csv)",
      endpointPath: "/api/merchello/feeds/ef56-openai-csv.csv",
      supportsPromotions: false,
      countryCode: "US",
      currencyCode: "USD",
      languageCode: "en",
      includeTaxInPrice: false,
      lastGeneratedUtc: null,
      lastGenerationError: null,
      hasProductSnapshot: false,
      hasPromotionsSnapshot: false,
    },
    {
      id: "feed-meta",
      name: "Meta US Catalog",
      slug: "gh78-meta-us",
      isEnabled: true,
      channel: "meta",
      channelLabel: "Meta (Facebook / Instagram)",
      format: "csv",
      formatLabel: "CSV (.csv)",
      endpointPath: "/api/merchello/feeds/gh78-meta-us.csv",
      supportsPromotions: false,
      countryCode: "US",
      currencyCode: "USD",
      languageCode: "en",
      includeTaxInPrice: false,
      lastGeneratedUtc: "2026-12-19T08:00:00Z",
      lastGenerationError: null,
      hasProductSnapshot: true,
      hasPromotionsSnapshot: false,
    },
    {
      id: "feed-tiktok",
      name: "TikTok UK Catalog",
      slug: "ij90-tiktok-uk",
      isEnabled: true,
      channel: "tiktok",
      channelLabel: "TikTok Catalog",
      format: "tsv",
      formatLabel: "TSV (.tsv)",
      endpointPath: "/api/merchello/feeds/ij90-tiktok-uk.tsv",
      supportsPromotions: false,
      countryCode: "GB",
      currencyCode: "GBP",
      languageCode: "en",
      includeTaxInPrice: true,
      lastGeneratedUtc: "2026-12-19T08:01:00Z",
      lastGenerationError: null,
      hasProductSnapshot: true,
      hasPromotionsSnapshot: false,
    },
    {
      id: "feed-pinterest",
      name: "Pinterest EU Catalog",
      slug: "kl12-pinterest-eu",
      isEnabled: true,
      channel: "pinterest",
      channelLabel: "Pinterest Catalog",
      format: "xml",
      formatLabel: "XML (RSS 2.0)",
      endpointPath: "/api/merchello/feeds/kl12-pinterest-eu.xml",
      supportsPromotions: false,
      countryCode: "DE",
      currencyCode: "EUR",
      languageCode: "de",
      includeTaxInPrice: true,
      lastGeneratedUtc: "2026-12-19T08:02:00Z",
      lastGenerationError: null,
      hasProductSnapshot: true,
      hasPromotionsSnapshot: false,
    },
  ];
}

describe("product feed types and list", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    storeSettingsMock.getStoreSettings.mockResolvedValue({
      defaultPaginationPageSize: 25,
    });
    apiMocks.getProductFeeds.mockResolvedValue({
      data: createSampleFeeds(),
    });
  });

  it("createDefaultProductFeedOptions matches backend C# defaults", () => {
    const defaults = createDefaultProductFeedOptions();

    expect(defaults.productIdSource).toBe("productId");
    expect(defaults.mpnSource).toBe("supplierSku");
    expect(defaults.titleFormat).toBe("rootAndVariant");
    expect(defaults.defaultCondition).toBe("new");
    expect(defaults.stripHtmlFromDescription).toBe(true);
    expect(defaults.truncateLongFields).toBe(true);
    expect(defaults.includeSalePrice).toBe(true);
    expect(defaults.includeAdditionalImages).toBe(true);
    expect(defaults.maxAdditionalImages).toBe(10);
    expect(defaults.scopeStockToTargetCountry).toBe(true);
    expect(defaults.weightUnit).toBe("kg");
    expect(defaults.dimensionUnit).toBe("cm");
    expect(defaults.google.includeProductType).toBe(true);
    expect(defaults.google.identifierExistsMode).toBe("auto");
    expect(defaults.google.promotionDestinations).toEqual(["Shopping_ads", "Free_listings"]);
    expect(defaults.openAi.isEligibleSearch).toBe(true);
    expect(defaults.openAi.isEligibleCheckout).toBe(false);
    expect(defaults.openAi.includeVariantDict).toBe(true);
    expect(defaults.openAi.includeAdsMetadata).toBe(true);
    expect(defaults.openAi.allowCustomAttributes).toBe(true);
    expect(defaults.openAi.shippingFormat).toBe("both");
  });

  it("filters feeds by status tabs, channel selector (Google Shopping, Meta, TikTok, Pinterest, OpenAI), and format search", async () => {
    const element = new MerchelloProductFeedsListElement() as unknown as {
      connectedCallback: () => void;
      disconnectedCallback: () => void;
      _setFilter: (tab: "all" | "enabled" | "disabled") => void;
      _channelFilter: "all" | "google-shopping" | "meta" | "tiktok" | "pinterest" | "openai";
      _search: string;
      _getFilteredFeeds: () => ProductFeedListItemDto[];
    };

    element.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual([
      "feed-google",
      "feed-openai",
      "feed-openai-disabled",
      "feed-meta",
      "feed-tiktok",
      "feed-pinterest",
    ]);

    element._channelFilter = "google-shopping";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-google"]);

    element._channelFilter = "meta";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-meta"]);

    element._channelFilter = "tiktok";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-tiktok"]);

    element._channelFilter = "pinterest";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-pinterest"]);

    element._channelFilter = "openai";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-openai", "feed-openai-disabled"]);

    // Orthogonal composition: OpenAI + Disabled
    element._setFilter("disabled");
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-openai-disabled"]);

    // All channels + Disabled
    element._channelFilter = "all";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-openai-disabled"]);

    element._setFilter("all");
    element._search = "jsonl";
    expect(element._getFilteredFeeds().map((f) => f.id)).toEqual(["feed-openai"]);

    element.disconnectedCallback();
  });
});
