import { UmbModalToken } from "@umbraco-cms/backoffice/modal";

export interface CloneProductModalData {
  productRootId: string;
  productName: string;
  isDigitalProduct?: boolean;
}

export interface CloneProductModalValue {
  isCloned: boolean;
  clonedProductId?: string;
  clonedProductName?: string;
}

export const MERCHELLO_CLONE_PRODUCT_MODAL = new UmbModalToken<
  CloneProductModalData,
  CloneProductModalValue
>("Merchello.CloneProduct.Modal", {
  modal: {
    type: "sidebar",
    size: "small",
  },
});
