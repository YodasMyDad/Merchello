import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface CustomerDeletedModalData {
  warnings: string[];
}

export const MERCHELLO_CUSTOMER_DELETED_MODAL = new UmbModalToken<CustomerDeletedModalData, undefined>(
  "Merchello.Customer.Deleted.Modal",
  {
    modal: {
      type: "sidebar",
      size: "medium",
    },
  },
);
