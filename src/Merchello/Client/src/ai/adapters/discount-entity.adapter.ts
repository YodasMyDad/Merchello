import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_DISCOUNTS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { DiscountDetailDto } from "@discounts/types/discount.types.js";
import type { MerchelloFieldChangeResult } from "@shared/types/workspace-ai-bridge.types.js";
import type {
  UaiEntityAdapterApi,
  UaiPersistResult,
  UaiSerializedEntity,
  UaiSerializedProperty,
  UaiValueChange,
  UaiValueChangeResult,
} from "@ai/types/uai-entity-adapter.types.js";

interface DiscountWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getIsNew?(): boolean;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveDiscount?(): boolean;
  getData?(): DiscountDetailDto | undefined;
  applyFieldChange?(path: string, value: unknown): Promise<MerchelloFieldChangeResult>;
  requestSubmit?(): Promise<void>;
}

/**
 * Umbraco.AI entity adapter for Merchello discounts.
 * Supports contextual reading, staged edits (name, description, code, value, feedPromotionName), and save.
 */
export class MerchelloDiscountAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_DISCOUNTS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as DiscountWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_DISCOUNTS_ENTITY_TYPE &&
      typeof ctx?.hasActiveDiscount === "function" &&
      ctx.hasActiveDiscount() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as DiscountWorkspaceContextLike | undefined;
    return ctx?.getName?.() || "Untitled Discount";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as DiscountWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-tag";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as DiscountWorkspaceContextLike;
    const discount = ctx.getData?.();
    const isNew = ctx.getIsNew?.() === true;
    const unique = isNew ? "new" : (discount?.id || ctx.getUnique?.() || "new");
    const name = this.getName(ctx);

    const properties: UaiSerializedProperty[] = [
      { alias: "name", label: "Discount Name", editorAlias: "Umbraco.TextBox", value: discount?.name ?? "", culture: null, segment: null },
      { alias: "description", label: "Description", editorAlias: "Umbraco.TextArea", value: discount?.description ?? "", culture: null, segment: null },
      { alias: "code", label: "Discount Code", editorAlias: "Umbraco.TextBox", value: discount?.code ?? "", culture: null, segment: null },
      { alias: "value", label: "Discount Value", editorAlias: "Umbraco.Decimal", value: discount?.value ?? 0, culture: null, segment: null },
      { alias: "feedPromotionName", label: "Feed Promotion Name", editorAlias: "Umbraco.TextBox", value: discount?.feedPromotionName ?? "", culture: null, segment: null },
    ];

    return {
      entityType: MERCHELLO_DISCOUNTS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        contentType: "merchello-discount",
        properties,
        category: discount?.category ?? null,
        method: discount?.method ?? null,
        valueType: discount?.valueType ?? null,
        formattedValue: discount?.formattedValue ?? null,
        status: discount?.statusLabel ?? discount?.status ?? null,
        startsAt: discount?.startsAt ?? null,
        endsAt: discount?.endsAt ?? null,
        currentUsageCount: discount?.currentUsageCount ?? 0,
        totalUsageLimit: discount?.totalUsageLimit ?? null,
        targetRulesCount: discount?.targetRules?.length ?? 0,
        eligibilityRulesCount: discount?.eligibilityRules?.length ?? 0,
      },
    };
  }

  async applyValueChange(workspaceContext: unknown, change: UaiValueChange): Promise<UaiValueChangeResult> {
    const ctx = workspaceContext as DiscountWorkspaceContextLike | undefined;
    if (typeof ctx?.applyFieldChange !== "function") {
      return { success: false, error: "Discount workspace does not support staged edits." };
    }
    return await ctx.applyFieldChange(change.path, change.value);
  }

  async save(workspaceContext: unknown): Promise<UaiPersistResult> {
    const ctx = workspaceContext as DiscountWorkspaceContextLike | undefined;
    if (typeof ctx?.requestSubmit !== "function") {
      return { success: false, error: "Discount workspace does not support save." };
    }
    try {
      await ctx.requestSubmit();
      return { success: true };
    } catch (error) {
      return {
        success: false,
        error: error instanceof Error ? error.message : "Failed to save discount.",
      };
    }
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloDiscountAiEntityAdapter as api };
export default MerchelloDiscountAiEntityAdapter;
