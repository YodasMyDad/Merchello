import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { PaymentDto } from "@orders/types/order.types.js";

export interface ManualPaymentModalData {
  /** The invoice ID to record payment for */
  invoiceId: string;
  /** The balance due on the invoice */
  balanceDue: number;
  currencyCode: string;
  currencySymbol: string;
  storeCurrencyCode?: string;
  storeCurrencySymbol?: string;
  balanceDueInStoreCurrency?: number | null;
  /** Gets every request, so the page can follow it when the dialog is closed before the answer. */
  onRequest?: (request: Promise<ManualPaymentResponse>) => void;
}

export interface ManualPaymentResponse {
  data?: PaymentDto;
  error?: Error;
}

export interface ManualPaymentModalValue {
  /** Whether a payment was recorded */
  recorded: boolean;
}

export const MERCHELLO_MANUAL_PAYMENT_MODAL = new UmbModalToken<
  ManualPaymentModalData,
  ManualPaymentModalValue
>("Merchello.ManualPayment.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
