import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbTreeRepositoryBase } from "@umbraco-cms/backoffice/tree";
import { MerchelloAnalyticsTreeDataSource } from "@analytics/tree/analytics-tree.data-source.js";
import {
  MERCHELLO_ANALYTICS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
  type MerchelloTreeRootModel,
} from "@tree/types/tree.types.js";

export class MerchelloAnalyticsTreeRepository extends UmbTreeRepositoryBase<
  MerchelloTreeItemModel,
  MerchelloTreeRootModel
> {
  constructor(host: UmbControllerHost) {
    super(host, MerchelloAnalyticsTreeDataSource);
  }

  async requestTreeRoot() {
    const data: MerchelloTreeRootModel = {
      unique: null,
      entityType: MERCHELLO_ANALYTICS_ENTITY_TYPE,
      name: "#merchello_analytics",
      icon: "icon-chart-curve",
      hasChildren: true,
      isFolder: true,
    };

    return { data };
  }
}

export { MerchelloAnalyticsTreeRepository as api };
