import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbTreeRepositoryBase } from "@umbraco-cms/backoffice/tree";
import { MerchelloOrdersTreeDataSource } from "@orders/tree/orders-tree.data-source.js";
import {
  MERCHELLO_ORDERS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
  type MerchelloTreeRootModel,
} from "@tree/types/tree.types.js";

export class MerchelloOrdersTreeRepository extends UmbTreeRepositoryBase<
  MerchelloTreeItemModel,
  MerchelloTreeRootModel
> {
  constructor(host: UmbControllerHost) {
    super(host, MerchelloOrdersTreeDataSource);
  }

  async requestTreeRoot() {
    const data: MerchelloTreeRootModel = {
      unique: null,
      entityType: MERCHELLO_ORDERS_ENTITY_TYPE,
      name: "#merchello_orders",
      icon: "icon-receipt-dollar",
      hasChildren: true,
      isFolder: true,
    };

    return { data };
  }
}

export { MerchelloOrdersTreeRepository as api };
