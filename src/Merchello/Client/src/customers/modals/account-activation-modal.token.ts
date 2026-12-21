import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { AccountActivationInviteResultDto } from "@customers/types/customer.types.js";
import type { CustomerSegmentBadgeDto } from "@customers/types/segment.types.js";

export interface AccountActivationModalData {
  mode: "bulk" | "selected";
  customerIds?: string[];
  segments?: CustomerSegmentBadgeDto[];
}

export interface AccountActivationModalValue {
  sentCount: number;
  result?: AccountActivationInviteResultDto;
}

export const MERCHELLO_ACCOUNT_ACTIVATION_MODAL = new UmbModalToken<
  AccountActivationModalData,
  AccountActivationModalValue
>("Merchello.Customer.AccountActivation.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
