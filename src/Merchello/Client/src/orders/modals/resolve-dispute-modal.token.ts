import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { PaymentDto } from "@orders/types/order.types.js";

export interface ResolveDisputeModalData {
  /** The payment whose dispute is being resolved or reversed. */
  payment: PaymentDto;
  /** When true, only allows marking an already-lost chargeback as won (appeal/reversal). */
  isReversingLostChargeback: boolean;
}

export interface ResolveDisputeModalValue {
  /** Updated payment returned by the API when resolution succeeded. */
  payment: PaymentDto;
  /** Outcome recorded ("won" or "lost"). */
  outcome: "won" | "lost";
}

export const MERCHELLO_RESOLVE_DISPUTE_MODAL = new UmbModalToken<
  ResolveDisputeModalData,
  ResolveDisputeModalValue
>("Merchello.ResolveDispute.Modal", {
  modal: {
    type: "sidebar",
    size: "small",
  },
});
