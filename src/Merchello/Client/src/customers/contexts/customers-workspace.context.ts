import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext, UmbWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbBooleanState, UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_CUSTOMERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import type { CustomerSegmentDetailDto } from "@customers/types/segment.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

export const MERCHELLO_CUSTOMERS_WORKSPACE_ALIAS = "Merchello.Customers.Workspace";

/**
 * Unified workspace context for customers - handles both list and segment detail views.
 * Propagates reactive entity identity for Umbraco and Umbraco.AI integration.
 */
export class MerchelloCustomersWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_CUSTOMERS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  // Segment detail state
  #segmentId?: string;
  #isNew = false;
  #segment = new UmbObjectState<CustomerSegmentDetailDto | undefined>(undefined);
  readonly segment = this.#segment.asObservable();
  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();
  #loadError = new UmbStringState<string | undefined>(undefined);
  readonly loadError = this.#loadError.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_CUSTOMERS_ENTITY_TYPE);
    this.#entityContext.setUnique("customers");
    new MerchelloTreeExpansionController(this, MERCHELLO_CUSTOMERS_ENTITY_TYPE, "customers");

    this.routes = new UmbWorkspaceRouteManager(host);

    // Routes ordered by specificity (most specific first)
    // All routes nested under "edit/customers" so tree item path matching works
    // Tree item path: section/merchello/workspace/merchello-customers/edit/customers
    this.routes.setRoutes([
      // Create segment route
      {
        path: "edit/customers/segment/create",
        component: () => import("@customers/components/segment-detail.element.js"),
        setup: () => {
          this.#isNew = true;
          this.#segmentId = undefined;
          this.#isLoading.setValue(false);
          this.#loadError.setValue(undefined);
          const empty = this._createEmptySegment();
          this.#segment.setValue(empty);
          this.#name.setValue(localizeTerm(undefined, "merchelloCustomers_newSegment", "New customer segment"));
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
        },
      },
      // Segment detail route
      {
        path: "edit/customers/segment/:id",
        component: () => import("@customers/components/segment-detail.element.js"),
        setup: (_component, info) => {
          this.#isNew = false;
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          this.loadSegment(id);
        },
      },
      // Customers list route
      {
        path: "edit/customers",
        component: () => import("@customers/components/customers-workspace-editor.element.js"),
        setup: () => {
          // Reset segment state when viewing list
          this.#segmentId = undefined;
          this.#segment.setValue(undefined);
          this.#isLoading.setValue(false);
          this.#loadError.setValue(undefined);
          this.#isNew = false;
          this.#name.setValue(undefined);
          this.#entityContext.setUnique("customers");
          this.#unique.setValue(undefined);
        },
      },
      // Default redirect
      {
        path: "",
        redirectTo: "edit/customers",
      },
      {
        path: "**",
        redirectTo: "edit/customers",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_CUSTOMERS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    if (this.#segmentId) return this.#segmentId;
    if (this.#isNew) return "new";
    return "customers";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  getIsNew(): boolean {
    return this.#isNew;
  }

  getName(): string {
    return (
      this.#segment.getValue()?.name ||
      (this.#isNew
        ? localizeTerm(undefined, "merchelloCustomers_newSegment", "New customer segment")
        : localizeTerm(undefined, "merchelloCustomers_customerSegment", "Customer segment"))
    );
  }

  hasActiveSegment(): boolean {
    return this.#isNew || Boolean(this.#segment.getValue());
  }

  getData(): CustomerSegmentDetailDto | undefined {
    return this.#segment.getValue();
  }

  // Segment loading and management

  async loadSegment(unique: string): Promise<void> {
    this.#setActiveIdentity(unique);
    this.#isLoading.setValue(true);
    this.#loadError.setValue(undefined);
    const { data, error } = await MerchelloApi.getCustomerSegment(unique);
    this.#isLoading.setValue(false);
    if (error) {
      this.#segment.setValue(undefined);
      this.#loadError.setValue(
        error.message || localizeTerm(undefined, "merchelloCustomers_failedToLoadSegment", "Failed to load customer segment."),
      );
      return;
    }
    this.#segment.setValue(data);
    this.#name.setValue(
      data?.name || localizeTerm(undefined, "merchelloCustomers_customerSegment", "Customer segment"),
    );
  }

  async reloadSegment(): Promise<void> {
    if (this.#segmentId) {
      await this.loadSegment(this.#segmentId);
    }
  }

  updateSegment(segment: CustomerSegmentDetailDto): void {
    this.#segment.setValue(segment);
    this.#name.setValue(
      segment.name || localizeTerm(undefined, "merchelloCustomers_customerSegment", "Customer segment"),
    );
    if (segment.id && (this.#isNew || this.#segmentId !== segment.id)) {
      this.#isNew = false;
      this.#setActiveIdentity(segment.id);
    }
  }

  #setActiveIdentity(id: string): void {
    this.#segmentId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  private _createEmptySegment(): CustomerSegmentDetailDto {
    return {
      id: "",
      name: "",
      description: null,
      segmentType: "Manual",
      isActive: true,
      isSystemSegment: false,
      memberCount: 0,
      dateCreated: new Date().toISOString(),
      dateUpdated: new Date().toISOString(),
      criteria: null,
      matchMode: "All",
    };
  }
}

export const MERCHELLO_CUSTOMERS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloCustomersWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloCustomersWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_CUSTOMERS_ENTITY_TYPE,
);

export { MerchelloCustomersWorkspaceContext as api };
