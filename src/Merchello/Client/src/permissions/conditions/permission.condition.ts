import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type {
  UmbConditionConfigBase,
  UmbConditionControllerArguments,
  UmbExtensionCondition,
} from "@umbraco-cms/backoffice/extension-api";
import { UmbConditionBase } from "@umbraco-cms/backoffice/extension-registry";
import { isApiAuthReady } from "@api/merchello-api.js";
import {
  getCurrentUserPermissions,
  hasAllPermissions,
  hasAnyPermission,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";

export interface MerchelloPermissionConditionConfig
  extends UmbConditionConfigBase<"Merchello.Condition.Permission"> {
  match?: string;
  matchAny?: string[];
  matchAll?: string[];
}

/**
 * Native Umbraco extension condition that permits extensions only when the current
 * backoffice user holds the configured Merchello permission verb(s).
 */
export class MerchelloPermissionCondition
  extends UmbConditionBase<MerchelloPermissionConditionConfig>
  implements UmbExtensionCondition
{
  #unsubscribe?: () => void;

  constructor(
    host: UmbControllerHost,
    args: UmbConditionControllerArguments<MerchelloPermissionConditionConfig>,
  ) {
    super(host, args);

    this._evaluate();
    this.#unsubscribe = subscribePermissions(() => {
      this._evaluate();
    });

    if (isApiAuthReady()) {
      void getCurrentUserPermissions().then(() => {
        this._evaluate();
      });
    }
  }

  private _evaluate(): void {
    const { match, matchAny, matchAll } = this.config;

    if (match) {
      this.permitted = hasPermission(match);
      return;
    }

    if (matchAll && matchAll.length > 0) {
      this.permitted = hasAllPermissions(matchAll);
      return;
    }

    if (matchAny && matchAny.length > 0) {
      this.permitted = hasAnyPermission(matchAny);
      return;
    }

    this.permitted = false;
  }

  override destroy(): void {
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
    super.destroy();
  }
}

export { MerchelloPermissionCondition as api };
export default MerchelloPermissionCondition;

declare global {
  interface UmbExtensionConditionConfigMap {
    MERCHELLO_PERMISSION_CONDITION: MerchelloPermissionConditionConfig;
  }
}
