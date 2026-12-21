import type {
  UmbTreeAncestorsOfRequestArgs,
  UmbTreeChildrenOfRequestArgs,
  UmbTreeDataSource,
  UmbTreeRootItemsRequestArgs,
} from "@umbraco-cms/backoffice/tree";
import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasPermission,
} from "@permissions/services/permissions.store.js";
import { SETTINGS_AREAS } from "@settings/types/settings-area.types.js";
import {
  MERCHELLO_ROOT_ENTITY_TYPE,
  type MerchelloTreeItemModel,
} from "@tree/types/tree.types.js";

export class MerchelloStoreSettingsTreeDataSource
  extends UmbControllerBase
  implements UmbTreeDataSource<MerchelloTreeItemModel>
{
  async getRootItems(_args: UmbTreeRootItemsRequestArgs) {
    await getCurrentUserPermissions();
    if (!hasPermission(MERCHELLO_PERMISSIONS.settingsRead)) {
      return { data: { items: [], total: 0, totalBefore: 0, totalAfter: 0 } };
    }

    const items: MerchelloTreeItemModel[] = SETTINGS_AREAS.map((area) => ({
      entityType: area.entityType,
      unique: area.key,
      name: `#${area.labelKey}`,
      hasChildren: false,
      isFolder: false,
      icon: area.icon,
      parent: { unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE },
      ancestors: [{ unique: null, entityType: MERCHELLO_ROOT_ENTITY_TYPE }],
    }));

    return { data: { items, total: items.length, totalBefore: 0, totalAfter: 0 } };
  }

  async getChildrenOf(_args: UmbTreeChildrenOfRequestArgs) {
    return { data: { items: [], total: 0, totalBefore: 0, totalAfter: 0 } };
  }

  async getAncestorsOf(_args: UmbTreeAncestorsOfRequestArgs) {
    return { data: [] };
  }
}
