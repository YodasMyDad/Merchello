import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_CUSTOMERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { CustomerSegmentDetailDto } from "@customers/types/segment.types.js";
import type {
  UaiEntityAdapterApi,
  UaiSerializedEntity,
  UaiSerializedProperty,
} from "@ai/types/uai-entity-adapter.types.js";

interface CustomerWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getIsNew?(): boolean;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveSegment?(): boolean;
  getData?(): CustomerSegmentDetailDto | undefined;
}

/**
 * Umbraco.AI entity adapter for Merchello customer segments.
 */
export class MerchelloCustomerAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_CUSTOMERS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_CUSTOMERS_ENTITY_TYPE &&
      typeof ctx?.hasActiveSegment === "function" &&
      ctx.hasActiveSegment() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    return ctx?.getName?.() || "Customer Segment";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-users";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as CustomerWorkspaceContextLike;
    const segment = ctx.getData?.();
    const isNew = ctx.getIsNew?.() === true;
    const unique = isNew ? "new" : (segment?.id || ctx.getUnique?.() || "new");
    const name = this.getName(ctx);

    const properties: UaiSerializedProperty[] = [
      { alias: "name", label: "Segment Name", editorAlias: "Umbraco.TextBox", value: segment?.name ?? "", culture: null, segment: null },
      { alias: "description", label: "Description", editorAlias: "Umbraco.TextArea", value: segment?.description ?? "", culture: null, segment: null },
    ];

    return {
      entityType: MERCHELLO_CUSTOMERS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        contentType: "merchello-customer-segment",
        properties,
        segmentType: segment?.segmentType ?? null,
        isActive: segment?.isActive ?? false,
        isSystemSegment: segment?.isSystemSegment ?? false,
        memberCount: segment?.memberCount ?? 0,
        matchMode: segment?.matchMode ?? null,
        criteria: segment?.criteria ?? null,
      },
    };
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloCustomerAiEntityAdapter as api };
export default MerchelloCustomerAiEntityAdapter;
