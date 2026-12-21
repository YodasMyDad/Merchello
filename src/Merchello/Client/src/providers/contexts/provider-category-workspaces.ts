import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import { UMB_SECTION_SIDEBAR_MENU_SECTION_CONTEXT } from "@umbraco-cms/backoffice/menu";
import { UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import { MERCHELLO_PROVIDERS_MENU_ITEM_ALIAS } from "@section/manifest.js";
import {
  getProviderCategoryByKey,
  type ProviderCategoryDefinition,
} from "@providers/types/provider-category.types.js";
import { MERCHELLO_PROVIDER_CATEGORY_WORKSPACE_CONTEXT } from "@providers/contexts/provider-category-workspace.context-token.js";
import type { ProvidersViewPathname } from "@shared/utils/navigation.js";
import { MERCHELLO_PROVIDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export class MerchelloProviderCategoryWorkspaceContextBase
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias: string;
  readonly category: ProviderCategoryDefinition;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique: UmbStringState<string>;
  readonly unique;

  constructor(host: UmbControllerHost, categoryKey: ProvidersViewPathname) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());
    this.provideContext(MERCHELLO_PROVIDER_CATEGORY_WORKSPACE_CONTEXT, this);

    this.category = getProviderCategoryByKey(categoryKey);
    this.workspaceAlias = this.category.workspaceAlias;
    this.#unique = new UmbStringState<string>(this.category.key);
    this.unique = this.#unique.asObservable();

    this.#entityContext.setEntityType(this.category.entityType);
    this.#entityContext.setUnique(this.category.key);

    this.consumeContext(UMB_SECTION_SIDEBAR_MENU_SECTION_CONTEXT, (menuContext) => {
      menuContext?.expansion.expandItems([
        {
          entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
          unique: null,
          menuItemAlias: MERCHELLO_PROVIDERS_MENU_ITEM_ALIAS,
        },
      ]);
    });

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () => import("@providers/components/providers-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue(this.category.key);
        },
      },
      {
        path: "",
        redirectTo: `edit/${this.category.key}`,
      },
    ]);
  }

  getEntityType(): string {
    return this.category.entityType;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }
}

export class MerchelloPaymentProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "payments");
  }
}

export class MerchelloShippingProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "shipping");
  }
}

export class MerchelloTaxProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "tax");
  }
}

export class MerchelloExchangeRateProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "exchange-rates");
  }
}

export class MerchelloAddressLookupProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "address-lookup");
  }
}

export class MerchelloFulfilmentProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "fulfilment");
  }
}

export class MerchelloReviewProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "reviews");
  }
}

export class MerchelloSearchProvidersWorkspaceContext extends MerchelloProviderCategoryWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "search");
  }
}
