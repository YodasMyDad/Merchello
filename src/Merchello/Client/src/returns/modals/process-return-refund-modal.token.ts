import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface ProcessReturnRefundModalData {
  returnData: ReturnDetailDto;
  /** Gets the request, so the page can follow it when the dialog is closed before the answer. */
  onRequest?: (request: Promise<ProcessReturnRefundResponse>) => void;
}

export interface ProcessReturnRefundResponse {
  returnData?: ReturnDetailDto;
  /** Why the refund failed. Missing when it was made. */
  errorMessage?: string;
}

export interface ProcessReturnRefundModalValue {
  processed: boolean;
  returnData?: ReturnDetailDto;
}

export const MERCHELLO_PROCESS_RETURN_REFUND_MODAL = new UmbModalToken<
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue
>("Merchello.ProcessReturnRefund.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
