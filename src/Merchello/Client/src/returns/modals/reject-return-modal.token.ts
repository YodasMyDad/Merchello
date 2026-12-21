import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface RejectReturnModalData {
  returnData: ReturnDetailDto;
}

export interface RejectReturnModalValue {
  rejected: boolean;
  returnData?: ReturnDetailDto;
}

export const MERCHELLO_REJECT_RETURN_MODAL = new UmbModalToken<
  RejectReturnModalData,
  RejectReturnModalValue
>("Merchello.RejectReturn.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
