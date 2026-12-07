import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext, UmbWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbBooleanState, UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_PRODUCT_FEED_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { createDefaultProductFeedOptions } from "@product-feed/types/product-feed.types.js";
import type { ProductFeedDetailDto } from "@product-feed/types/product-feed.types.js";

export const MERCHELLO_PRODUCT_FEED_WORKSPACE_ALIAS = "Merchello.ProductFeed.Workspace";

export class MerchelloProductFeedWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_PRODUCT_FEED_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();
  #feedId?: string;
  #isNew = false;

  #feed = new UmbObjectState<ProductFeedDetailDto | undefined>(undefined);
  readonly feed = this.#feed.asObservable();

  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();

  #loadError = new UmbObjectState<string | null>(null);
  readonly loadError = this.#loadError.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#normalizeLegacyRoutePath();

    this.#entityContext.setEntityType(MERCHELLO_PRODUCT_FEED_ENTITY_TYPE);
    this.#entityContext.setUnique("product-feeds");
    new MerchelloTreeExpansionController(this, MERCHELLO_PRODUCT_FEED_ENTITY_TYPE, "product-feeds");

    this.routes = new UmbWorkspaceRouteManager(host);

    this.routes.setRoutes([
      {
        path: "edit/product-feed",
        redirectTo: "edit/product-feeds",
      },
      {
        path: "edit/product-feed/create",
        redirectTo: "edit/product-feeds/create",
      },
      {
        path: "edit/product-feed/:id",
        component: () =>
          import("@product-feed/components/product-feed-detail.element.js"),
        setup: (_component, info) => {
          const id = info.match.params.id;
          this.#redirectLegacyPath("/edit/product-feed/", "/edit/product-feeds/");
          this.loadFeed(id);
        },
      },
      {
        path: "edit/product-feeds/create",
        component: () =>
          import("@product-feed/components/product-feed-detail.element.js"),
        setup: () => {
          this.#isNew = true;
          this.#feedId = undefined;
          this.#loadError.setValue(null);
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
          this.#feed.setValue({
            id: "",
            name: "",
            slug: "",
            isEnabled: true,
            channel: "google-shopping",
            channelLabel: "Google Shopping",
            format: "xml",
            formatLabel: "XML (RSS 2.0)",
            supportsPromotions: true,
            endpointPath: "",
            gzipEndpointPath: null,
            promotionsEndpointPath: null,
            countryCode: "US",
            currencyCode: "USD",
            languageCode: "en",
            includeTaxInPrice: false,
            filterConfig: {
              productTypeIds: [],
              collectionIds: [],
              filterValueGroups: [],
              warehouseIds: [],
              excludeOutOfStock: false,
              excludeDigitalProducts: false,
              excludeHiddenFromSearch: false,
              onlyOnSale: false,
              minPrice: null,
              maxPrice: null,
            },
            customLabels: [],
            customFields: [],
            manualPromotions: [],
            autoDiscountConfig: {
              isEnabled: false,
              minProfitMarginPercent: 20,
              googleMerchantId: null,
            },
            options: createDefaultProductFeedOptions("google-shopping"),
            lastGeneratedUtc: null,
            lastGenerationError: null,
            hasProductSnapshot: false,
            hasPromotionsSnapshot: false,
          });
          void getStoreSettings().then((storeSettings) => {
            const current = this.#feed.getValue();
            if (!this.#isNew || !current || current.id) return;
            const countryCode = (storeSettings.defaultShippingCountry || "US").toUpperCase();
            const currencyCode = (storeSettings.currencyCode || "USD").toUpperCase();
            const isTaxExclusiveCountry = countryCode === "US" || countryCode === "CA";
            this.#feed.setValue({
              ...current,
              countryCode,
              currencyCode,
              includeTaxInPrice: !isTaxExclusiveCountry,
            });
          });
        },
      },
      {
        path: "edit/product-feeds/:id",
        component: () =>
          import("@product-feed/components/product-feed-detail.element.js"),
        setup: (_component, info) => {
          const id = info.match.params.id;
          this.loadFeed(id);
        },
      },
      {
        path: "edit/product-feeds",
        component: () =>
          import("@product-feed/components/product-feed-workspace-editor.element.js"),
        setup: () => {
          this.#feedId = undefined;
          this.#isNew = false;
          this.#feed.setValue(undefined);
          this.#loadError.setValue(null);
          this.#isLoading.setValue(false);
          this.#entityContext.setUnique("product-feeds");
          this.#unique.setValue(undefined);
        },
      },
      {
        path: "",
        redirectTo: "edit/product-feeds",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_PRODUCT_FEED_ENTITY_TYPE;
  }

  getUnique(): string {
    return this.#feedId ?? "product-feeds";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  async loadFeed(unique: string): Promise<void> {
    this.#setActiveIdentity(unique);
    this.#isNew = false;
    this.#isLoading.setValue(true);
    this.#loadError.setValue(null);

    const { data, error } = await MerchelloApi.getProductFeed(unique);
    if (error || !data) {
      this.#loadError.setValue(error?.message ?? "Feed not found.");
      this.#isLoading.setValue(false);
      return;
    }

    this.#feed.setValue(data);
    this.#isLoading.setValue(false);
  }

  async reloadFeed(): Promise<void> {
    if (this.#feedId) {
      await this.loadFeed(this.#feedId);
    }
  }

  updateFeed(feed: ProductFeedDetailDto): void {
    this.#feed.setValue(feed);
    if (feed.id) {
      this.#isNew = false;
      this.#setActiveIdentity(feed.id);
    }
  }

  clearFeed(): void {
    this.#feedId = undefined;
    this.#isNew = false;
    this.#feed.setValue(undefined);
    this.#loadError.setValue(null);
    this.#isLoading.setValue(false);
    this.#entityContext.setUnique("product-feeds");
    this.#unique.setValue(undefined);
  }

  #setActiveIdentity(id: string): void {
    this.#feedId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  #redirectLegacyPath(legacyPathFragment: string, canonicalPathFragment: string): void {
    const { pathname, search, hash } = window.location;
    if (!pathname.includes(legacyPathFragment)) {
      return;
    }

    const canonicalPath = pathname.replace(legacyPathFragment, canonicalPathFragment);
    history.replaceState(history.state, "", `${canonicalPath}${search}${hash}`);
  }

  #normalizeLegacyRoutePath(): void {
    const { pathname, search, hash } = window.location;
    let canonicalPath = pathname;

    if (canonicalPath.includes("/edit/product-feed/")) {
      canonicalPath = canonicalPath.replace("/edit/product-feed/", "/edit/product-feeds/");
    } else if (canonicalPath.endsWith("/edit/product-feed")) {
      canonicalPath = canonicalPath.replace("/edit/product-feed", "/edit/product-feeds");
    }

    if (canonicalPath !== pathname) {
      history.replaceState(history.state, "", `${canonicalPath}${search}${hash}`);
    }
  }
}

export const MERCHELLO_PRODUCT_FEED_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloProductFeedWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloProductFeedWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_PRODUCT_FEED_ENTITY_TYPE,
);

export { MerchelloProductFeedWorkspaceContext as api };
