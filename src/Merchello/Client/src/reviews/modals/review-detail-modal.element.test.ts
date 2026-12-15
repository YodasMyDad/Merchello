import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
      consumeContext(): void {}
      observe(): void {}
      _submitModal(): void {
        this.modalContext?.submit();
      }
      _rejectModal(): void {
        this.modalContext?.reject();
      }
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    moderateReview: vi.fn(),
    saveReviewReply: vi.fn(),
    deleteReview: vi.fn(),
  },
}));

vi.mock("@localization/utils/localize.js", () => ({
  localizeTerm: (_host: unknown, _key: string, fallback: string) => fallback,
  getActiveBackofficeLocale: () => "en-US",
}));

import { MerchelloReviewDetailModalElement } from "@reviews/modals/review-detail-modal.element.js";
import { REVIEW_STATUS } from "@reviews/types/review.types.js";

describe("review-detail-modal (S13-02)", () => {
  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("omits unsafe javascript:/data:/protocol-relative photo URLs while rendering safe http(s) and relative URLs", async () => {
    const el = new MerchelloReviewDetailModalElement();
    el.data = {
      canWrite: false,
      review: {
        id: "rev-1",
        productRootId: "prod-1",
        productName: "Classic Tee",
        authorName: "Alex",
        authorEmail: "alex@example.com",
        rating: 5,
        title: "Great",
        body: "Love it",
        status: REVIEW_STATUS.Approved,
        statusLabel: "Approved",
        statusCssClass: "positive",
        isVerifiedBuyer: true,
        helpfulYesCount: 1,
        helpfulNoCount: 0,
        sourceProvider: "merchello",
        dateReviewedUtc: "2026-06-01T10:00:00Z",
        dateCreatedUtc: "2026-06-01T10:00:00Z",
        dateUpdatedUtc: "2026-06-01T10:00:00Z",
        isAnonymized: false,
        photos: [
          { id: "p1", url: "javascript:alert(1)", altText: "XSS" },
          { id: "p2", url: "data:text/html,<script>alert(1)</script>", altText: "DataXSS" },
          { id: "p3", url: "//evil.test/img.jpg", altText: "ProtoRel" },
          { id: "p4", url: "/api/merchello/storefront/reviews/photos/tok123", altText: "Native upload" },
          { id: "p5", url: "https://cdn.example.com/photo.jpg", altText: "External CDN" },
        ],
      },
    };
    document.body.appendChild(el);
    await el.updateComplete;

    const links = Array.from(el.shadowRoot?.querySelectorAll<HTMLAnchorElement>("a.photo-link") ?? []);
    const imgs = Array.from(el.shadowRoot?.querySelectorAll<HTMLImageElement>("a.photo-link img") ?? []);

    expect(links).toHaveLength(2);
    expect(imgs).toHaveLength(2);
    expect(links.map((a) => a.getAttribute("href"))).toEqual([
      "/api/merchello/storefront/reviews/photos/tok123",
      "https://cdn.example.com/photo.jpg",
    ]);
    expect(imgs.map((img) => img.getAttribute("src"))).toEqual([
      "/api/merchello/storefront/reviews/photos/tok123",
      "https://cdn.example.com/photo.jpg",
    ]);
  });
});
