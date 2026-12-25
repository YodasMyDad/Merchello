import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import {
  UMB_MENU_STRUCTURE_WORKSPACE_CONTEXT,
  UMB_SECTION_SIDEBAR_MENU_SECTION_CONTEXT,
  type UmbMenuStructureWorkspaceContext,
  type UmbStructureItemModel,
} from "@umbraco-cms/backoffice/menu";
import {
  UmbArrayState,
  UmbBooleanState,
  UmbStringState,
} from "@umbraco-cms/backoffice/observable-api";
import type { UmbRoutableWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import type { CountryDto } from "@api/merchello-api.js";
import type { EmailSmtpStatusDto } from "@email/types/email.types.js";
import type { CurrencyDto } from "@setup/types/setup.types.js";
import type { StoreConfigurationDto } from "@settings/types/store-configuration.types.js";
import {
  getSettingsAreaByKey,
  type SettingsAreaDefinition,
  type SettingsAreaKey,
} from "@settings/types/settings-area.types.js";
import { MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT } from "@settings/contexts/store-settings-area-workspace.context-token.js";
import { MERCHELLO_STORE_SETTINGS_MENU_ITEM_ALIAS } from "@section/manifest.js";
import { getStoreSettingsHref } from "@shared/utils/navigation.js";
import { MERCHELLO_ROOT_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Shared in-memory draft bag persisted on the workspace context so switching between
 * sibling tabs within the same Store Settings workspace (e.g. Store & Currency <->
 * Policies & Legal, or Checkout Appearance <-> Flow & Recovery) never drops unsaved edits.
 */
export interface StoreConfigurationDraftSession {
  storeId: string | undefined;
  configuration: StoreConfigurationDto | null;
  /** The settings as the server last sent them. The difference to `configuration` is what a save sends. */
  loadedConfiguration: StoreConfigurationDto | null;
  countries: CountryDto[];
  currencies: CurrencyDto[];
  smtpStatus: EmailSmtpStatusDto | null;
  descriptionEditorConfig: UmbPropertyEditorConfigCollection | undefined;
  loadedDataTypeKey: string | null;
  isDirty: boolean;
  emailLogoMaxWidthInput: string | null;
  emailLogoMaxWidthError: string | null;
  numericDrafts: Record<string, string>;
  numericErrors: Record<string, string>;
  hasMcpValidationError: boolean;
}

class MerchelloSettingsMenuStructureContext
  extends UmbContextBase
  implements UmbMenuStructureWorkspaceContext
{
  readonly #structure = new UmbArrayState<UmbStructureItemModel>([], (x) => x.unique);
  readonly structure = this.#structure.asObservable();

  constructor(host: UmbControllerHost, area: SettingsAreaDefinition) {
    super(host, UMB_MENU_STRUCTURE_WORKSPACE_CONTEXT);

    this.#structure.setValue([
      {
        unique: null,
        entityType: MERCHELLO_ROOT_ENTITY_TYPE,
        name: "#merchello_storeSettings",
        isFolder: true,
      },
      {
        unique: area.key,
        entityType: area.entityType,
        name: `#${area.labelKey}`,
        isFolder: false,
      },
    ]);
  }

  getItemHref(structureItem: UmbStructureItemModel): string | undefined {
    if (structureItem.entityType === MERCHELLO_ROOT_ENTITY_TYPE) {
      return getStoreSettingsHref();
    }
    return undefined;
  }

  override destroy(): void {
    this.#structure.destroy();
    super.destroy();
  }
}

export class MerchelloSettingsAreaWorkspaceContextBase
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias: string;
  readonly area: SettingsAreaDefinition;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);
  #unique: UmbStringState<string>;
  readonly unique;

  #name: UmbStringState<string>;
  readonly name;

  #isNew = new UmbBooleanState(false);
  readonly isNew = this.#isNew.asObservable();

  #draftSession: StoreConfigurationDraftSession | null = null;

  constructor(host: UmbControllerHost, areaKey: SettingsAreaKey) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());
    this.provideContext(MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT, this);

    this.area = getSettingsAreaByKey(areaKey);
    this.workspaceAlias = this.area.workspaceAlias;
    this.#unique = new UmbStringState<string>(this.area.key);
    this.unique = this.#unique.asObservable();

    const localizedAreaName = localizeTerm(host, this.area.labelKey, this.area.fallbackLabel);
    this.#name = new UmbStringState<string>(localizedAreaName);
    this.name = this.#name.asObservable();

    this.#entityContext.setEntityType(this.area.entityType);
    this.#entityContext.setUnique(this.area.key);

    new MerchelloSettingsMenuStructureContext(host, this.area);

    this.consumeContext(UMB_SECTION_SIDEBAR_MENU_SECTION_CONTEXT, (menuContext) => {
      menuContext?.expansion.expandItems([
        {
          entityType: MERCHELLO_ROOT_ENTITY_TYPE,
          unique: null,
          menuItemAlias: MERCHELLO_STORE_SETTINGS_MENU_ITEM_ALIAS,
        },
      ]);
    });

    this.routes = new UmbWorkspaceRouteManager(host);
    this.routes.setRoutes([
      {
        path: "edit/:unique",
        component: () => import("@settings/components/settings-workspace-editor.element.js"),
        setup: () => {
          this.#unique.setValue(this.area.key);
          this.#name.setValue(localizeTerm(host, this.area.labelKey, this.area.fallbackLabel));
        },
      },
      {
        path: "",
        redirectTo: `edit/${this.area.key}`,
      },
    ]);
  }

  getEntityType(): string {
    return this.area.entityType;
  }

  getUnique(): string {
    return this.#unique.getValue();
  }

  getSameWorkspacePrefix(): string {
    return `workspace/${this.area.entityType}/edit/${this.area.key}`;
  }

  getDraftSession(): StoreConfigurationDraftSession | null {
    return this.#draftSession;
  }

  setDraftSession(session: StoreConfigurationDraftSession | null): void {
    this.#draftSession = session;
  }

  clearDraftSession(): void {
    this.#draftSession = null;
  }
}

export class MerchelloSettingsGeneralWorkspaceContext extends MerchelloSettingsAreaWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "general");
  }
}

export class MerchelloSettingsOrdersWorkspaceContext extends MerchelloSettingsAreaWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "orders");
  }
}

export class MerchelloSettingsCheckoutWorkspaceContext extends MerchelloSettingsAreaWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "checkout");
  }
}

export class MerchelloSettingsReturnsReviewsWorkspaceContext extends MerchelloSettingsAreaWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "returns-reviews");
  }
}

export class MerchelloSettingsEmailWorkspaceContext extends MerchelloSettingsAreaWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "email");
  }
}

export class MerchelloSettingsIntegrationsWorkspaceContext extends MerchelloSettingsAreaWorkspaceContextBase {
  constructor(host: UmbControllerHost) {
    super(host, "integrations");
  }
}
