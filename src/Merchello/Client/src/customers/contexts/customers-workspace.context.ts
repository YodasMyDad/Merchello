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
import type { CustomerDetailDto } from "@customers/types/customer.types.js";
import type { CustomerSegmentDetailDto } from "@customers/types/segment.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

export const MERCHELLO_CUSTOMERS_WORKSPACE_ALIAS = "Merchello.Customers.Workspace";

/**
 * Unified workspace context for customers - handles list, customer detail, and segment detail views.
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
  #segmentLoadSeq = 0;

  // Customer detail state
  #customerId?: string;
  #customer = new UmbObjectState<CustomerDetailDto | undefined>(undefined);
  readonly customer = this.#customer.asObservable();
  #isLoadingCustomer = new UmbBooleanState(false);
  readonly isLoadingCustomer = this.#isLoadingCustomer.asObservable();
  #customerLoadError = new UmbStringState<string | undefined>(undefined);
  readonly customerLoadError = this.#customerLoadError.asObservable();
  #customerLoadSeq = 0;

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_CUSTOMERS_ENTITY_TYPE);
    this.#entityContext.setUnique("customers");
    new MerchelloTreeExpansionController(this, MERCHELLO_CUSTOMERS_ENTITY_TYPE, "customers");

    this.routes = new UmbWorkspaceRouteManager(host);

    // Routes ordered by specificity (most specific first).
    // All routes nested under "edit/customers" so tree item path matching works.
    // Tree item path: section/merchello/workspace/merchello-customers/edit/customers
    this.routes.setRoutes([
      // Create segment route
      {
        path: "edit/customers/segment/create",
        component: () => import("@customers/components/segment-detail.element.js"),
        setup: () => {
          this.#resetCustomerState();
          this.#segmentLoadSeq++;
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
          this.#resetCustomerState();
          this.#isNew = false;
          const id = info.match.params.id;
          this.#setActiveSegmentIdentity(id);
          void this.loadSegment(id);
        },
      },
      // Customer detail route (nested under /customer/:id so it never collides with /view/list or /view/segments)
      {
        path: "edit/customers/customer/:id",
        component: () => import("@customers/components/customer-detail.element.js"),
        setup: (_component, info) => {
          this.#resetSegmentState();
          const id = info.match.params.id;
          this.#setActiveCustomerIdentity(id);
          void this.loadCustomer(id);
        },
      },
      // Customers list route
      {
        path: "edit/customers",
        component: () => import("@customers/components/customers-workspace-editor.element.js"),
        setup: () => {
          this.#resetSegmentState();
          this.#resetCustomerState();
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
    if (this.#customerId) return this.#customerId;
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
    const activeCustomer = this.#customer.getValue();
    if (activeCustomer) {
      return this.#formatCustomerName(activeCustomer);
    }

    if (this.#customerId) {
      return localizeTerm(undefined, "merchelloCustomers_customer", "Customer");
    }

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

  hasActiveCustomer(): boolean {
    return Boolean(this.#customerId || this.#customer.getValue());
  }

  getData(): CustomerSegmentDetailDto | undefined {
    return this.#segment.getValue();
  }

  getCustomerData(): CustomerDetailDto | undefined {
    return this.#customer.getValue();
  }

  // Segment loading and management

  async loadSegment(unique: string): Promise<void> {
    const seq = ++this.#segmentLoadSeq;
    this.#setActiveSegmentIdentity(unique);
    this.#isLoading.setValue(true);
    this.#loadError.setValue(undefined);
    const { data, error } = await MerchelloApi.getCustomerSegment(unique);
    if (seq !== this.#segmentLoadSeq) return;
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
      this.#setActiveSegmentIdentity(segment.id);
    }
  }

  // Customer detail loading and management

  async loadCustomer(unique: string): Promise<void> {
    const seq = ++this.#customerLoadSeq;
    this.#setActiveCustomerIdentity(unique);
    this.#isLoadingCustomer.setValue(true);
    this.#customerLoadError.setValue(undefined);
    const { data, error } = await MerchelloApi.getCustomerDetail(unique);
    if (seq !== this.#customerLoadSeq) return;
    this.#isLoadingCustomer.setValue(false);
    if (error || !data) {
      this.#customer.setValue(undefined);
      this.#customerLoadError.setValue(
        error?.message || localizeTerm(undefined, "merchelloCustomers_failedToLoadCustomer", "Failed to load customer profile."),
      );
      return;
    }
    this.#customer.setValue(data);
    this.#name.setValue(this.#formatCustomerName(data));
  }

  async reloadCustomer(): Promise<void> {
    if (this.#customerId) {
      await this.loadCustomer(this.#customerId);
    }
  }

  updateCustomer(customer: CustomerDetailDto): void {
    this.#customer.setValue(customer);
    this.#name.setValue(this.#formatCustomerName(customer));
    if (customer.id && this.#customerId !== customer.id) {
      this.#setActiveCustomerIdentity(customer.id);
    }
  }

  #setActiveSegmentIdentity(id: string): void {
    this.#segmentId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  #setActiveCustomerIdentity(id: string): void {
    this.#customerId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  #resetSegmentState(): void {
    this.#segmentLoadSeq++;
    this.#segmentId = undefined;
    this.#isNew = false;
    this.#segment.setValue(undefined);
    this.#isLoading.setValue(false);
    this.#loadError.setValue(undefined);
  }

  #resetCustomerState(): void {
    this.#customerLoadSeq++;
    this.#customerId = undefined;
    this.#customer.setValue(undefined);
    this.#isLoadingCustomer.setValue(false);
    this.#customerLoadError.setValue(undefined);
  }

  #formatCustomerName(customer: CustomerDetailDto): string {
    const fullName = [customer.firstName, customer.lastName].filter(Boolean).join(" ").trim();
    return fullName || customer.email || localizeTerm(undefined, "merchelloCustomers_customer", "Customer");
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
