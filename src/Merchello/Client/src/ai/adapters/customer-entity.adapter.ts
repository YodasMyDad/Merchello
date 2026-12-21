import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_CUSTOMERS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { CustomerDetailDto } from "@customers/types/customer.types.js";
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
  hasActiveCustomer?(): boolean;
  getData?(): CustomerSegmentDetailDto | undefined;
  getCustomerData?(): CustomerDetailDto | undefined;
}

/**
 * Umbraco.AI entity adapter for Merchello customer profiles and customer segments.
 */
export class MerchelloCustomerAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_CUSTOMERS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    if (typeof ctx?.getEntityType !== "function" || ctx.getEntityType() !== MERCHELLO_CUSTOMERS_ENTITY_TYPE) {
      return false;
    }

    return (
      (typeof ctx.hasActiveSegment === "function" && ctx.hasActiveSegment() === true) ||
      (typeof ctx.hasActiveCustomer === "function" && ctx.hasActiveCustomer() === true)
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    if (ctx?.hasActiveCustomer?.()) {
      return ctx.getName?.() || "Customer";
    }
    return ctx?.getName?.() || "Customer Segment";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(workspaceContext: unknown): string {
    const ctx = workspaceContext as CustomerWorkspaceContextLike | undefined;
    return ctx?.hasActiveCustomer?.() ? "icon-user" : "icon-users";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as CustomerWorkspaceContextLike;

    if (ctx.hasActiveCustomer?.()) {
      const customer = ctx.getCustomerData?.();
      const unique = customer?.id || ctx.getUnique?.() || "";
      const name = this.getName(ctx);
      const properties: UaiSerializedProperty[] = [
        { alias: "firstName", label: "First Name", editorAlias: "Umbraco.TextBox", value: customer?.firstName ?? "", culture: null, segment: null },
        { alias: "lastName", label: "Last Name", editorAlias: "Umbraco.TextBox", value: customer?.lastName ?? "", culture: null, segment: null },
        { alias: "notes", label: "Internal Notes", editorAlias: "Umbraco.TextArea", value: customer?.notes ?? "", culture: null, segment: null },
      ];

      return {
        entityType: MERCHELLO_CUSTOMERS_ENTITY_TYPE,
        unique,
        name,
        culture: null,
        segment: null,
        data: {
          contentType: "merchello-customer",
          properties,
          orderCount: customer?.orderCount ?? 0,
          totalSpend: customer?.totalSpend ?? 0,
          averageOrderValue: customer?.averageOrderValue ?? 0,
          currencyCode: customer?.currencyCode ?? null,
          acceptsMarketing: customer?.acceptsMarketing ?? false,
          taxExempt: customer?.taxExempt ?? false,
          hasAccountTerms: customer?.hasAccountTerms ?? false,
          isFlagged: customer?.isFlagged ?? false,
          isAnonymized: customer?.isAnonymized ?? false,
          tags: customer?.tags ?? [],
          segments: (customer?.segments ?? []).map((s) => s.name),
        },
      };
    }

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
