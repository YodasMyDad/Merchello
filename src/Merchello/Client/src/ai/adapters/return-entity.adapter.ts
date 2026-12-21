import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_RETURNS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { ReturnDetailDto } from "@returns/types/return.types.js";
import type {
  UaiEntityAdapterApi,
  UaiSerializedEntity,
} from "@ai/types/uai-entity-adapter.types.js";

interface ReturnWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveReturn?(): boolean;
  getData?(): ReturnDetailDto | undefined;
}

/**
 * Read-only Umbraco.AI entity adapter for Merchello returns/RMAs.
 */
export class MerchelloReturnAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_RETURNS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as ReturnWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_RETURNS_ENTITY_TYPE &&
      typeof ctx?.hasActiveReturn === "function" &&
      ctx.hasActiveReturn() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as ReturnWorkspaceContextLike | undefined;
    return ctx?.getName?.() || "Return";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as ReturnWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-undo";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as ReturnWorkspaceContextLike;
    const ret = ctx.getData?.();
    const unique = ret?.id || ctx.getUnique?.() || "unknown";
    const name = this.getName(ctx);

    if (!ret) {
      return {
        entityType: MERCHELLO_RETURNS_ENTITY_TYPE,
        unique,
        name,
        culture: null,
        segment: null,
        data: { isLoaded: false },
      };
    }

    return {
      entityType: MERCHELLO_RETURNS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        isLoaded: true,
        rmaNumber: ret.rmaNumber,
        invoiceNumber: ret.invoiceNumber,
        status: ret.status,
        statusLabel: ret.statusLabel,
        returnType: ret.returnType,
        returnTypeLabel: ret.returnTypeLabel,
        currencyCode: ret.currencyCode,
        refundAmount: ret.refundAmount,
        restockingFee: ret.restockingFee,
        carrier: ret.carrier ?? null,
        trackingNumber: ret.trackingNumber ?? null,
        customerNotes: ret.customerNotes ?? "",
        rejectionReason: ret.rejectionReason ?? null,
        cancellationReason: ret.cancellationReason ?? null,
        dateRequested: ret.dateRequested,
        dateApproved: ret.dateApproved ?? null,
        dateReceived: ret.dateReceived ?? null,
        dateCompleted: ret.dateCompleted ?? null,
        lineItems: (ret.lineItems ?? []).map((li) => ({
          name: li.name ?? null,
          sku: li.sku ?? null,
          quantityRequested: li.quantityRequested,
          quantityReceived: li.quantityReceived,
          quantityRestocked: li.quantityRestocked,
          condition: li.condition,
          conditionLabel: li.conditionLabel,
          shouldRestock: li.shouldRestock,
          returnReasonName: li.returnReasonName ?? null,
          refundAmount: li.refundAmount,
        })),
      },
    };
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloReturnAiEntityAdapter as api };
export default MerchelloReturnAiEntityAdapter;
