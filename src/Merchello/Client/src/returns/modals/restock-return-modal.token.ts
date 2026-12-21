import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface RestockReturnModalData {
  returnData: ReturnDetailDto;
}

export interface RestockReturnModalValue {
  restocked: boolean;
  returnData?: ReturnDetailDto;
}

export const MERCHELLO_RESTOCK_RETURN_MODAL = new UmbModalToken<
  RestockReturnModalData,
  RestockReturnModalValue
>("Merchello.RestockReturn.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
