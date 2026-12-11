import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_ORDERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { OrderDetailDto } from "@orders/types/order.types.js";
import type {
  UaiEntityAdapterApi,
  UaiSerializedEntity,
} from "@ai/types/uai-entity-adapter.types.js";

interface OrderWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveOrder?(): boolean;
  getData?(): OrderDetailDto | undefined;
}

/**
 * Read-only Umbraco.AI entity adapter for Merchello orders/invoices.
 * Surfaces active order context to Umbraco.AI Contextual Copilot without exposing payment secrets.
 */
export class MerchelloOrderAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_ORDERS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as OrderWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_ORDERS_ENTITY_TYPE &&
      typeof ctx?.hasActiveOrder === "function" &&
      ctx.hasActiveOrder() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as OrderWorkspaceContextLike | undefined;
    return ctx?.getName?.() || "Order";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as OrderWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-receipt-dollar";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as OrderWorkspaceContextLike;
    const order = ctx.getData?.();
    const unique = order?.id || ctx.getUnique?.() || "unknown";
    const name = this.getName(ctx);

    if (!order) {
      return {
        entityType: MERCHELLO_ORDERS_ENTITY_TYPE,
        unique,
        name,
        culture: null,
        segment: null,
        data: {
          isLoaded: false,
        },
      };
    }

    return {
      entityType: MERCHELLO_ORDERS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        isLoaded: true,
        invoiceNumber: order.invoiceNumber ?? null,
        dateCreated: order.dateCreated ?? null,
        purchaseOrder: order.purchaseOrder ?? null,
        source: order.source
          ? {
              type: order.source.type,
              displayName: order.source.displayName ?? order.source.sourceName ?? null,
            }
          : null,
        currencyCode: order.currencyCode ?? null,
        storeCurrencyCode: order.storeCurrencyCode ?? null,
        paymentStatus: order.paymentStatus ?? null,
        paymentStatusDisplay: order.paymentStatusDisplay ?? null,
        fulfillmentStatus: order.fulfillmentStatus ?? null,
        isCancelled: order.isCancelled ?? false,
        cancellationReason: order.cancellationReason ?? null,
        dueDate: order.dueDate ?? null,
        isOverdue: order.isOverdue ?? false,
        creditLimitExceeded: order.creditLimitExceeded ?? false,
        subTotal: order.subTotal ?? 0,
        discountTotal: order.discountTotal ?? 0,
        shippingCost: order.shippingCost ?? 0,
        tax: order.tax ?? 0,
        total: order.total ?? 0,
        amountPaid: order.amountPaid ?? 0,
        totalRefunded: order.totalRefunded ?? 0,
        balanceDue: order.balanceDue ?? 0,
        creditDue: order.creditDue ?? 0,
        customerName: order.billingAddress?.name ?? order.shippingAddress?.name ?? null,
        shippingCountry: order.shippingAddress?.country ?? null,
        billingCountry: order.billingAddress?.country ?? null,
        orders: (order.orders ?? []).map((o) => ({
          id: o.id,
          warehouseName: o.warehouseName ?? null,
          status: o.status,
          statusLabel: o.statusLabel,
          customOrderStatusAlias: o.customOrderStatusAlias ?? null,
          customOrderStatusName: o.customOrderStatusName ?? null,
          shippingCost: o.shippingCost,
          deliveryMethod: o.deliveryMethod,
          fulfilmentProviderName: o.fulfilmentProviderName ?? null,
          fulfilmentProviderReference: o.fulfilmentProviderReference ?? null,
          lineItems: (o.lineItems ?? []).map((li) => ({
            name: li.productRootName || li.name,
            sku: li.sku,
            quantity: li.quantity,
            amount: li.amount,
            calculatedTotal: li.calculatedTotal,
            lineItemType: li.lineItemType,
            selectedOptions: li.selectedOptions ?? [],
            childLineItems: (li.childLineItems ?? []).map((child) => ({
              name: child.name,
              sku: child.sku,
              quantity: child.quantity,
              amount: child.amount,
              calculatedTotal: child.calculatedTotal,
            })),
          })),
          shipmentCount: (o.shipments ?? []).length,
        })),
        notesCount: order.notes?.length ?? 0,
      },
    };
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloOrderAiEntityAdapter as api };
export default MerchelloOrderAiEntityAdapter;
