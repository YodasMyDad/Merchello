import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { BulkEditProductsResultDto } from "@products/types/product.types.js";

export interface BulkEditProductsModalData {
  productRootIds: string[];
}

export interface BulkEditProductsModalValue {
  isSaved: boolean;
  result?: BulkEditProductsResultDto;
}

export const MERCHELLO_BULK_EDIT_PRODUCTS_MODAL = new UmbModalToken<
  BulkEditProductsModalData,
  BulkEditProductsModalValue
>("Merchello.BulkEditProducts.Modal", {
  modal: {
    type: "sidebar",
    size: "medium",
  },
});
