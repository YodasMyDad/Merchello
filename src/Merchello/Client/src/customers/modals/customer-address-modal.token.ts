import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CustomerAddressDto } from "@customers/types/customer.types.js";

export interface CustomerAddressModalData {
  customerId: string;
  /** Existing address to edit; omit when adding a new address. */
  address?: CustomerAddressDto;
  /** Default recipient name when creating a new address. */
  defaultName?: string;
  /** Default phone number when creating a new address. */
  defaultPhone?: string;
}

export interface CustomerAddressModalValue {
  isSaved: boolean;
  isCreated?: boolean;
  isUpdated?: boolean;
}

export const MERCHELLO_CUSTOMER_ADDRESS_MODAL = new UmbModalToken<
  CustomerAddressModalData,
  CustomerAddressModalValue
>("Merchello.Customer.Address.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
