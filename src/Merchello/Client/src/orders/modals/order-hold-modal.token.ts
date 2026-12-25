import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { FulfillmentOrderDto, OrderHoldResultDto } from "@orders/types/order.types.js";

export interface OrderHoldModalData {
  /** Whether staff put the order on hold or let it go on. */
  action: "place" | "release";
  /** The order as staff see it on the page. */
  order: FulfillmentOrderDto;
  /** Gets every request, so the page can follow it when the dialog is closed before the answer. */
  onRequest?: (request: Promise<OrderHoldResponse>) => void;
}

export interface OrderHoldResponse {
  data?: OrderHoldResultDto;
  error?: Error;
  /** 409 when the order had changed. */
  statusCode?: number;
}

export interface OrderHoldModalValue {
  /** The new status label. Missing when the order had changed, so the page only needs a reload. */
  statusLabel?: string;
}

export const MERCHELLO_ORDER_HOLD_MODAL = new UmbModalToken<OrderHoldModalData, OrderHoldModalValue>(
  "Merchello.OrderHold.Modal",
  {
    modal: {
      type: "sidebar",
      size: "small",
    },
  },
);
