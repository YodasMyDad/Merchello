import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbTreeRepositoryBase } from "@umbraco-cms/backoffice/tree";
import { MerchelloDeveloperTreeDataSource } from "@developer/tree/developer-tree.data-source.js";
import {
  MERCHELLO_DEVELOPER_ENTITY_TYPE,
  type MerchelloTreeItemModel,
  type MerchelloTreeRootModel,
} from "@tree/types/tree.types.js";

export class MerchelloDeveloperTreeRepository extends UmbTreeRepositoryBase<
  MerchelloTreeItemModel,
  MerchelloTreeRootModel
> {
  constructor(host: UmbControllerHost) {
    super(host, MerchelloDeveloperTreeDataSource);
  }

  async requestTreeRoot() {
    const data: MerchelloTreeRootModel = {
      unique: null,
      entityType: MERCHELLO_DEVELOPER_ENTITY_TYPE,
      name: "#merchello_developer",
      icon: "icon-code",
      hasChildren: true,
      isFolder: true,
    };

    return { data };
  }
}

export { MerchelloDeveloperTreeRepository as api };
