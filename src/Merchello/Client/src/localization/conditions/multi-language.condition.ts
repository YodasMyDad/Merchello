import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type {
  UmbConditionConfigBase,
  UmbConditionControllerArguments,
  UmbExtensionCondition,
} from "@umbraco-cms/backoffice/extension-api";
import { UmbConditionBase } from "@umbraco-cms/backoffice/extension-registry";
import { isApiAuthReady } from "@api/merchello-api.js";
import {
  getConfiguredLanguages,
  isMultiLanguageActive,
  subscribeLanguages,
} from "@localization/services/languages.store.js";

export interface MerchelloMultiLanguageConditionConfig
  extends UmbConditionConfigBase<"Merchello.Condition.MultiLanguage"> {}

/**
 * Native Umbraco extension condition that permits multi-language translation UI
 * ONLY when 2 or more languages are configured in Umbraco.
 * Single-language installations remain 100% unchanged and clutter-free.
 */
export class MerchelloMultiLanguageCondition
  extends UmbConditionBase<MerchelloMultiLanguageConditionConfig>
  implements UmbExtensionCondition
{
  #unsubscribe?: () => void;

  constructor(
    host: UmbControllerHost,
    args: UmbConditionControllerArguments<MerchelloMultiLanguageConditionConfig>,
  ) {
    super(host, args);

    this.permitted = isMultiLanguageActive();
    this.#unsubscribe = subscribeLanguages((overview) => {
      this.permitted = overview.isMultiLanguage;
    });

    if (isApiAuthReady()) {
      void getConfiguredLanguages().then((overview) => {
        this.permitted = overview.isMultiLanguage;
      });
    }
  }

  override destroy(): void {
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
    super.destroy();
  }
}

export { MerchelloMultiLanguageCondition as api };
export default MerchelloMultiLanguageCondition;

declare global {
  interface UmbExtensionConditionConfigMap {
    MERCHELLO_MULTI_LANGUAGE_CONDITION: MerchelloMultiLanguageConditionConfig;
  }
}
