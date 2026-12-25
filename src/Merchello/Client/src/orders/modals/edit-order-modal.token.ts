import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface EditOrderModalData {
  /** The invoice ID to edit */
  invoiceId: string;
  /** The order was refunded in full, so what is added to it cannot be charged */
  isRefundedInFull?: boolean;
}

export interface EditOrderModalValue {
  /** Whether the order was saved */
  isSaved: boolean;
}

export const MERCHELLO_EDIT_ORDER_MODAL = new UmbModalToken<
  EditOrderModalData,
  EditOrderModalValue
>("Merchello.EditOrder.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
