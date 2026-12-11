import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface ShipmentPickerModalData {
  selectedId?: string;
}

export interface ShipmentPickerModalValue {
  selectedId: string;
  selectedSummary: string;
}

export const MERCHELLO_SHIPMENT_PICKER_MODAL = new UmbModalToken<
  ShipmentPickerModalData,
  ShipmentPickerModalValue
>("Merchello.ShipmentPicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
