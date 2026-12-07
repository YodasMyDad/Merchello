import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CustomerListItemDto } from "@customers/types/customer.types.js";

export interface CustomerDsarModalData {
  customer: CustomerListItemDto;
}

export interface CustomerDsarModalValue {
  downloaded?: boolean;
}

export const MERCHELLO_CUSTOMER_DSAR_MODAL = new UmbModalToken<
  CustomerDsarModalData,
  CustomerDsarModalValue
>("Merchello.Customer.Dsar.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
