import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface EmailDeliveryDetailModalData {
  deliveryId: string;
}

export interface EmailDeliveryDetailModalValue {
  retried?: boolean;
}

export const MERCHELLO_EMAIL_DELIVERY_DETAIL_MODAL = new UmbModalToken<
  EmailDeliveryDetailModalData,
  EmailDeliveryDetailModalValue
>("Merchello.Email.DeliveryDetail.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
