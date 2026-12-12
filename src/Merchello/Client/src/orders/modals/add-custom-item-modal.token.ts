import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { AddCustomItemDto, TaxGroupDto } from "@orders/types/order.types.js";

export interface AddCustomItemModalData {
  /** Currency symbol for display (invoice currency) */
  currencySymbol: string;
  /** Invoice ISO 4217 currency code */
  currencyCode?: string;
  /** Store ISO 4217 currency code (for catalog/shipping display and FX conversion) */
  storeCurrencyCode?: string;
  /** Store currency symbol */
  storeCurrencySymbol?: string;
  /** Locked presentment-to-store exchange rate on multi-currency invoices (1 invoice = rate store) */
  pricingExchangeRate?: number | null;
  /** Available tax groups for selection */
  taxGroups: TaxGroupDto[];
  /** Shipping destination for filtering shipping options */
  shippingDestination?: {
    countryCode: string;
    regionCode?: string;
  } | null;
  /** Whether the parent invoice/order uses tax-inclusive (gross) catalog pricing */
  pricesIncludeTax?: boolean;
  /** Whether the parent invoice/order is currently tax-exempt */
  isTaxExempt?: boolean;
}

export interface AddCustomItemModalValue {
  /** The custom item to add, or undefined if cancelled */
  item?: AddCustomItemDto & {
    /** Warehouse ID for physical products */
    warehouseId?: string | null;
    /** Warehouse name for display */
    warehouseName?: string;
    /** Shipping option ID for physical products (null when "No Shipping" is selected) */
    shippingOptionId?: string | null;
    /** Shipping option name for display */
    shippingOptionName?: string;
  };
}

export const MERCHELLO_ADD_CUSTOM_ITEM_MODAL = new UmbModalToken<
  AddCustomItemModalData,
  AddCustomItemModalValue
>("Merchello.AddCustomItem.Modal", {
  modal: {
    type: "dialog",
    size: "medium",
  },
});

