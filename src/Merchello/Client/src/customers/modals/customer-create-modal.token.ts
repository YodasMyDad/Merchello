import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CustomerListItemDto } from "@customers/types/customer.types.js";

export interface CustomerCreateModalData {
  /** Optional pre-filled email address. */
  email?: string;
}

export interface CustomerCreateModalValue {
  /** The newly created customer. */
  customer?: CustomerListItemDto;
  /** True if a new customer was created. */
  isCreated?: boolean;
}

export const MERCHELLO_CUSTOMER_CREATE_MODAL = new UmbModalToken<
  CustomerCreateModalData,
  CustomerCreateModalValue
>("Merchello.Customer.Create.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
