import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface FulfillmentModalData {
  invoiceId: string;
  hasOutstandingBalance?: boolean;
  /** The customer has all their money back */
  isRefundedInFull?: boolean;
  paymentStatusDisplay?: string;
  balanceDue?: number;
  currencyCode?: string;
  currencySymbol?: string;
}

export interface FulfillmentModalValue {
  shipmentsCreated: number;
  hasChanges?: boolean;
}

export const MERCHELLO_FULFILLMENT_MODAL = new UmbModalToken<
  FulfillmentModalData,
  FulfillmentModalValue
>("Merchello.Fulfillment.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
