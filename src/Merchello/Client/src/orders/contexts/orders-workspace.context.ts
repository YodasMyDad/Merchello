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
import { MERCHELLO_ORDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import type { OrderDetailDto } from "@orders/types/order.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

export const MERCHELLO_ORDERS_WORKSPACE_ALIAS = "Merchello.Orders.Workspace";

/**
 * Unified workspace context for orders - handles both list and detail views.
 * Propagates reactive entity identity for Umbraco and Umbraco.AI integration.
 */
export class MerchelloOrdersWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_ORDERS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  // Order detail state
  #orderId?: string;
  #loadRequestId = 0;
  #order = new UmbObjectState<OrderDetailDto | undefined>(undefined);
  readonly order = this.#order.asObservable();

  #isLoading = new UmbBooleanState(false);
  readonly isLoading = this.#isLoading.asObservable();

  #loadError = new UmbStringState<string | undefined>(undefined);
  readonly loadError = this.#loadError.asObservable();

  #handleStoreChanged = (): void => {
    if (!this.#orderId) return;
    this.#loadRequestId++;
    this.#order.setValue(undefined);
    this.#loadError.setValue(undefined);
    this.#isLoading.setValue(true);
    void this.load(this.#orderId);
  };

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_ORDERS_ENTITY_TYPE);
    this.#entityContext.setUnique("orders");

    new MerchelloTreeExpansionController(this, MERCHELLO_ORDERS_ENTITY_TYPE, "orders");

    if (typeof window !== "undefined") {
      window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    }

    this.routes = new UmbWorkspaceRouteManager(host);

    // Routes ordered by specificity (most specific first)
    // All routes nested under "edit/orders" so tree item path matching works
    // Tree item path: section/merchello/workspace/merchello-orders/edit/orders
    this.routes.setRoutes([
      // Order detail route (GUID parameter)
      {
        path: "edit/orders/:id",
        component: () => import("@orders/components/order-detail.element.js"),
        setup: (_component, info) => {
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          void this.load(id);
        },
      },
      // Orders list route
      {
        path: "edit/orders",
        component: () => import("@orders/components/orders-workspace-editor.element.js"),
        setup: () => {
          // Reset detail state when viewing list
          this.#loadRequestId++;
          this.#orderId = undefined;
          this.#order.setValue(undefined);
          this.#isLoading.setValue(false);
          this.#loadError.setValue(undefined);
          this.#name.setValue(undefined);
          this.#entityContext.setUnique("orders");
          this.#unique.setValue(undefined);
        },
      },
      // Default redirect
      {
        path: "",
        redirectTo: "edit/orders",
      },
      // Catch-all redirect
      {
        path: "**",
        redirectTo: "edit/orders",
      },
    ]);
  }

  override destroy(): void {
    if (typeof window !== "undefined") {
      window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    }
    super.destroy();
  }

  getEntityType(): string {
    return MERCHELLO_ORDERS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    return this.#orderId ?? "orders";
  }

  getName(): string {
    const order = this.#order.getValue();
    return order?.invoiceNumber
      ? localizeTerm(this, "merchelloOrders_orderNumberTitle", "Order %0%", order.invoiceNumber)
      : localizeTerm(this, "merchelloOrders_orderSingular", "Order");
  }

  hasActiveOrder(): boolean {
    return Boolean(this.#orderId);
  }

  getData(): OrderDetailDto | undefined {
    return this.#order.getValue();
  }

  // Order loading

  async load(unique: string): Promise<void> {
    const requestId = ++this.#loadRequestId;
    const isSwitchingOrder = this.#order.getValue()?.id !== unique;

    this.#setActiveIdentity(unique);
    this.#loadError.setValue(undefined);

    if (isSwitchingOrder) {
      this.#order.setValue(undefined);
      this.#isLoading.setValue(true);
    }

    const { data, error } = await MerchelloApi.getOrder(unique);

    // Ignore stale responses if user navigated to another order or list
    if (requestId !== this.#loadRequestId) {
      return;
    }

    if (error) {
      this.#loadError.setValue(
        error.message || localizeTerm(this, "merchelloOrders_failedToLoadOrder", "Failed to load order"),
      );
      this.#isLoading.setValue(false);
      return;
    }

    this.#order.setValue(data);
    this.#loadError.setValue(undefined);
    this.#isLoading.setValue(false);
    this.#name.setValue(
      data?.invoiceNumber
        ? localizeTerm(this, "merchelloOrders_orderNumberTitle", "Order %0%", data.invoiceNumber)
        : localizeTerm(this, "merchelloOrders_orderSingular", "Order"),
    );
  }

  async reload(): Promise<void> {
    if (this.#orderId) {
      await this.load(this.#orderId);
    }
  }

  #setActiveIdentity(id: string): void {
    this.#orderId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }
}

export const MERCHELLO_ORDERS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloOrdersWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloOrdersWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_ORDERS_ENTITY_TYPE,
);

export { MerchelloOrdersWorkspaceContext as api };
