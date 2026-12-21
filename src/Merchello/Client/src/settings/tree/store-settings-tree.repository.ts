import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type { UmbApi } from "@umbraco-cms/backoffice/extension-api";
import { UmbTreeRepositoryBase, type UmbTreeRepository } from "@umbraco-cms/backoffice/tree";
import { MerchelloStoreSettingsTreeDataSource } from "@settings/tree/store-settings-tree.data-source.js";
import {
  MERCHELLO_ROOT_ENTITY_TYPE,
  type MerchelloTreeItemModel,
  type MerchelloTreeRootModel,
} from "@tree/types/tree.types.js";

export class MerchelloStoreSettingsTreeRepository
  extends UmbTreeRepositoryBase<MerchelloTreeItemModel, MerchelloTreeRootModel>
  implements UmbTreeRepository, UmbApi
{
  constructor(host: UmbControllerHost) {
    super(host, MerchelloStoreSettingsTreeDataSource);
  }

  async requestTreeRoot() {
    const root: MerchelloTreeRootModel = {
      unique: null,
      entityType: MERCHELLO_ROOT_ENTITY_TYPE,
      name: "#merchello_storeSettings",
      icon: "icon-settings",
      hasChildren: true,
      isFolder: true,
    };

    return { data: root };
  }
}

export { MerchelloStoreSettingsTreeRepository as api };
