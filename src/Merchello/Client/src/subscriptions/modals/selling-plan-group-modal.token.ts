import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { SellingPlanGroupDto } from "@subscriptions/types/subscription.types.js";

export interface SellingPlanGroupModalData {
  group?: SellingPlanGroupDto | null;
  defaultSortOrder?: number;
  currencyCode?: string;
}

export interface SellingPlanGroupModalValue {
  saved: boolean;
  group?: SellingPlanGroupDto;
}

export const MERCHELLO_SELLING_PLAN_GROUP_MODAL = new UmbModalToken<
  SellingPlanGroupModalData,
  SellingPlanGroupModalValue
>("Merchello.Subscriptions.SellingPlanGroup.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
