import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface PaymentPickerModalData {
  selectedId?: string;
}

export interface PaymentPickerModalValue {
  selectedId: string;
  selectedSummary: string;
}

export const MERCHELLO_PAYMENT_PICKER_MODAL = new UmbModalToken<
  PaymentPickerModalData,
  PaymentPickerModalValue
>("Merchello.PaymentPicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
