import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface ReceiveReturnModalData {
  returnData: ReturnDetailDto;
}

export interface ReceiveReturnModalValue {
  received: boolean;
  returnData?: ReturnDetailDto;
}

export const MERCHELLO_RECEIVE_RETURN_MODAL = new UmbModalToken<
  ReceiveReturnModalData,
  ReceiveReturnModalValue
>("Merchello.ReceiveReturn.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
