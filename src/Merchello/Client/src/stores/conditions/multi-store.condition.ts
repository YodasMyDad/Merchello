import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type {
  UmbConditionConfigBase,
  UmbConditionControllerArguments,
  UmbExtensionCondition,
} from "@umbraco-cms/backoffice/extension-api";
import { UmbConditionBase } from "@umbraco-cms/backoffice/extension-registry";
import { isApiAuthReady } from "@api/merchello-api.js";
import {
  getAccessibleStores,
  isMultiStoreActive,
  subscribeActiveStore,
} from "@stores/services/active-store.store.js";

export interface MerchelloMultiStoreConditionConfig
  extends UmbConditionConfigBase<"Merchello.Condition.MultiStore"> {}

/**
 * Native Umbraco extension condition that permits extensions (such as the pinned
 * sidebar Store Switcher) ONLY when 2 or more active Merchello stores exist.
 * Single-store installations remain 100% unchanged and clutter-free.
 */
export class MerchelloMultiStoreCondition
  extends UmbConditionBase<MerchelloMultiStoreConditionConfig>
  implements UmbExtensionCondition
{
  #unsubscribe?: () => void;

  constructor(
    host: UmbControllerHost,
    args: UmbConditionControllerArguments<MerchelloMultiStoreConditionConfig>,
  ) {
    super(host, args);

    this.permitted = isMultiStoreActive();
    this.#unsubscribe = subscribeActiveStore((state) => {
      this.permitted = state.isMultiStore;
    });

    if (isApiAuthReady()) {
      void getAccessibleStores().then((state) => {
        this.permitted = state.isMultiStore;
      });
    }
  }

  override destroy(): void {
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
    super.destroy();
  }
}

export { MerchelloMultiStoreCondition as api };
export default MerchelloMultiStoreCondition;

declare global {
  interface UmbExtensionConditionConfigMap {
    MERCHELLO_MULTI_STORE_CONDITION: MerchelloMultiStoreConditionConfig;
  }
}
