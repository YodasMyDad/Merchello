import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface InvoicePickerModalData {
  selectedId?: string;
}

export interface InvoicePickerModalValue {
  selectedId: string;
  selectedInvoiceNumber: string;
}

export const MERCHELLO_INVOICE_PICKER_MODAL = new UmbModalToken<
  InvoicePickerModalData,
  InvoicePickerModalValue
>("Merchello.InvoicePicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
