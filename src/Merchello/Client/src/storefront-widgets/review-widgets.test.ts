import { afterEach, describe, expect, it, vi } from "vitest";
import "./widgets.js";
import type { MerchelloStarRatingElement } from "./star-rating.element.js";
import {
  normalizeReviewSortResponse,
  parseReviewSortAttribute,
  type MerchelloProductReviewsElement,
} from "./product-reviews.element.js";
import type { MerchelloReviewsCarouselElement } from "./reviews-carousel.element.js";

function flushMicrotasks(): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, 15));
}

describe("Storefront review widgets", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
    delete (window as { merchelloStore?: unknown }).merchelloStore;
  });

  it("merchello-star-rating loads summary, renders score & count, and propagates store key", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/reviews/products/prod-1/summary")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              productRootId: "prod-1",
              averageRating: 4.8,
              totalReviews: 24,
              verifiedReviews: 20,
              photoReviewsCount: 6,
              ratingCounts: { 5: 20, 4: 3, 3: 1, 2: 0, 1: 0 },
              providerAlias: "merchello",
              isNativeProvider: true,
              enabled: true,
              allowsSubmissions: true,
              allowsPhotoUploads: true,
              maxPhotosPerReview: 4,
              maxPhotoSizeMb: 5,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(JSON.stringify({ culture: "en", dir: "ltr", strings: {} }), { status: 200 }),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-star-rating") as MerchelloStarRatingElement;
    el.setAttribute("product-root-id", "prod-1");
    el.setAttribute("store-key", "uk");
    document.body.appendChild(el);

    await flushMicrotasks();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/reviews/products/prod-1/summary",
      expect.objectContaining({
        headers: expect.objectContaining({ "X-Merchello-Store": "uk" }),
      }),
    );

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("4.8");
    expect(text).toContain("24 reviews");
  });

  it.each([
    ["merchello-star-rating", { "product-root-id": "prod-1" }, "/summary", { productRootId: "prod-2" }],
    ["merchello-reviews-carousel", { count: "3" }, "/store?", { count: 5 }],
  ])("%s asks for its data and its texts once, and again after a change", async (tag, attributes, dataUrl, change) => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL) => new Response("{}", { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    const requests = (part: string): string[] => fetchMock.mock.calls.map(([url]) => String(url)).filter((url) => url.includes(part));
    const el = document.createElement(tag) as MerchelloStarRatingElement | MerchelloReviewsCarouselElement;
    for (const [name, value] of Object.entries({ ...attributes, culture: "da" })) el.setAttribute(name, value);
    document.body.appendChild(el);
    await flushMicrotasks();

    expect(requests(dataUrl)).toHaveLength(1);
    expect(requests("/localization")).toHaveLength(1);

    Object.assign(el, change);
    await flushMicrotasks();
    expect(requests(dataUrl)).toHaveLength(2);
    expect(requests("/localization")).toHaveLength(1);
  });

  it("merchello-star-rating hides when empty if hide-if-empty is set and applies RTL for ar-SA", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/reviews/products/prod-empty/summary")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              productRootId: "prod-empty",
              averageRating: 0,
              totalReviews: 0,
              verifiedReviews: 0,
              photoReviewsCount: 0,
              ratingCounts: { 5: 0, 4: 0, 3: 0, 2: 0, 1: 0 },
              providerAlias: "merchello",
              isNativeProvider: true,
              enabled: true,
              allowsSubmissions: true,
              allowsPhotoUploads: true,
              maxPhotosPerReview: 4,
              maxPhotoSizeMb: 5,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: "ar-SA",
              dir: "rtl",
              strings: {
                "reviews.noReviewsYet": "لا توجد مراجعات بعد",
                "reviews.pluralReviewCount": "{0} مراجعات",
              },
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    // 1) Hidden when hide-if-empty is present
    const hiddenEl = document.createElement("merchello-star-rating") as MerchelloStarRatingElement;
    hiddenEl.setAttribute("product-root-id", "prod-empty");
    hiddenEl.setAttribute("hide-if-empty", "");
    document.body.appendChild(hiddenEl);
    await flushMicrotasks();
    await hiddenEl.updateComplete;
    expect(hiddenEl.shadowRoot?.querySelector(".badge")).toBeNull();

    // 2) Visible with Arabic RTL when hide-if-empty is not set
    const rtlEl = document.createElement("merchello-star-rating") as MerchelloStarRatingElement;
    rtlEl.setAttribute("product-root-id", "prod-empty");
    rtlEl.setAttribute("culture", "ar-SA");
    document.body.appendChild(rtlEl);
    await flushMicrotasks();
    await rtlEl.updateComplete;

    const badge = rtlEl.shadowRoot?.querySelector(".badge");
    expect(badge?.getAttribute("dir")).toBe("rtl");
    expect(badge?.getAttribute("aria-label")).toBe("لا توجد مراجعات بعد");
  });

  it("merchello-product-reviews loads reviews, votes helpful, and submits a new review", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(JSON.stringify({ culture: "en", dir: "ltr", strings: {} }), { status: 200 }),
        );
      }
      if (url.includes("/reviews/products/prod-42/summary")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              productRootId: "prod-42",
              averageRating: 5,
              totalReviews: 1,
              verifiedReviews: 1,
              photoReviewsCount: 1,
              ratingCounts: { 5: 1, 4: 0, 3: 0, 2: 0, 1: 0 },
              providerAlias: "merchello",
              isNativeProvider: true,
              enabled: true,
              allowsSubmissions: true,
              allowsPhotoUploads: true,
              maxPhotosPerReview: 4,
              maxPhotoSizeMb: 5,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/reviews/rev-1/vote") && init?.method === "POST") {
        return Promise.resolve(
          new Response(JSON.stringify({ reviewId: "rev-1", helpfulYesCount: 4, helpfulNoCount: 0, userVoteIsHelpful: true }), {
            status: 200,
          }),
        );
      }
      if (url === "/api/merchello/storefront/reviews" && init?.method === "POST") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "rev-2",
              authorName: "Alice",
              rating: 5,
              title: "Awesome gi",
              body: "Fits perfectly and feels durable.",
              isVerifiedBuyer: false,
              helpfulYesCount: 0,
              helpfulNoCount: 0,
              photos: [],
              dateReviewedUtc: "2026-06-01T10:00:00Z",
            }),
            { status: 201 },
          ),
        );
      }
      if (url.includes("/reviews/products/prod-42")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "rev-1",
                  authorName: "Lee M.",
                  reviewerLocation: "London, UK",
                  variantSummary: "A2 / Black",
                  rating: 5,
                  title: "Best gi I own",
                  body: "Great weave and stitching.",
                  isVerifiedBuyer: true,
                  helpfulYesCount: 3,
                  helpfulNoCount: 0,
                  merchantReply: "Thanks so much Lee!",
                  merchantReplyDateUtc: "2026-05-02T10:00:00Z",
                  merchantReplyAuthorName: "Store Team",
                  photos: [{ id: "p-1", url: "/media/reviews/gi.jpg", altText: "Gi photo" }],
                  dateReviewedUtc: "2026-05-01T10:00:00Z",
                },
              ],
              pageIndex: 1,
              totalPages: 1,
              totalItems: 1,
              hasPreviousPage: false,
              hasNextPage: false,
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
    el.setAttribute("product-root-id", "prod-42");
    document.body.appendChild(el);

    await flushMicrotasks();
    await el.updateComplete;

    const shadowText = el.shadowRoot?.textContent ?? "";
    expect(shadowText).toContain("Lee M.");
    expect(shadowText).toContain("Best gi I own");
    expect(shadowText).toContain("Verified Buyer");
    expect(shadowText).toContain("Thanks so much Lee!");

    // Click Helpful Yes
    const voteButtons = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>("button.vote-btn") ?? []);
    expect(voteButtons.length).toBe(2);
    voteButtons[0].click();
    await flushMicrotasks();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/reviews/rev-1/vote",
      expect.objectContaining({ method: "POST" }),
    );
    expect(el.shadowRoot?.textContent).toContain("Yes (4)");

    // Open Write a Review form and submit
    const writeBtn = el.shadowRoot?.querySelector<HTMLButtonElement>("button.btn-primary");
    expect(writeBtn).not.toBeNull();
    writeBtn!.click();
    await el.updateComplete;

    const nameInput = el.shadowRoot?.querySelector<HTMLInputElement>("#mr-name");
    const emailInput = el.shadowRoot?.querySelector<HTMLInputElement>("#mr-email");
    const bodyInput = el.shadowRoot?.querySelector<HTMLTextAreaElement>("#mr-body");
    expect(nameInput).not.toBeNull();
    nameInput!.value = "Alice";
    nameInput!.dispatchEvent(new Event("input"));
    emailInput!.value = "alice@example.com";
    emailInput!.dispatchEvent(new Event("input"));
    bodyInput!.value = "Fits perfectly and feels durable.";
    bodyInput!.dispatchEvent(new Event("input"));

    const form = el.shadowRoot?.querySelector<HTMLFormElement>("form");
    form!.dispatchEvent(new Event("submit", { cancelable: true }));
    await flushMicrotasks();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/reviews",
      expect.objectContaining({ method: "POST" }),
    );
    expect(el.shadowRoot?.textContent).toContain("Thank you! Your review has been submitted.");
  });

  it("merchello-reviews-carousel renders featured store reviews and filters unsafe product links", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(JSON.stringify({ culture: "en", dir: "ltr", strings: {} }), { status: 200 }),
        );
      }
      if (url.includes("/reviews/store")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              averageRating: 4.9,
              totalReviews: 120,
              reviews: [
                {
                  id: "f-1",
                  productRootId: "p-1",
                  productName: "Competition Gi",
                  productUrl: "/products/competition-gi",
                  authorName: "Sam",
                  rating: 5,
                  title: "Top notch",
                  body: "Super comfortable for rolling.",
                  isVerifiedBuyer: true,
                  dateReviewedUtc: "2026-06-01T00:00:00Z",
                },
                {
                  id: "f-2",
                  productRootId: "p-2",
                  productName: "Bad Link Product",
                  productUrl: "javascript:alert(1)",
                  authorName: "Pat",
                  rating: 5,
                  body: "Great product!",
                  isVerifiedBuyer: false,
                  dateReviewedUtc: "2026-06-02T00:00:00Z",
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-reviews-carousel") as MerchelloReviewsCarouselElement;
    el.setAttribute("heading", "Verified Fighters");
    el.setAttribute("count", "6");
    el.setAttribute("min-rating", "4");
    document.body.appendChild(el);

    await flushMicrotasks();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/reviews/store?count=6&minRating=4",
      expect.any(Object),
    );
    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Verified Fighters");
    expect(text).toContain("4.9");
    expect(text).toContain("120 reviews");
    expect(text).toContain("Competition Gi");
    const links = Array.from(el.shadowRoot?.querySelectorAll<HTMLAnchorElement>("a.card-product") ?? []);
    expect(links).toHaveLength(1);
    expect(links[0].getAttribute("href")).toBe("/products/competition-gi");
  });

  describe("merchello-product-reviews sort order helpers and widget behavior", () => {
    function createReviewFixtures() {
      const lowRecent = {
        id: "rev-low-recent",
        productRootId: "prod-sort",
        authorName: "Recent One-Star",
        rating: 1,
        title: "Newest but lowest",
        body: "Arrived late.",
        isVerifiedBuyer: true,
        helpfulYesCount: 0,
        helpfulNoCount: 0,
        photos: [],
        sourceProvider: "merchello",
        dateReviewedUtc: "2026-06-10T10:00:00Z",
      };
      const highOlder = {
        id: "rev-high-older",
        productRootId: "prod-sort",
        authorName: "Five-Star Fan",
        rating: 5,
        title: "Highest rated",
        body: "Best purchase all year.",
        isVerifiedBuyer: true,
        helpfulYesCount: 2,
        helpfulNoCount: 0,
        photos: [],
        sourceProvider: "merchello",
        dateReviewedUtc: "2026-06-05T10:00:00Z",
      };
      const helpfulMid = {
        id: "rev-helpful-mid",
        productRootId: "prod-sort",
        authorName: "Detailed Reviewer",
        rating: 4,
        title: "Most helpful breakdown",
        body: "Sizing runs true to chart.",
        isVerifiedBuyer: false,
        helpfulYesCount: 25,
        helpfulNoCount: 1,
        photos: [],
        sourceProvider: "merchello",
        dateReviewedUtc: "2026-06-01T10:00:00Z",
      };
      return { lowRecent, highOlder, helpfulMid };
    }

    function createSortableReviewsFetch(
      storeDefaultSort: "MostRecent" | "HighestRated" | "LowestRated" | "MostHelpful",
      options?: { numericSortByResponse?: boolean; totalPages?: number },
    ) {
      const { lowRecent, highOlder, helpfulMid } = createReviewFixtures();
      const allReviews = [lowRecent, highOlder, helpfulMid];
      const numericMap: Record<string, number> = {
        MostRecent: 0,
        HighestRated: 1,
        LowestRated: 2,
        MostHelpful: 3,
      };
      const listUrls: string[] = [];

      const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes("/localization")) {
          return Promise.resolve(
            new Response(JSON.stringify({ culture: "en", dir: "ltr", strings: {} }), { status: 200 }),
          );
        }
        if (url.includes("/reviews/products/prod-sort/summary")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                productRootId: "prod-sort",
                averageRating: 3.33,
                totalReviews: 3,
                verifiedReviews: 2,
                photoReviews: 0,
                ratingCounts: { 5: 1, 4: 1, 3: 0, 2: 0, 1: 1 },
                providerAlias: "merchello",
                enabled: true,
                allowsSubmissions: true,
                allowsPhotoUploads: false,
                maxPhotosPerReview: 4,
                maxPhotoSizeMb: 5,
                requireVerifiedToReview: false,
                allowGuestReviews: true,
              }),
              { status: 200 },
            ),
          );
        }
        if (url.includes("/reviews/products/prod-sort")) {
          listUrls.push(url);
          const parsed = new URL(url, "https://store.example");
          const requestedSort = parsed.searchParams.get("sortBy");
          const effectiveSort = requestedSort ?? storeDefaultSort;
          const pageIndex = Number(parsed.searchParams.get("page") ?? "1");
          const totalPages = options?.totalPages ?? 1;

          const sorted = [...allReviews].sort((a, b) => {
            switch (effectiveSort) {
              case "HighestRated":
                return b.rating - a.rating || b.dateReviewedUtc.localeCompare(a.dateReviewedUtc);
              case "LowestRated":
                return a.rating - b.rating || b.dateReviewedUtc.localeCompare(a.dateReviewedUtc);
              case "MostHelpful":
                return b.helpfulYesCount - a.helpfulYesCount || b.dateReviewedUtc.localeCompare(a.dateReviewedUtc);
              default:
                return b.dateReviewedUtc.localeCompare(a.dateReviewedUtc);
            }
          });

          return Promise.resolve(
            new Response(
              JSON.stringify({
                items: sorted,
                pageIndex,
                totalPages,
                totalItems: sorted.length * totalPages,
                hasPreviousPage: pageIndex > 1,
                hasNextPage: pageIndex < totalPages,
                sortBy: options?.numericSortByResponse ? numericMap[effectiveSort] : effectiveSort,
              }),
              { status: 200 },
            ),
          );
        }
        return Promise.resolve(new Response("{}", { status: 200 }));
      });

      return { fetchMock, listUrls };
    }

    it("parses sort attributes strictly by case-insensitive enum name and normalises API sortBy responses", () => {
      expect(parseReviewSortAttribute("MostRecent")).toBe("MostRecent");
      expect(parseReviewSortAttribute("highestrated")).toBe("HighestRated");
      expect(parseReviewSortAttribute("  LOWESTRATED  ")).toBe("LowestRated");
      expect(parseReviewSortAttribute("MostHelpful")).toBe("MostHelpful");
      expect(parseReviewSortAttribute("")).toBeNull();
      expect(parseReviewSortAttribute("   ")).toBeNull();
      expect(parseReviewSortAttribute("1")).toBeNull();
      expect(parseReviewSortAttribute("most-helpful")).toBeNull();
      expect(parseReviewSortAttribute("bogus")).toBeNull();
      expect(parseReviewSortAttribute(null)).toBeNull();

      expect(normalizeReviewSortResponse("HighestRated")).toBe("HighestRated");
      expect(normalizeReviewSortResponse("mosthelpful")).toBe("MostHelpful");
      expect(normalizeReviewSortResponse(0)).toBe("MostRecent");
      expect(normalizeReviewSortResponse(1)).toBe("HighestRated");
      expect(normalizeReviewSortResponse(2)).toBe("LowestRated");
      expect(normalizeReviewSortResponse(3)).toBe("MostHelpful");
      expect(normalizeReviewSortResponse("2")).toBe("LowestRated");
      expect(normalizeReviewSortResponse(99)).toBeNull();
      expect(normalizeReviewSortResponse("unknown")).toBeNull();
      expect(normalizeReviewSortResponse(undefined)).toBeNull();
    });

    it("uses store default (HighestRated) when no sort attribute is provided and syncs the dropdown", async () => {
      const { fetchMock, listUrls } = createSortableReviewsFetch("HighestRated");
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      expect(listUrls).toHaveLength(1);
      const firstParams = new URL(listUrls[0], "https://store.example").searchParams;
      expect(firstParams.has("sortBy")).toBe(false);

      const titles = Array.from(el.shadowRoot?.querySelectorAll(".review-title") ?? []).map((n) => n.textContent?.trim());
      expect(titles[0]).toBe("Highest rated");

      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select).not.toBeNull();
      expect(select!.value).toBe("HighestRated");
      expect(select!.selectedOptions[0]?.textContent?.trim()).toBe("Highest Rated");
    });

    it("syncs the dropdown even if an API response returns numeric ReviewSortOrder enum values", async () => {
      const { fetchMock } = createSortableReviewsFetch("HighestRated", { numericSortByResponse: true });
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select!.value).toBe("HighestRated");
    });

    it("applies the sort attribute (case-insensitive) over the store default", async () => {
      const { fetchMock, listUrls } = createSortableReviewsFetch("HighestRated");
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      el.setAttribute("sort", "mosthelpful");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      expect(listUrls).toHaveLength(1);
      const firstParams = new URL(listUrls[0], "https://store.example").searchParams;
      expect(firstParams.get("sortBy")).toBe("MostHelpful");

      const titles = Array.from(el.shadowRoot?.querySelectorAll(".review-title") ?? []).map((n) => n.textContent?.trim());
      expect(titles[0]).toBe("Most helpful breakdown");

      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select!.value).toBe("MostHelpful");
      expect(select!.selectedOptions[0]?.textContent?.trim()).toBe("Most Helpful");
    });

    it("ignores unrecognised sort attribute values and falls back to the store default", async () => {
      const { fetchMock, listUrls } = createSortableReviewsFetch("HighestRated");
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      el.setAttribute("sort", "not-a-valid-sort");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      expect(listUrls).toHaveLength(1);
      const firstParams = new URL(listUrls[0], "https://store.example").searchParams;
      expect(firstParams.has("sortBy")).toBe(false);

      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select!.value).toBe("HighestRated");
    });

    it("preserves MostRecent behaviour when store default is MostRecent and no sort attribute is set", async () => {
      const { fetchMock, listUrls } = createSortableReviewsFetch("MostRecent");
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      expect(listUrls).toHaveLength(1);
      expect(new URL(listUrls[0], "https://store.example").searchParams.has("sortBy")).toBe(false);

      const titles = Array.from(el.shadowRoot?.querySelectorAll(".review-title") ?? []).map((n) => n.textContent?.trim());
      expect(titles[0]).toBe("Newest but lowest");

      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select!.value).toBe("MostRecent");
    });

    it("sends shopper dropdown choice explicitly and persists it across paging and filter changes", async () => {
      const { fetchMock, listUrls } = createSortableReviewsFetch("HighestRated", { totalPages: 2 });
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      // 1. Initial load omitted sortBy and synced dropdown to store default HighestRated
      expect(new URL(listUrls[0], "https://store.example").searchParams.has("sortBy")).toBe(false);
      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select!.value).toBe("HighestRated");

      // 2. Shopper changes dropdown to LowestRated
      select!.value = "LowestRated";
      select!.dispatchEvent(new Event("change"));
      await flushMicrotasks();
      await el.updateComplete;

      let lastParams = new URL(listUrls[listUrls.length - 1], "https://store.example").searchParams;
      expect(lastParams.get("sortBy")).toBe("LowestRated");
      expect(lastParams.get("page")).toBe("1");
      expect(select!.value).toBe("LowestRated");

      // 3. Shopper navigates to page 2 -> sortBy persists
      const paginationButtons = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>(".pagination button") ?? []);
      const nextBtn = paginationButtons[paginationButtons.length - 1];
      expect(nextBtn).toBeDefined();
      nextBtn.click();
      await flushMicrotasks();
      await el.updateComplete;

      lastParams = new URL(listUrls[listUrls.length - 1], "https://store.example").searchParams;
      expect(lastParams.get("sortBy")).toBe("LowestRated");
      expect(lastParams.get("page")).toBe("2");

      // 4. Shopper toggles Verified Buyers filter -> sortBy persists and page resets to 1
      const chips = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>(".chips .chip") ?? []);
      const verifiedChip = chips.find((c) => c.textContent?.includes("Verified Buyers"));
      expect(verifiedChip).toBeDefined();
      verifiedChip!.click();
      await flushMicrotasks();
      await el.updateComplete;

      lastParams = new URL(listUrls[listUrls.length - 1], "https://store.example").searchParams;
      expect(lastParams.get("sortBy")).toBe("LowestRated");
      expect(lastParams.get("verifiedOnly")).toBe("true");
      expect(lastParams.get("page")).toBe("1");

      // 5. Shopper selects 5-star histogram filter -> sortBy persists
      const histRows = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>(".hist-row") ?? []);
      expect(histRows.length).toBe(5);
      histRows[0].click();
      await flushMicrotasks();
      await el.updateComplete;

      lastParams = new URL(listUrls[listUrls.length - 1], "https://store.example").searchParams;
      expect(lastParams.get("sortBy")).toBe("LowestRated");
      expect(lastParams.get("rating")).toBe("5");
      expect(lastParams.get("verifiedOnly")).toBe("true");
      expect(select!.value).toBe("LowestRated");
    });

    it("reloads when the sort attribute changes dynamically and falls back to store default when removed", async () => {
      const { fetchMock, listUrls } = createSortableReviewsFetch("HighestRated");
      vi.stubGlobal("fetch", fetchMock);

      const el = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      el.setAttribute("product-root-id", "prod-sort");
      document.body.appendChild(el);

      await flushMicrotasks();
      await el.updateComplete;

      const select = el.shadowRoot?.querySelector<HTMLSelectElement>("select.sort-select");
      expect(select!.value).toBe("HighestRated");

      el.setAttribute("sort", "MostHelpful");
      await flushMicrotasks();
      await el.updateComplete;

      expect(new URL(listUrls[listUrls.length - 1], "https://store.example").searchParams.get("sortBy")).toBe("MostHelpful");
      expect(select!.value).toBe("MostHelpful");

      el.removeAttribute("sort");
      await flushMicrotasks();
      await el.updateComplete;

      expect(new URL(listUrls[listUrls.length - 1], "https://store.example").searchParams.has("sortBy")).toBe(false);
      expect(select!.value).toBe("HighestRated");
    });
  });

  describe("S06-07: review widgets default credentials to same-origin", () => {
    it("sends credentials: 'same-origin' by default on star-rating, product-reviews, and reviews-carousel and honors credentials='include'", async () => {
      const seenCredentials: Array<{ url: string; credentials: RequestCredentials | undefined }> = [];
      const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        seenCredentials.push({ url, credentials: init?.credentials });
        if (url.includes("/localization")) {
          return Promise.resolve(
            new Response(JSON.stringify({ culture: "en", dir: "ltr", strings: {} }), { status: 200 }),
          );
        }
        if (url.includes("/reviews/store")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({ averageRating: 4.9, totalReviews: 5, providerAlias: "merchello", enabled: true, reviews: [] }),
              { status: 200 },
            ),
          );
        }
        if (url.includes("/summary")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                productRootId: "prod-cred",
                averageRating: 4.8,
                totalReviews: 2,
                verifiedReviews: 2,
                photoReviewsCount: 0,
                ratingCounts: { 5: 2 },
                providerAlias: "merchello",
                isNativeProvider: true,
                enabled: true,
                allowsSubmissions: true,
                allowsPhotoUploads: false,
                maxPhotosPerReview: 0,
                maxPhotoSizeMb: 5,
              }),
              { status: 200 },
            ),
          );
        }
        return Promise.resolve(
          new Response(
            JSON.stringify({ items: [], pageIndex: 1, totalPages: 1, totalItems: 0, hasPreviousPage: false, hasNextPage: false }),
            { status: 200 },
          ),
        );
      });
      vi.stubGlobal("fetch", fetchMock);

      const star = document.createElement("merchello-star-rating") as MerchelloStarRatingElement;
      star.setAttribute("product-root-id", "prod-cred");
      const reviews = document.createElement("merchello-product-reviews") as MerchelloProductReviewsElement;
      reviews.setAttribute("product-root-id", "prod-cred");
      const carousel = document.createElement("merchello-reviews-carousel") as MerchelloReviewsCarouselElement;
      document.body.append(star, reviews, carousel);

      await flushMicrotasks();
      await Promise.all([star.updateComplete, reviews.updateComplete, carousel.updateComplete]);

      expect(star.credentials).toBe("same-origin");
      expect(reviews.credentials).toBe("same-origin");
      expect(carousel.credentials).toBe("same-origin");
      expect(seenCredentials.length).toBeGreaterThan(0);
      expect(seenCredentials.every((c) => c.credentials === "same-origin")).toBe(true);

      // Explicit opt-in attribute must still be honored for cross-origin headless hosts
      seenCredentials.length = 0;
      const optIn = document.createElement("merchello-star-rating") as MerchelloStarRatingElement;
      optIn.setAttribute("product-root-id", "prod-cred-include");
      optIn.setAttribute("credentials", "include");
      document.body.appendChild(optIn);
      await flushMicrotasks();
      await optIn.updateComplete;

      expect(optIn.credentials).toBe("include");
      expect(seenCredentials.some((c) => c.url.includes("prod-cred-include") && c.credentials === "include")).toBe(true);
    });
  });
});
