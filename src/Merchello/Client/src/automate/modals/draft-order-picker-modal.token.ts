import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface DraftOrderPickerModalData {
  selectedId?: string;
}

export interface DraftOrderPickerModalValue {
  selectedId: string;
  selectedDraftNumber: string;
}

export const MERCHELLO_DRAFT_ORDER_PICKER_MODAL = new UmbModalToken<
  DraftOrderPickerModalData,
  DraftOrderPickerModalValue
>("Merchello.DraftOrderPicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
