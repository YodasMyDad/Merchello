import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

export interface ProcessReturnRefundModalData {
  returnData: ReturnDetailDto;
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
