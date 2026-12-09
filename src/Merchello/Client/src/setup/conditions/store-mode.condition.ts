import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type { UmbConditionConfigBase, UmbConditionControllerArguments, UmbExtensionCondition } from "@umbraco-cms/backoffice/extension-api";
import { UmbConditionBase } from "@umbraco-cms/backoffice/extension-registry";
import { isApiAuthReady } from "@api/merchello-api.js";
import { getStoreMode, getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import type { StoreModeValue } from "@setup/types/setup.types.js";

export interface MerchelloStoreModeConditionConfig extends UmbConditionConfigBase<"Merchello.Condition.StoreMode"> {
  match: StoreModeValue;
}

/**
 * Native Umbraco extension condition that permits extensions only when Merchello's
 * active store mode matches the configured target ("simple" or "advanced").
 */
export class MerchelloStoreModeCondition
  extends UmbConditionBase<MerchelloStoreModeConditionConfig>
  implements UmbExtensionCondition
{
  #unsubscribe?: () => void;

  constructor(host: UmbControllerHost, args: UmbConditionControllerArguments<MerchelloStoreModeConditionConfig>) {
    super(host, args);

    this.permitted = getStoreMode() === this.config.match;
    this.#unsubscribe = subscribeStoreSettings((settings) => {
      this.permitted = settings.storeMode === this.config.match;
    });

    if (isApiAuthReady()) {
      void getStoreSettings().then((settings) => {
        this.permitted = settings.storeMode === this.config.match;
      });
    }
  }

  override destroy(): void {
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
    super.destroy();
  }
}

export { MerchelloStoreModeCondition as api };
export default MerchelloStoreModeCondition;

declare global {
  interface UmbExtensionConditionConfigMap {
    MERCHELLO_STORE_MODE_CONDITION: MerchelloStoreModeConditionConfig;
  }
}
