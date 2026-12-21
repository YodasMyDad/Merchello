import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbTreeRepositoryBase } from "@umbraco-cms/backoffice/tree";
import { MerchelloProductsTreeDataSource } from "@products/tree/products-tree.data-source.js";
import {
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
  type MerchelloTreeRootModel,
} from "@tree/types/tree.types.js";

export class MerchelloProductsTreeRepository extends UmbTreeRepositoryBase<
  MerchelloTreeItemModel,
  MerchelloTreeRootModel
> {
  constructor(host: UmbControllerHost) {
    super(host, MerchelloProductsTreeDataSource);
  }

  async requestTreeRoot() {
    const data: MerchelloTreeRootModel = {
      unique: null,
      entityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
      name: "#merchello_products",
      icon: "icon-box",
      hasChildren: true,
      isFolder: true,
    };

    return { data };
  }
}

export { MerchelloProductsTreeRepository as api };
