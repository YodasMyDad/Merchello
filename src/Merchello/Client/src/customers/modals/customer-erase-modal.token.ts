import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type {
  CustomerErasureResultDto,
  CustomerListItemDto,
} from "@customers/types/customer.types.js";

export interface CustomerEraseModalData {
  customer: CustomerListItemDto;
}

export interface CustomerEraseModalValue {
  isErased?: boolean;
  result?: CustomerErasureResultDto;
}

export const MERCHELLO_CUSTOMER_ERASE_MODAL = new UmbModalToken<
  CustomerEraseModalData,
  CustomerEraseModalValue
>("Merchello.Customer.Erase.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
