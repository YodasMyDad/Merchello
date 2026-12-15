import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReviewProviderDto } from "@reviews/types/review.types.js";

export interface ReviewProviderConfigModalData {
  provider: ReviewProviderDto;
}

export interface ReviewProviderConfigModalValue {
  saved: boolean;
}

export const MERCHELLO_REVIEW_PROVIDER_CONFIG_MODAL = new UmbModalToken<
  ReviewProviderConfigModalData,
  ReviewProviderConfigModalValue
>("Merchello.ReviewProviderConfig.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
