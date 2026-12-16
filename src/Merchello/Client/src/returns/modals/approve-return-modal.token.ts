import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface ApproveReturnModalData {
  returnData: ReturnDetailDto;
}

export interface ApproveReturnModalValue {
  approved: boolean;
  returnData?: ReturnDetailDto;
}

export const MERCHELLO_APPROVE_RETURN_MODAL = new UmbModalToken<
  ApproveReturnModalData,
  ApproveReturnModalValue
>("Merchello.ApproveReturn.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
