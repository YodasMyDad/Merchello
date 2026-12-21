import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import { UmbContextToken } from "@umbraco-cms/backoffice/context-api";
import { UmbEntityContext } from "@umbraco-cms/backoffice/entity";
import type { UmbRoutableWorkspaceContext, UmbWorkspaceContext } from "@umbraco-cms/backoffice/workspace";
import {
  UMB_WORKSPACE_CONTEXT,
  UmbWorkspaceRouteManager,
} from "@umbraco-cms/backoffice/workspace";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UmbObjectState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import { MERCHELLO_EMAILS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MerchelloTreeExpansionController } from "@tree/services/tree-expansion.controller.js";
import type { EmailConfigurationDetailDto } from "@email/types/email.types.js";
import type {
  MerchelloFieldChangeHandler,
  MerchelloFieldChangeResult,
  MerchelloSaveHandler,
} from "@shared/types/workspace-ai-bridge.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export const MERCHELLO_EMAILS_WORKSPACE_ALIAS = "Merchello.Emails.Workspace";

/**
 * Workspace context for emails - handles both list and email editor views.
 * Propagates reactive entity identity and live edit hooks for Umbraco and Umbraco.AI.
 */
export class MerchelloEmailsWorkspaceContext
  extends UmbContextBase
  implements UmbRoutableWorkspaceContext
{
  readonly workspaceAlias = MERCHELLO_EMAILS_WORKSPACE_ALIAS;
  readonly routes: UmbWorkspaceRouteManager;

  #entityContext = new UmbEntityContext(this);

  #unique = new UmbStringState<string | undefined>(undefined);
  readonly unique = this.#unique.asObservable();

  #name = new UmbStringState<string | undefined>(undefined);
  readonly name = this.#name.asObservable();

  // Email configuration state
  #emailId?: string;
  #isNew = false;
  #draftEmail?: Partial<EmailConfigurationDetailDto>;
  #fieldChangeHandler?: MerchelloFieldChangeHandler;
  #saveHandler?: MerchelloSaveHandler;

  #email = new UmbObjectState<EmailConfigurationDetailDto | undefined>(undefined);
  readonly email = this.#email.asObservable();
  #isLoading = new UmbObjectState<boolean>(false);
  readonly isLoading = this.#isLoading.asObservable();
  #loadError = new UmbObjectState<string | null>(null);
  readonly loadError = this.#loadError.asObservable();

  constructor(host: UmbControllerHost) {
    super(host, UMB_WORKSPACE_CONTEXT.toString());

    this.#entityContext.setEntityType(MERCHELLO_EMAILS_ENTITY_TYPE);
    this.#entityContext.setUnique("emails");
    new MerchelloTreeExpansionController(this, MERCHELLO_EMAILS_ENTITY_TYPE, "emails");

    this.routes = new UmbWorkspaceRouteManager(host);

    // Routes ordered by specificity (most specific first)
    // All routes nested under "edit/emails" so tree item path matching works
    this.routes.setRoutes([
      // Create email route
      {
        path: "edit/emails/create",
        component: () => import("@email/components/email-editor.element.js"),
        setup: () => {
          this.#isNew = true;
          this.#emailId = undefined;
          this.#draftEmail = undefined;
          this.#isLoading.setValue(false);
          this.#loadError.setValue(null);
          const empty = this._createEmptyEmail();
          this.#email.setValue(empty);
          this.#name.setValue(
            lookupLocalizedTerm("merchelloEmail_newEmailConfiguration") ?? "New Email Configuration",
          );
          this.#entityContext.setUnique(null);
          this.#unique.setValue("new");
        },
      },
      // Email detail/edit route
      {
        path: "edit/emails/:id",
        component: () => import("@email/components/email-editor.element.js"),
        setup: (_component, info) => {
          this.#isNew = false;
          const id = info.match.params.id;
          this.#setActiveIdentity(id);
          this.loadEmail(id);
        },
      },
      // Emails list route
      {
        path: "edit/emails",
        component: () => import("@email/components/email-workspace-editor.element.js"),
        setup: () => {
          // Reset email state when viewing list
          this.#emailId = undefined;
          this.#email.setValue(undefined);
          this.#draftEmail = undefined;
          this.#isNew = false;
          this.#name.setValue(undefined);
          this.#isLoading.setValue(false);
          this.#loadError.setValue(null);
          this.#entityContext.setUnique("emails");
          this.#unique.setValue(undefined);
        },
      },
      // Default redirect
      {
        path: "",
        redirectTo: "edit/emails",
      },
    ]);
  }

  getEntityType(): string {
    return MERCHELLO_EMAILS_ENTITY_TYPE;
  }

  getUnique(): string | undefined {
    if (this.#emailId) return this.#emailId;
    if (this.#isNew) return "new";
    return "emails";
  }

  get isNew(): boolean {
    return this.#isNew;
  }

  getIsNew(): boolean {
    return this.#isNew;
  }

  getName(): string {
    const fallbackName = this.#isNew
      ? (lookupLocalizedTerm("merchelloEmail_newEmail") ?? "New Email")
      : (lookupLocalizedTerm("merchelloEmail_untitledEmail") ?? "Untitled Email");
    return this.#draftEmail?.name || this.#email.getValue()?.name || fallbackName;
  }

  hasActiveEmail(): boolean {
    return this.#isNew || Boolean(this.#email.getValue());
  }

  getData(): EmailConfigurationDetailDto | undefined {
    const base = this.#email.getValue();
    if (!base && !this.#draftEmail) return undefined;
    return {
      ...(base ?? this._createEmptyEmail()),
      ...(this.#draftEmail ?? {}),
    };
  }

  syncDraft(emailDraft: Partial<EmailConfigurationDetailDto>): void {
    this.#draftEmail = { ...emailDraft };
    if (typeof emailDraft.name === "string") {
      const fallbackName = this.#isNew
        ? (lookupLocalizedTerm("merchelloEmail_newEmail") ?? "New Email")
        : (lookupLocalizedTerm("merchelloEmail_untitledEmail") ?? "Untitled Email");
      this.#name.setValue(emailDraft.name || fallbackName);
    }
  }

  registerEditorBridge(fieldHandler: MerchelloFieldChangeHandler, saveHandler: MerchelloSaveHandler): void {
    this.#fieldChangeHandler = fieldHandler;
    this.#saveHandler = saveHandler;
  }

  unregisterEditorBridge(): void {
    this.#fieldChangeHandler = undefined;
    this.#saveHandler = undefined;
  }

  async applyFieldChange(path: string, value: unknown): Promise<MerchelloFieldChangeResult> {
    if (this.#fieldChangeHandler) {
      return await this.#fieldChangeHandler(path, value);
    }

    const current = this.getData();
    if (!current) {
      return {
        success: false,
        error:
          lookupLocalizedTerm("merchelloEmail_noActiveEmailConfig") ??
          "No email configuration is currently open.",
      };
    }

    if (
      path === "name" ||
      path === "subjectExpression" ||
      path === "description" ||
      path === "toExpression" ||
      path === "fromExpression" ||
      path === "replyToExpression" ||
      path === "ccExpression" ||
      path === "bccExpression" ||
      path === "headingExpression" ||
      path === "bodyContent" ||
      path === "ctaLabelExpression" ||
      path === "ctaUrlExpression" ||
      path === "footerCopyExpression"
    ) {
      const updated = { ...current, [path]: typeof value === "string" ? value : null };
      this.#email.setValue(updated);
      this.#draftEmail = updated;
      if (path === "name") {
        this.#name.setValue(
          updated.name || (lookupLocalizedTerm("merchelloEmail_untitledEmail") ?? "Untitled Email"),
        );
      }
      return { success: true };
    }

    if (
      path === "enabled" ||
      path === "useCustomCopy" ||
      path === "includeOrderSummary"
    ) {
      const updated = { ...current, [path]: Boolean(value) };
      this.#email.setValue(updated);
      this.#draftEmail = updated;
      return { success: true };
    }

    return {
      success: false,
      error:
        lookupLocalizedTerm("merchelloEmail_unsupportedEmailField", path) ??
        `Unsupported email field "${path}".`,
    };
  }

  async requestSubmit(): Promise<void> {
    if (!this.#saveHandler) {
      throw new Error(
        lookupLocalizedTerm("merchelloEmail_editorNotMounted") ??
          "Email editor is not mounted and cannot be saved.",
      );
    }
    await this.#saveHandler();
  }

  // Email loading and management

  async loadEmail(unique: string): Promise<void> {
    this.#setActiveIdentity(unique);
    this.#isLoading.setValue(true);
    this.#loadError.setValue(null);
    this.#draftEmail = undefined;
    this.#email.setValue(undefined);

    const { data, error } = await MerchelloApi.getEmailConfiguration(unique);
    if (error || !data) {
      this.#loadError.setValue(
        error?.message ??
          (lookupLocalizedTerm("merchelloEmail_notFoundPeriod") ?? "Email configuration not found."),
      );
      this.#isLoading.setValue(false);
      return;
    }

    this.#email.setValue(data);
    this.#name.setValue(
      data.name || (lookupLocalizedTerm("merchelloEmail_untitledEmail") ?? "Untitled Email"),
    );
    this.#isLoading.setValue(false);
  }

  async reloadEmail(): Promise<void> {
    if (this.#emailId) {
      await this.loadEmail(this.#emailId);
    }
  }

  updateEmail(email: EmailConfigurationDetailDto): void {
    this.#email.setValue(email);
    this.#draftEmail = { ...email };
    this.#name.setValue(
      email.name || (lookupLocalizedTerm("merchelloEmail_untitledEmail") ?? "Untitled Email"),
    );
    this.#isLoading.setValue(false);
    this.#loadError.setValue(null);
    if (email.id && (this.#isNew || this.#emailId !== email.id)) {
      this.#isNew = false;
      this.#setActiveIdentity(email.id);
    }
  }

  #setActiveIdentity(id: string): void {
    this.#emailId = id;
    this.#entityContext.setUnique(id);
    this.#unique.setValue(id);
  }

  private _createEmptyEmail(): EmailConfigurationDetailDto {
    return {
      id: "",
      name: "",
      topic: "",
      topicDisplayName: null,
      topicCategory: null,
      enabled: true,
      templatePath: "",
      toExpression: "",
      subjectExpression: "",
      ccExpression: null,
      bccExpression: null,
      fromExpression: null,
      replyToExpression: null,
      description: null,
      attachmentAliases: [],
      useCustomCopy: false,
      headingExpression: null,
      bodyContent: null,
      ctaLabelExpression: null,
      ctaUrlExpression: null,
      footerCopyExpression: null,
      includeOrderSummary: true,
      dateCreated: new Date().toISOString(),
      dateModified: new Date().toISOString(),
      totalSent: 0,
      totalFailed: 0,
      lastSentUtc: null,
    };
  }
}

export const MERCHELLO_EMAILS_WORKSPACE_CONTEXT = new UmbContextToken<
  UmbWorkspaceContext,
  MerchelloEmailsWorkspaceContext
>(
  "UmbWorkspaceContext",
  undefined,
  (context): context is MerchelloEmailsWorkspaceContext =>
    context.getEntityType?.() === MERCHELLO_EMAILS_ENTITY_TYPE,
);

export { MerchelloEmailsWorkspaceContext as api };
