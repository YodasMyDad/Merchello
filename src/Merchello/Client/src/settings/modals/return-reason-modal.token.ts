import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnReasonDto } from "@returns/types/return.types.js";

export interface ReturnReasonModalData {
  reason?: ReturnReasonDto;
  nextSortOrder: number;
}

export interface ReturnReasonModalValue {
  isSaved: boolean;
}

export const MERCHELLO_RETURN_REASON_MODAL = new UmbModalToken<
  ReturnReasonModalData,
  ReturnReasonModalValue
>("Merchello.ReturnReason.Modal", {
  modal: {
    type: "sidebar",
    size: "small",
  },
});
