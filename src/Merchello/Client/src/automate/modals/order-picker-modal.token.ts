import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface OrderPickerModalData {
  selectedId?: string;
}

export interface OrderPickerModalValue {
  selectedId: string;
  selectedInvoiceNumber: string;
}

export const MERCHELLO_ORDER_PICKER_MODAL = new UmbModalToken<
  OrderPickerModalData,
  OrderPickerModalValue
>("Merchello.OrderPicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
