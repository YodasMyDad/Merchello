import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CustomerListItemDto } from "@customers/types/customer.types.js";

export interface CustomerEditModalData {
  /** The customer to edit; omit to create a new customer manually. */
  customer?: CustomerListItemDto;
}

export interface CustomerEditModalValue {
  /** The created or updated customer */
  customer?: CustomerListItemDto;
  /** True if a new customer was created */
  isCreated?: boolean;
  /** True if the customer was updated */
  isUpdated?: boolean;
  /** True if the customer was permanently deleted */
  isDeleted?: boolean;
  /** True if the customer's PII was anonymized via GDPR erasure */
  isErased?: boolean;
  /** True if the customer was merged into another customer */
  isMerged?: boolean;
}

export const MERCHELLO_CUSTOMER_EDIT_MODAL = new UmbModalToken<
  CustomerEditModalData,
  CustomerEditModalValue
>("Merchello.Customer.Edit.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
