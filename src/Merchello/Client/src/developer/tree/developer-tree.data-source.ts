import { UmbControllerBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type {
  UmbTreeAncestorsOfRequestArgs,
  UmbTreeChildrenOfRequestArgs,
  UmbTreeDataSource,
  UmbTreeRootItemsRequestArgs,
} from "@umbraco-cms/backoffice/tree";
import { DEVELOPER_TOOLS } from "@developer/types/developer-tool.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasAnyPermission,
} from "@permissions/services/permissions.store.js";
import {
  MERCHELLO_DEVELOPER_ENTITY_TYPE,
  type MerchelloTreeItemModel,
} from "@tree/types/tree.types.js";

export class MerchelloDeveloperTreeDataSource
  extends UmbControllerBase
  implements UmbTreeDataSource<MerchelloTreeItemModel>
{
  constructor(host: UmbControllerHost) {
    super(host);
  }

  async getRootItems(_args: UmbTreeRootItemsRequestArgs) {
    await getCurrentUserPermissions();

    if (!hasAnyPermission([MERCHELLO_PERMISSIONS.settingsRead])) {
      return {
        data: {
          items: [] as MerchelloTreeItemModel[],
          total: 0,
          totalBefore: 0,
          totalAfter: 0,
        },
      };
    }

    const items: MerchelloTreeItemModel[] = DEVELOPER_TOOLS.map((tool) => ({
      unique: tool.unique,
      parent: { unique: null, entityType: MERCHELLO_DEVELOPER_ENTITY_TYPE },
      entityType: tool.entityType,
      name: `#${tool.labelKey}`,
      hasChildren: false,
      isFolder: false,
      icon: tool.icon,
      ancestors: [{ unique: null, entityType: MERCHELLO_DEVELOPER_ENTITY_TYPE }],
    }));

    return {
      data: {
        items,
        total: items.length,
        totalBefore: 0,
        totalAfter: 0,
      },
    };
  }

  async getChildrenOf(_args: UmbTreeChildrenOfRequestArgs) {
    return {
      data: {
        items: [] as MerchelloTreeItemModel[],
        total: 0,
        totalBefore: 0,
        totalAfter: 0,
      },
    };
  }

  async getAncestorsOf(_args: UmbTreeAncestorsOfRequestArgs) {
    return {
      data: [] as MerchelloTreeItemModel[],
    };
  }
}
