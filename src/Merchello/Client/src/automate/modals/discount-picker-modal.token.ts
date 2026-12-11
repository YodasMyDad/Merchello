import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface DiscountPickerModalData {
  selectedId?: string;
}

export interface DiscountPickerModalValue {
  selectedId: string;
  selectedName: string;
}

export const MERCHELLO_DISCOUNT_PICKER_MODAL = new UmbModalToken<
  DiscountPickerModalData,
  DiscountPickerModalValue
>("Merchello.DiscountPicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
