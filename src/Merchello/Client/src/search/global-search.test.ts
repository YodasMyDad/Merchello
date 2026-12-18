import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

import { MerchelloApi } from "@api/merchello-api.js";
import { localizeStatusLabel } from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  ALL_MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES,
  MERCHELLO_GLOBAL_SEARCH_ALIAS,
  MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES,
  MERCHELLO_SEARCH_PROVIDER_ALIAS,
  MERCHELLO_SEARCH_RESULT_ITEM_ALIAS,
} from "@search/constants.js";
import { manifests } from "@search/manifest.js";
import { MerchelloSearchProvider } from "@search/merchello.search-provider.js";
import {
  mapBackofficeGlobalSearchItem,
  resolveGlobalSearchItemHref,
} from "@search/utils/global-search-routing.js";
import "@search/merchello-search-result-item.element.js";
import type { MerchelloSearchResultItemElement } from "@search/merchello-search-result-item.element.js";
import type { BackofficeGlobalSearchResultDto } from "@search/types/global-search.types.js";

describe("Backoffice Global Search", () => {
  describe("manifests", () => {
    it("registers searchProvider, globalSearch, and searchResultItem manifests", () => {
      const provider = manifests.find((m) => m.alias === MERCHELLO_SEARCH_PROVIDER_ALIAS);
      const globalSearch = manifests.find((m) => m.alias === MERCHELLO_GLOBAL_SEARCH_ALIAS) as
        | (UmbExtensionManifest & {
            meta?: { label?: string; searchProviderAlias?: string; sectionAlias?: string };
            conditions?: Array<{ alias: string; match?: string; matchAny?: Array<string> }>;
          })
        | undefined;
      const resultItem = manifests.find((m) => m.alias === MERCHELLO_SEARCH_RESULT_ITEM_ALIAS) as
        | (UmbExtensionManifest & { forEntityTypes?: Array<string> })
        | undefined;

      expect(provider?.type).toBe("searchProvider");
      expect(globalSearch?.type).toBe("globalSearch");
      expect(globalSearch?.meta?.label).toBe("Merchello");
      expect(globalSearch?.meta?.searchProviderAlias).toBe(MERCHELLO_SEARCH_PROVIDER_ALIAS);
      expect(globalSearch?.meta?.sectionAlias).toBe("Merchello.Section");

      const sectionCondition = globalSearch?.conditions?.find(
        (c) => c.alias === "Umb.Condition.SectionUserPermission",
      );
      expect(sectionCondition?.match).toBe("Merchello.Section");

      const permCondition = globalSearch?.conditions?.find(
        (c) => c.alias === "Merchello.Condition.Permission",
      );
      expect(permCondition?.matchAny).toEqual([
        MERCHELLO_PERMISSIONS.catalogRead,
        MERCHELLO_PERMISSIONS.ordersRead,
        MERCHELLO_PERMISSIONS.customersRead,
        MERCHELLO_PERMISSIONS.discountsRead,
      ]);

      expect(resultItem?.type).toBe("searchResultItem");
      expect(resultItem?.forEntityTypes).toEqual(ALL_MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES);
    });
  });

  describe("routing and mapping", () => {
    it("resolves relative SPA hrefs for every supported entity type", () => {
      expect(
        resolveGlobalSearchItemHref(MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product, "prod-1"),
      ).toBe("section/merchello/workspace/merchello-products/edit/products/prod-1");
      expect(
        resolveGlobalSearchItemHref(MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.order, "ord-1"),
      ).toBe("section/merchello/workspace/merchello-orders/edit/orders/ord-1");
      expect(
        resolveGlobalSearchItemHref(MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.customer, "cust-1"),
      ).toBe("section/merchello/workspace/merchello-customers/edit/customers/customer/cust-1");
      expect(
        resolveGlobalSearchItemHref(MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.discount, "disc-1"),
      ).toBe("section/merchello/workspace/merchello-discounts/edit/discounts/disc-1");
      expect(
        resolveGlobalSearchItemHref(MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.draftOrder, "draft-1"),
      ).toBe("section/merchello/workspace/merchello-draft-orders/edit/draft-orders?draftId=draft-1");
      expect(resolveGlobalSearchItemHref("unknown", "x")).toBe(
        "section/merchello/dashboard/overview",
      );
    });

    it("maps DTO fields cleanly into UmbSearchResultItemModel", () => {
      const mapped = mapBackofficeGlobalSearchItem({
        id: "11111111-1111-1111-1111-111111111111",
        entityType: MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product,
        name: "Merino Trail Hoodie",
        subtitle: "SKU: HOO-001 · Trailcraft",
        icon: "icon-box",
        statusLabel: "Active",
        statusCssClass: "positive",
        score: 950,
      });

      expect(mapped.unique).toBe("11111111-1111-1111-1111-111111111111");
      expect(mapped.href).toBe(
        "section/merchello/workspace/merchello-products/edit/products/11111111-1111-1111-1111-111111111111",
      );
      expect(mapped.subtitle).toBe("SKU: HOO-001 · Trailcraft");
      expect(mapped.statusLabel).toBe("Active");
      expect(mapped.statusCssClass).toBe("positive");
    });
  });

  describe("MerchelloSearchProvider", () => {
    const fakeHost = {
      addUmbController: vi.fn(),
      removeUmbController: vi.fn(),
      getHostElement: vi.fn(),
      hasUmbController: vi.fn(),
      getUmbControllers: vi.fn(() => []),
      consumeContext: vi.fn(),
      provideContext: vi.fn(),
    } as never;

    afterEach(() => {
      vi.restoreAllMocks();
    });

    it("returns empty results without calling the API for whitespace queries", async () => {
      const spy = vi.spyOn(MerchelloApi, "searchBackofficeGlobal");
      const provider = new MerchelloSearchProvider(fakeHost);

      const response = await provider.search({ query: "   " });

      expect(spy).not.toHaveBeenCalled();
      expect(response.data).toEqual({ total: 0, items: [] });
    });

    it("delegates to MerchelloApi.searchBackofficeGlobal and maps results", async () => {
      const payload: BackofficeGlobalSearchResultDto = {
        total: 2,
        items: [
          {
            id: "inv-1",
            entityType: MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.order,
            name: "INV-1001",
            subtitle: "Jane Doe · £129.00",
            icon: "icon-receipt-dollar",
            statusLabel: "Paid",
            statusCssClass: "paid",
            score: 960,
          },
          {
            id: "draft-1",
            entityType: MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.draftOrder,
            name: "DRF-0004",
            subtitle: "jane@example.com · £89.00",
            icon: "icon-notepad",
            statusLabel: "Open",
            statusCssClass: "info",
            score: 810,
          },
        ],
      };

      const spy = vi
        .spyOn(MerchelloApi, "searchBackofficeGlobal")
        .mockResolvedValue({ data: payload });

      const provider = new MerchelloSearchProvider(fakeHost);
      const response = await provider.search({
        query: "INV-1001",
        paging: { skip: 5, take: 10 },
      });

      expect(spy).toHaveBeenCalledWith(
        { query: "INV-1001", skip: 5, take: 10 },
        { signal: expect.any(AbortSignal) },
      );
      expect(response.data?.total).toBe(2);
      expect(response.data?.items).toHaveLength(2);
      expect(response.data?.items[0].href).toBe(
        "section/merchello/workspace/merchello-orders/edit/orders/inv-1",
      );
      expect(response.data?.items[1].href).toBe(
        "section/merchello/workspace/merchello-draft-orders/edit/draft-orders?draftId=draft-1",
      );
    });

    it("aborts superseded in-flight searches and ignores aborted responses without toast", async () => {
      const capturedSignals: AbortSignal[] = [];
      let resolveFirst!: (val: { aborted?: boolean }) => void;

      vi.spyOn(MerchelloApi, "searchBackofficeGlobal").mockImplementation((params, options) => {
        if (options?.signal) {
          capturedSignals.push(options.signal);
        }
        if (params.query === "first") {
          return new Promise((resolve) => {
            resolveFirst = resolve;
          });
        }
        return Promise.resolve({
          data: {
            total: 1,
            items: [
              {
                id: "prod-2",
                entityType: MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product,
                name: "Second Result",
                icon: "icon-box",
                score: 900,
              },
            ],
          },
        });
      });

      const peek = vi.fn();
      const hostWithNotify = {
        addUmbController: vi.fn(),
        removeUmbController: vi.fn(),
        getHostElement: vi.fn(),
        consumeContext: vi.fn((_token: unknown, cb: (ctx: { peek: typeof peek }) => void) => cb({ peek })),
      } as never;

      const provider = new MerchelloSearchProvider(hostWithNotify);
      const firstPromise = provider.search({ query: "first" });
      const secondPromise = provider.search({ query: "second" });

      expect(capturedSignals[0]?.aborted).toBe(true);
      expect(capturedSignals[1]?.aborted).toBe(false);

      resolveFirst({ aborted: true });
      const [firstRes, secondRes] = await Promise.all([firstPromise, secondPromise]);

      expect(firstRes.data).toEqual({ total: 0, items: [] });
      expect(firstRes.error).toBeUndefined();
      expect(secondRes.data?.items[0]?.unique).toBe("prod-2");
      expect(peek).not.toHaveBeenCalled();

      provider.destroy();
      expect(capturedSignals[1]?.aborted).toBe(true);
    });

    it("shows a danger toast via notification context on non-abort API errors", async () => {
      vi.spyOn(MerchelloApi, "searchBackofficeGlobal").mockResolvedValue({
        error: new Error("Service unavailable"),
      });

      const peek = vi.fn();
      vi.spyOn(
        MerchelloSearchProvider.prototype,
        "consumeContext",
      ).mockImplementation(((_token: unknown, callback?: (ctx: unknown) => void) => {
        callback?.({ peek });
        return undefined as never;
      }) as typeof MerchelloSearchProvider.prototype.consumeContext);

      const provider = new MerchelloSearchProvider(fakeHost);
      const response = await provider.search({ query: "hoodie" });

      expect(response.error).toBeInstanceOf(Error);
      expect(peek).toHaveBeenCalledWith("danger", {
        data: {
          headline: "Search failed",
          message: "Service unavailable",
        },
      });
    });

    it("does not overwrite unrecognized or custom status labels with generic CSS badge classes", () => {
      expect(localizeStatusLabel(undefined, "Custom QA Hold", "warning")).toBe("Custom QA Hold");
      expect(localizeStatusLabel(undefined, "Flagged", "warning")).toBe("Flagged");
      expect(localizeStatusLabel(undefined, "Link Sent", "info")).toBe("Link Sent");
      expect(localizeStatusLabel(undefined, "Open", "info")).toBe("Open");
    });
  });

  describe("merchello-search-result-item element", () => {
    let element: MerchelloSearchResultItemElement;

    beforeEach(() => {
      element = document.createElement("merchello-search-result-item") as MerchelloSearchResultItemElement;
      document.body.appendChild(element);
    });

    afterEach(() => {
      element.remove();
    });

    it("renders icon, title, subtitle, status badge, and entity-type tag", async () => {
      element.item = {
        unique: "disc-1",
        entityType: MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.discount,
        name: "Spring Launch",
        subtitle: "Code: SPRING20",
        href: "section/merchello/workspace/merchello-discounts/edit/discounts/disc-1",
        icon: "icon-tag",
        statusLabel: "Active",
        statusCssClass: "positive",
      };
      await element.updateComplete;

      const root = element.shadowRoot!;
      expect(root.querySelector(".item-name")?.textContent?.trim()).toBe("Spring Launch");
      expect(root.querySelector(".item-subtitle")?.textContent?.trim()).toBe("Code: SPRING20");
      expect(root.querySelector(".badge.positive")?.textContent?.trim()).toBe("Active");
      expect(root.querySelector(".entity-tag")?.textContent?.trim()).toBe("Discount");
    });

    it("renders nothing when item is undefined", async () => {
      element.item = undefined;
      await element.updateComplete;

      expect(element.shadowRoot?.querySelector(".item-name")).toBeNull();
    });
  });
});
