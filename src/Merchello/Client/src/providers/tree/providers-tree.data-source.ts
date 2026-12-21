import type {
  UmbTreeAncestorsOfRequestArgs,
  UmbTreeChildrenOfRequestArgs,
  UmbTreeDataSource,
  UmbTreeRootItemsRequestArgs,
} from "@umbraco-cms/backoffice/tree";
import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import { getStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasAnyPermission,
} from "@permissions/services/permissions.store.js";
import { PROVIDER_CATEGORIES } from "@providers/types/provider-category.types.js";
import {
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
} from "@tree/types/tree.types.js";

export class MerchelloProvidersTreeDataSource
  extends UmbControllerBase
  implements UmbTreeDataSource<MerchelloTreeItemModel>
{
  async getRootItems(_args: UmbTreeRootItemsRequestArgs) {
    const [settings] = await Promise.all([
      getStoreSettings(),
      getCurrentUserPermissions(),
    ]);

    const canAccessProviders = hasAnyPermission([
      MERCHELLO_PERMISSIONS.settingsRead,
      MERCHELLO_PERMISSIONS.providersManage,
    ]);
    if (!canAccessProviders) {
      return { data: { items: [], total: 0, totalBefore: 0, totalAfter: 0 } };
    }

    const items: MerchelloTreeItemModel[] = PROVIDER_CATEGORIES.filter(
      (category) => !category.requiresAdvancedMode || !settings.isSimpleMode,
    ).map((category) => ({
      entityType: category.entityType,
      unique: category.key,
      name: `#${category.labelKey}`,
      hasChildren: false,
      isFolder: false,
      icon: category.icon,
      parent: { unique: null, entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE },
      ancestors: [{ unique: null, entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE }],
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
