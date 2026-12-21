import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import type { UmbApi } from "@umbraco-cms/backoffice/extension-api";
import { UMB_ACTION_EVENT_CONTEXT } from "@umbraco-cms/backoffice/action";
import { UmbRequestReloadChildrenOfEntityEvent } from "@umbraco-cms/backoffice/entity-action";
import { UmbTreeRepositoryBase, type UmbTreeRepository } from "@umbraco-cms/backoffice/tree";
import { subscribeStoreSettings } from "@api/store-settings.js";
import { MerchelloProvidersTreeDataSource } from "@providers/tree/providers-tree.data-source.js";
import {
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
  type MerchelloTreeItemModel,
  type MerchelloTreeRootModel,
} from "@tree/types/tree.types.js";

export class MerchelloProvidersTreeRepository
  extends UmbTreeRepositoryBase<MerchelloTreeItemModel, MerchelloTreeRootModel>
  implements UmbTreeRepository, UmbApi
{
  #actionEventContext?: typeof UMB_ACTION_EVENT_CONTEXT.TYPE;
  #lastSimpleMode: boolean | null = null;
  #unsubscribeSettings?: () => void;

  constructor(host: UmbControllerHost) {
    super(host, MerchelloProvidersTreeDataSource);

    this.consumeContext(UMB_ACTION_EVENT_CONTEXT, (ctx) => {
      this.#actionEventContext = ctx;
    });

    this.#unsubscribeSettings = subscribeStoreSettings((settings) => {
      const previous = this.#lastSimpleMode;
      this.#lastSimpleMode = settings.isSimpleMode;
      if (previous !== null && previous !== settings.isSimpleMode) {
        this.#actionEventContext?.dispatchEvent(
          new UmbRequestReloadChildrenOfEntityEvent({
            entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
            unique: null,
          }),
        );
      }
    });
  }

  async requestTreeRoot() {
    const root: MerchelloTreeRootModel = {
      unique: null,
      entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
      name: "#merchello_providers",
      icon: "icon-nodes",
      hasChildren: true,
      isFolder: true,
    };

    return { data: root };
  }

  override destroy(): void {
    this.#unsubscribeSettings?.();
    this.#unsubscribeSettings = undefined;
    super.destroy();
  }
}

export { MerchelloProvidersTreeRepository as api };
