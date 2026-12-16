import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface CreateReturnModalData {
  invoiceId?: string;
  invoiceNumber?: string;
}

export interface CreateReturnModalValue {
  created: boolean;
  returnData?: ReturnDetailDto;
}

export const MERCHELLO_CREATE_RETURN_MODAL = new UmbModalToken<
  CreateReturnModalData,
  CreateReturnModalValue
>("Merchello.CreateReturn.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
