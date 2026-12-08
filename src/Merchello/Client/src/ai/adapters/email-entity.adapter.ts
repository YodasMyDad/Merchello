import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_EMAILS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { EmailConfigurationDetailDto } from "@email/types/email.types.js";
import type { MerchelloFieldChangeResult } from "@shared/types/workspace-ai-bridge.types.js";
import type {
  UaiEntityAdapterApi,
  UaiPersistResult,
  UaiSerializedEntity,
  UaiSerializedProperty,
  UaiValueChange,
  UaiValueChangeResult,
} from "@ai/types/uai-entity-adapter.types.js";

interface EmailWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getIsNew?(): boolean;
  getName?(): string;
  name?: Observable<string | undefined>;
  hasActiveEmail?(): boolean;
  getData?(): EmailConfigurationDetailDto | undefined;
  applyFieldChange?(path: string, value: unknown): Promise<MerchelloFieldChangeResult>;
  requestSubmit?(): Promise<void>;
}

/**
 * Umbraco.AI entity adapter for Merchello email configurations.
 * Supports contextual reading, staged edits (name, subjectExpression, description), and save.
 */
export class MerchelloEmailAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_EMAILS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as EmailWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_EMAILS_ENTITY_TYPE &&
      typeof ctx?.hasActiveEmail === "function" &&
      ctx.hasActiveEmail() === true
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as EmailWorkspaceContextLike | undefined;
    return ctx?.getName?.() || "Untitled Email";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as EmailWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-message";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as EmailWorkspaceContextLike;
    const email = ctx.getData?.();
    const isNew = ctx.getIsNew?.() === true;
    const unique = isNew ? "new" : (email?.id || ctx.getUnique?.() || "new");
    const name = this.getName(ctx);

    const properties: UaiSerializedProperty[] = [
      { alias: "name", label: "Name", editorAlias: "Umbraco.TextBox", value: email?.name ?? "", culture: null, segment: null },
      { alias: "subjectExpression", label: "Subject", editorAlias: "Umbraco.TextBox", value: email?.subjectExpression ?? "", culture: null, segment: null },
      { alias: "description", label: "Description", editorAlias: "Umbraco.TextArea", value: email?.description ?? "", culture: null, segment: null },
      { alias: "toExpression", label: "To", editorAlias: "Umbraco.TextBox", value: email?.toExpression ?? "", culture: null, segment: null },
      { alias: "ccExpression", label: "CC", editorAlias: "Umbraco.TextBox", value: email?.ccExpression ?? "", culture: null, segment: null },
      { alias: "bccExpression", label: "BCC", editorAlias: "Umbraco.TextBox", value: email?.bccExpression ?? "", culture: null, segment: null },
      { alias: "fromExpression", label: "From", editorAlias: "Umbraco.TextBox", value: email?.fromExpression ?? "", culture: null, segment: null },
      { alias: "replyToExpression", label: "Reply-To", editorAlias: "Umbraco.TextBox", value: email?.replyToExpression ?? "", culture: null, segment: null },
    ];

    return {
      entityType: MERCHELLO_EMAILS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        contentType: "merchello-email",
        properties,
        topic: email?.topic ?? null,
        topicDisplayName: email?.topicDisplayName ?? null,
        templatePath: email?.templatePath ?? null,
        attachmentAliases: email?.attachmentAliases ?? [],
        enabled: email?.enabled ?? false,
        totalSent: email?.totalSent ?? 0,
        totalFailed: email?.totalFailed ?? 0,
      },
    };
  }

  async applyValueChange(workspaceContext: unknown, change: UaiValueChange): Promise<UaiValueChangeResult> {
    const ctx = workspaceContext as EmailWorkspaceContextLike | undefined;
    if (typeof ctx?.applyFieldChange !== "function") {
      return { success: false, error: "Email workspace does not support staged edits." };
    }
    return await ctx.applyFieldChange(change.path, change.value);
  }

  async save(workspaceContext: unknown): Promise<UaiPersistResult> {
    const ctx = workspaceContext as EmailWorkspaceContextLike | undefined;
    if (typeof ctx?.requestSubmit !== "function") {
      return { success: false, error: "Email workspace does not support save." };
    }
    try {
      await ctx.requestSubmit();
      return { success: true };
    } catch (error) {
      return {
        success: false,
        error: error instanceof Error ? error.message : "Failed to save email configuration.",
      };
    }
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloEmailAiEntityAdapter as api };
export default MerchelloEmailAiEntityAdapter;
