import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type {
  CustomerListItemDto,
  CustomerMergeResultDto,
} from "@customers/types/customer.types.js";

export interface CustomerMergeModalData {
  /** Optional pre-selected source customer (to be absorbed and deleted). */
  sourceCustomer?: CustomerListItemDto;
  /** Optional pre-selected target customer (surviving canonical record). */
  targetCustomer?: CustomerListItemDto;
}

export interface CustomerMergeModalValue {
  isMerged?: boolean;
  result?: CustomerMergeResultDto;
}

export const MERCHELLO_CUSTOMER_MERGE_MODAL = new UmbModalToken<
  CustomerMergeModalData,
  CustomerMergeModalValue
>("Merchello.Customer.Merge.Modal", {
  modal: {
    type: "sidebar",
    size: "large",
  },
});
