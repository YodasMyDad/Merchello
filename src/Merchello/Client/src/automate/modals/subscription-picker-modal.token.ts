import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface SubscriptionPickerModalData {
  selectedId?: string;
}

export interface SubscriptionPickerModalValue {
  selectedId: string;
  selectedPlanName: string;
}

export const MERCHELLO_SUBSCRIPTION_PICKER_MODAL = new UmbModalToken<
  SubscriptionPickerModalData,
  SubscriptionPickerModalValue
>("Merchello.SubscriptionPicker.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
