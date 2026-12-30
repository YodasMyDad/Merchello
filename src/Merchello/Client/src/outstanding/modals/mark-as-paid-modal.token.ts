import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { OrderListItemDto } from "@orders/types/order.types.js";

export interface MarkAsPaidModalData {
  /** The invoices to mark as paid */
  invoices: OrderListItemDto[];
  /** Currency code for formatting the combined total */
  currencyCode: string;
  /** Store reporting currency code */
  storeCurrencyCode?: string;
  /** Pre-calculated total balance due across all invoices */
  totalBalanceDue: number;
  /** True when the combined total is an approximate store-currency equivalent */
  isApproximate?: boolean;
  /** True when mixed-currency invoices lack store-currency conversion amounts */
  hasUnconvertedMultiCurrency?: boolean;
  /** Gets every request, so the page can follow it when the dialog is closed before the answer. */
  onRequest?: (request: Promise<MarkAsPaidResponse>) => void;
}

export interface MarkAsPaidResponse {
  value?: MarkAsPaidModalValue;
  /** Why none of the invoices was marked as paid */
  errorMessage?: string;
}

export interface MarkAsPaidModalValue {
  /** Number of invoices successfully marked as paid */
  successCount: number;
  /** Whether changes were made */
  changed: boolean;
  /** Non-fatal warning messages for any skipped invoices */
  warnings?: string[];
}

export const MERCHELLO_MARK_AS_PAID_MODAL = new UmbModalToken<
  MarkAsPaidModalData,
  MarkAsPaidModalValue
>("Merchello.MarkAsPaid.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
