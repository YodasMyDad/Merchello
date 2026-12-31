import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { ShippingCostDto } from "@shipping/types/shipping.types.js";

export interface ShippingCostModalData {
  /** Existing cost if editing, undefined if creating new / bulk updating */
  cost?: ShippingCostDto;
  /** The shipping option ID to add/update costs on */
  optionId?: string;
  /** The warehouse ID to filter available destinations */
  warehouseId?: string;
  /** Existing costs on the option (for displaying current rates and enabling bulk updates) */
  existingCosts?: ShippingCostDto[];
  /** When true, pre-selects updateExisting for bulk-updating existing destination rates */
  bulkMode?: boolean;
}

export interface ShippingCostModalValue {
  /** Whether one or more costs were saved/updated */
  isSaved: boolean;
}

export const MERCHELLO_SHIPPING_COST_MODAL = new UmbModalToken<
  ShippingCostModalData,
  ShippingCostModalValue
>("Merchello.ShippingCost.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
