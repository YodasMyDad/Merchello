import { afterEach, describe, expect, it, vi } from "vitest";
import "./widgets.js";
import type { MerchelloStarRatingElement } from "./star-rating.element.js";
import type { MerchelloProductReviewsElement } from "./product-reviews.element.js";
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
});
