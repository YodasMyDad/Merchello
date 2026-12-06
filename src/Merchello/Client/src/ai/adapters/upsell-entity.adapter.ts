import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_UPSELLS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { UpsellDetailDto } from "@upsells/types/upsell.types.js";
import type { MerchelloFieldChangeResult } from "@shared/types/workspace-ai-bridge.types.js";
import type {
  UaiEntityAdapterApi,
  UaiPersistResult,
  UaiSerializedEntity,
  UaiSerializedProperty,
  UaiValueChange,
  UaiValueChangeResult,
} from "@ai/types/uai-entity-adapter.types.js";

interface UpsellWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getIsNew?(): boolean;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveUpsell?(): boolean;
  getData?(): UpsellDetailDto | undefined;
  applyFieldChange?(path: string, value: unknown): Promise<MerchelloFieldChangeResult>;
  requestSubmit?(): Promise<void>;
}

/**
 * Umbraco.AI entity adapter for Merchello upsell rules.
 * Supports contextual reading, staged copy edits (name, heading, message, description), and save.
 */
export class MerchelloUpsellAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_UPSELLS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as UpsellWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_UPSELLS_ENTITY_TYPE &&
      typeof ctx?.hasActiveUpsell === "function" &&
      ctx.hasActiveUpsell() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as UpsellWorkspaceContextLike | undefined;
    return ctx?.getName?.() || "Untitled Upsell";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as UpsellWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-chart-curve";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as UpsellWorkspaceContextLike;
    const upsell = ctx.getData?.();
    const isNew = ctx.getIsNew?.() === true;
    const unique = isNew ? "new" : (upsell?.id || ctx.getUnique?.() || "new");
    const name = this.getName(ctx);

    const properties: UaiSerializedProperty[] = [
      { alias: "name", label: "Name", editorAlias: "Umbraco.TextBox", value: upsell?.name ?? "", culture: null, segment: null },
      { alias: "heading", label: "Heading", editorAlias: "Umbraco.TextBox", value: upsell?.heading ?? "", culture: null, segment: null },
      { alias: "message", label: "Message", editorAlias: "Umbraco.TextArea", value: upsell?.message ?? "", culture: null, segment: null },
      { alias: "description", label: "Internal Description", editorAlias: "Umbraco.TextArea", value: upsell?.description ?? "", culture: null, segment: null },
    ];

    return {
      entityType: MERCHELLO_UPSELLS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        contentType: "merchello-upsell",
        properties,
        status: upsell?.statusLabel ?? upsell?.status ?? null,
        displayLocation: upsell?.displayLocation ?? null,
        checkoutMode: upsell?.checkoutMode ?? null,
        maxProducts: upsell?.maxProducts ?? 4,
        triggerRulesCount: upsell?.triggerRules?.length ?? 0,
        recommendationRulesCount: upsell?.recommendationRules?.length ?? 0,
        eligibilityRulesCount: upsell?.eligibilityRules?.length ?? 0,
      },
    };
  }

  async applyValueChange(workspaceContext: unknown, change: UaiValueChange): Promise<UaiValueChangeResult> {
    const ctx = workspaceContext as UpsellWorkspaceContextLike | undefined;
    if (typeof ctx?.applyFieldChange !== "function") {
      return { success: false, error: "Upsell workspace does not support staged edits." };
    }
    return await ctx.applyFieldChange(change.path, change.value);
  }

  async save(workspaceContext: unknown): Promise<UaiPersistResult> {
    const ctx = workspaceContext as UpsellWorkspaceContextLike | undefined;
    if (typeof ctx?.requestSubmit !== "function") {
      return { success: false, error: "Upsell workspace does not support save." };
    }
    try {
      await ctx.requestSubmit();
      return { success: true };
    } catch (error) {
      return {
        success: false,
        error: error instanceof Error ? error.message : "Failed to save upsell.",
      };
    }
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloUpsellAiEntityAdapter as api };
export default MerchelloUpsellAiEntityAdapter;
