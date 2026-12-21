import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReviewAdminDto } from "@reviews/types/review.types.js";

export interface ReviewDetailModalData {
  review: ReviewAdminDto;
  canWrite: boolean;
}

export interface ReviewDetailModalValue {
  changed: boolean;
}

export const MERCHELLO_REVIEW_DETAIL_MODAL = new UmbModalToken<
  ReviewDetailModalData,
  ReviewDetailModalValue
>("Merchello.ReviewDetail.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
