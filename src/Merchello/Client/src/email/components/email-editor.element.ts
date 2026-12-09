import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbRoute, UmbRouterSlotInitEvent, UmbRouterSlotChangeEvent } from "@umbraco-cms/backoffice/router";
import type {
  EmailConfigurationDetailDto,
  EmailTopicCategoryDto,
  EmailTemplateDto,
  TokenInfoDto,
  CreateEmailConfigurationDto,
  UpdateEmailConfigurationDto,
  EmailAttachmentDto,
  EmailDeliveryDto,
  PreviewEmailDraftDto,
} from "@email/types/email.types.js";
import type { MerchelloEmailsWorkspaceContext } from "@email/contexts/email-workspace.context.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { navigateToEmailDetail, getEmailsListHref } from "@shared/utils/navigation.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MERCHELLO_EMAIL_PREVIEW_MODAL } from "@email/modals/email-preview-modal.token.js";
import { MERCHELLO_EMAIL_DELIVERY_DETAIL_MODAL } from "@email/modals/email-delivery-detail-modal.token.js";
import "@email/components/token-autocomplete.element.js";
import "@shared/components/merchello-status-badge.element.js";
import "@shared/components/pagination.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";

function stubComponent(): HTMLElement {
  return document.createElement("div");
}

@customElement("merchello-email-editor")
export class MerchelloEmailEditorElement extends UmbElementMixin(LitElement) {
  @state() private _email: EmailConfigurationDetailDto | undefined;
  @state() private _formData: Partial<EmailConfigurationDetailDto> = {};
  @state() private _topicCategories: EmailTopicCategoryDto[] = [];
  @state() private _templates: EmailTemplateDto[] = [];
  @state() private _availableTokens: TokenInfoDto[] = [];
  @state() private _availableAttachments: EmailAttachmentDto[] = [];
  @state() private _deliveries: EmailDeliveryDto[] = [];
  @state() private _isLoadingDeliveries = false;
  @state() private _deliveriesError: string | null = null;
  @state() private _deliveriesPage = 1;
  @state() private _deliveriesTotalPages = 0;
  @state() private _deliveriesTotalItems = 0;
  @state() private _deliveriesStatusFilter = "";
  @state() private _retryingDeliveryId: string | null = null;
  @state() private _isSaving = false;
  @state() private _isDirty = false;
  @state() private _isLoadingMetadata = true;
  @state() private _activePath = "tab/details";
  @state() private _routerPath = "";
  @state() private _fieldErrors: Record<string, string> = {};
  @state() private _isNew = true;
  @state() private _testEmailRecipient = "";
  @state() private _isSendingTest = false;
  @state() private _workspaceIsLoading = false;
  @state() private _workspaceError: string | null = null;
  @state() private _metadataError: string | null = null;
  @state() private _topicDataError: string | null = null;
  @state() private _isSimpleMode = isSimpleMode();
  @state() private _showTokenHelper = false;

  #workspaceContext?: MerchelloEmailsWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #unsubscribeStoreSettings?: () => void;
  #isConnected = false;
  #topicDataRequestId = 0;
  #deliveriesRequestId = 0;

  private _routes: UmbRoute[] = [
    { path: "tab/details", component: stubComponent },
    { path: "tab/advanced", component: stubComponent },
    { path: "tab/deliveries", component: stubComponent },
    { path: "", redirectTo: "tab/details" },
    { path: "**", redirectTo: "tab/details" },
  ];

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () =>
        !this._isSaving &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite),
    });
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloEmailsWorkspaceContext;
      if (!this.#workspaceContext) return;
      this.#workspaceContext.registerEditorBridge(
        (path, value) => this._applyAiFieldChange(path, value),
        () => this._handleWorkspaceSubmit(),
      );
      this._isNew = this.#workspaceContext.isNew;
      this.observe(this.#workspaceContext.email, (email) => {
        this._email = email;
        this._isNew = this.#workspaceContext?.isNew ?? true;
        this._isDirty = false;
        if (email) {
          this._formData = { ...email };
          if (email.topic) {
            void this._loadTokensForTopic(email.topic);
          }
          if (!this._isNew && email.id && this._activePath.includes("tab/deliveries")) {
            void this._loadDeliveries();
          }
        }
      }, "_email");
      this.observe(this.#workspaceContext.isLoading, (isLoading) => {
        this._workspaceIsLoading = isLoading ?? false;
      }, "_workspaceIsLoading");
      this.observe(this.#workspaceContext.loadError, (error) => {
        this._workspaceError = error ?? null;
      }, "_workspaceError");
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._isSimpleMode = settings.isSimpleMode;
    });
    void this._loadMetadata();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    this.#workspaceContext?.unregisterEditorBridge();
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("_formData")) {
      this.#workspaceContext?.syncDraft(this._formData);
    }
  }

  private _markDirty(): void {
    this._isDirty = true;
  }

  private _applyAiFieldChange(path: string, value: unknown): { success: boolean; error?: string } {
    const normalized = path.trim();
    switch (normalized) {
      case "name":
      case "subjectExpression":
      case "toExpression":
        this._formData = { ...this._formData, [normalized]: typeof value === "string" ? value : "" };
        this._markDirty();
        return { success: true };
      case "description":
      case "fromExpression":
      case "replyToExpression":
      case "ccExpression":
      case "bccExpression":
        this._formData = { ...this._formData, [normalized]: typeof value === "string" ? value : null };
        this._markDirty();
        return { success: true };
      case "enabled":
        this._formData = { ...this._formData, enabled: Boolean(value) };
        this._markDirty();
        return { success: true };
      default:
        return { success: false, error: `Unsupported email field "${normalized}".` };
    }
  }

  private async _handleWorkspaceSubmit(): Promise<void> {
    if (!this._validate()) {
      const errors = Object.values(this._fieldErrors).filter(Boolean);
      throw new Error(errors.join("; ") || "Email validation failed.");
    }
    await this._handleSave();
  }

  private async _loadMetadata(): Promise<void> {
    this._isLoadingMetadata = true;
    this._metadataError = null;

    const [categoriesResult, templatesResult] = await Promise.all([
      MerchelloApi.getEmailTopicsGrouped(),
      MerchelloApi.getEmailTemplates(),
    ]);
    if (!this.#isConnected) return;

    this._topicCategories = categoriesResult.data ?? [];
    this._templates = templatesResult.data ?? [];

    const metadataErrors = [categoriesResult.error?.message, templatesResult.error?.message]
      .filter((message): message is string => Boolean(message));
    if (metadataErrors.length > 0) {
      this._metadataError = metadataErrors.join(" ");
    }

    this._isLoadingMetadata = false;
  }

  private async _loadTokensForTopic(topic: string): Promise<void> {
    const requestId = ++this.#topicDataRequestId;
    this._topicDataError = null;
    const [tokensResult, attachmentsResult] = await Promise.all([
      MerchelloApi.getTopicTokens(topic),
      MerchelloApi.getTopicAttachments(topic),
    ]);
    if (!this.#isConnected || requestId !== this.#topicDataRequestId) return;

    this._availableTokens = tokensResult.data ?? [];
    this._availableAttachments = attachmentsResult.data ?? [];

    const topicDataErrors = [tokensResult.error?.message, attachmentsResult.error?.message]
      .filter((message): message is string => Boolean(message));
    if (topicDataErrors.length > 0) {
      this._topicDataError = topicDataErrors.join(" ");
    }
  }

  private async _loadDeliveries(): Promise<void> {
    if (this._isNew || !this._email?.id) return;

    const requestId = ++this.#deliveriesRequestId;
    this._isLoadingDeliveries = true;
    this._deliveriesError = null;

    const statusNum = this._deliveriesStatusFilter !== "" ? Number(this._deliveriesStatusFilter) : undefined;
    const { data, error } = await MerchelloApi.getEmailDeliveries(this._email.id, {
      status: Number.isFinite(statusNum) ? statusNum : undefined,
      page: this._deliveriesPage,
      pageSize: 20,
    });

    if (!this.#isConnected || requestId !== this.#deliveriesRequestId) return;
    this._isLoadingDeliveries = false;

    if (error) {
      this._deliveriesError = error.message;
      this._deliveries = [];
      return;
    }

    this._deliveries = data?.items ?? [];
    this._deliveriesTotalItems = data?.totalItems ?? 0;
    this._deliveriesTotalPages = data?.totalPages ?? 0;
  }

  private _handleNameChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._formData = { ...this._formData, name: input.value };
    this._markDirty();
    this._clearFieldError("name");
  }

  private _handleDescriptionChange(e: Event): void {
    const textarea = e.target as HTMLTextAreaElement;
    this._formData = { ...this._formData, description: textarea.value || null };
    this._markDirty();
  }

  private _handleTopicChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    const topic = select.value;
    this._formData = { ...this._formData, topic, attachmentAliases: [] };
    this._markDirty();
    this._clearFieldError("topic");
    if (topic) {
      void this._loadTokensForTopic(topic);
    } else {
      this.#topicDataRequestId++;
      this._availableTokens = [];
      this._availableAttachments = [];
      this._topicDataError = null;
    }
  }

  private _handleAttachmentToggle(alias: string, checked: boolean): void {
    const currentAliases = this._formData.attachmentAliases || [];
    if (checked) {
      this._formData = {
        ...this._formData,
        attachmentAliases: [...currentAliases, alias],
      };
    } else {
      this._formData = {
        ...this._formData,
        attachmentAliases: currentAliases.filter((a) => a !== alias),
      };
    }
    this._markDirty();
  }

  private _handleTemplateChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    this._formData = { ...this._formData, templatePath: select.value };
    this._markDirty();
    this._clearFieldError("templatePath");
  }

  private _handleToExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, toExpression: e.detail.value };
    this._markDirty();
    this._clearFieldError("toExpression");
  }

  private _handleSubjectExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, subjectExpression: e.detail.value };
    this._markDirty();
    this._clearFieldError("subjectExpression");
  }

  private _handleFromExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, fromExpression: e.detail.value || null };
    this._markDirty();
  }

  private _handleReplyToExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, replyToExpression: e.detail.value || null };
    this._markDirty();
  }

  private _handleCcExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, ccExpression: e.detail.value || null };
    this._markDirty();
  }

  private _handleBccExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, bccExpression: e.detail.value || null };
    this._markDirty();
  }

  private _handleEnabledChange(e: Event): void {
    const toggle = e.target as HTMLInputElement;
    this._formData = { ...this._formData, enabled: toggle.checked };
    this._markDirty();
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath ?? "";
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
    if (this._activePath.includes("tab/deliveries") && !this._isNew && this._email?.id) {
      void this._loadDeliveries();
    }
  }

  private _clearFieldError(field: string): void {
    if (this._fieldErrors[field]) {
      const { [field]: _, ...rest } = this._fieldErrors;
      this._fieldErrors = rest;
    }
  }

  private _validate(): boolean {
    const errors: Record<string, string> = {};

    if (!this._formData.name?.trim()) {
      errors.name = "Name is required";
    }
    if (!this._formData.topic) {
      errors.topic = "Topic is required";
    }
    if (!this._formData.templatePath) {
      errors.templatePath = "Template is required";
    }
    if (!this._formData.toExpression?.trim()) {
      errors.toExpression = "To expression is required";
    }
    if (!this._formData.subjectExpression?.trim()) {
      errors.subjectExpression = "Subject expression is required";
    }

    this._fieldErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;

    if (!this._validate()) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation error", message: "Please fix the errors before saving." },
      });
      return;
    }

    this._isSaving = true;

    try {
      if (this._isNew) {
        const createDto: CreateEmailConfigurationDto = {
          name: this._formData.name!,
          topic: this._formData.topic!,
          templatePath: this._formData.templatePath!,
          toExpression: this._formData.toExpression!,
          subjectExpression: this._formData.subjectExpression!,
          enabled: this._formData.enabled ?? true,
          ccExpression: this._formData.ccExpression,
          bccExpression: this._formData.bccExpression,
          fromExpression: this._formData.fromExpression,
          replyToExpression: this._formData.replyToExpression,
          description: this._formData.description,
          attachmentAliases: this._formData.attachmentAliases || [],
        };

        const { data, error } = await MerchelloApi.createEmailConfiguration(createDto);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: { headline: "Create failed", message: error.message },
          });
          return;
        }

        if (data) {
          this._isDirty = false;
          const { data: detail } = await MerchelloApi.getEmailConfiguration(data.id);
          if (!this.#isConnected) return;
          if (detail) {
            this.#workspaceContext?.updateEmail(detail);
          }
          this.#notificationContext?.peek("positive", {
            data: { headline: "Email created", message: `"${data.name}" has been created.` },
          });
          navigateToEmailDetail(data.id);
        }
      } else {
        const updateDto: UpdateEmailConfigurationDto = {
          name: this._formData.name!,
          topic: this._formData.topic!,
          templatePath: this._formData.templatePath!,
          toExpression: this._formData.toExpression!,
          subjectExpression: this._formData.subjectExpression!,
          enabled: this._formData.enabled ?? true,
          ccExpression: this._formData.ccExpression,
          bccExpression: this._formData.bccExpression,
          fromExpression: this._formData.fromExpression,
          replyToExpression: this._formData.replyToExpression,
          description: this._formData.description,
          attachmentAliases: this._formData.attachmentAliases || [],
        };

        const { data, error } = await MerchelloApi.updateEmailConfiguration(this._email!.id, updateDto);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: { headline: "Update failed", message: error.message },
          });
          return;
        }

        if (data) {
          this._isDirty = false;
          const { data: detail } = await MerchelloApi.getEmailConfiguration(data.id);
          if (!this.#isConnected) return;
          if (detail) {
            this.#workspaceContext?.updateEmail(detail);
          }
          this.#notificationContext?.peek("positive", {
            data: { headline: "Email saved", message: "Changes have been saved." },
          });
        }
      }
    } finally {
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  private _canPreview(): boolean {
    return Boolean(this._formData.topic && this._formData.templatePath);
  }

  private _handlePreview(): void {
    if (!this._canPreview()) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Cannot preview", message: "Select a topic and template first." },
      });
      return;
    }

    const useDraft = this._isNew || this._isDirty || !this._email?.id;
    const draft: PreviewEmailDraftDto | undefined = useDraft
      ? {
          topic: this._formData.topic!,
          templatePath: this._formData.templatePath!,
          toExpression: this._formData.toExpression || null,
          subjectExpression: this._formData.subjectExpression || null,
          ccExpression: this._formData.ccExpression || null,
          bccExpression: this._formData.bccExpression || null,
          fromExpression: this._formData.fromExpression || null,
          replyToExpression: this._formData.replyToExpression || null,
          attachmentAliases: this._formData.attachmentAliases || [],
        }
      : undefined;

    this.#modalManager?.open(this, MERCHELLO_EMAIL_PREVIEW_MODAL, {
      data: {
        configurationId: this._isNew ? undefined : this._email?.id,
        draft,
      },
    });
  }

  private async _handleSendTest(): Promise<void> {
    if (this._isSendingTest || !this._email?.id || !this._testEmailRecipient.trim()) return;

    this._isSendingTest = true;

    const { data, error } = await MerchelloApi.sendTestEmail(this._email.id, {
      recipient: this._testEmailRecipient.trim(),
    });

    if (!this.#isConnected) return;

    this._isSendingTest = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Test failed", message: error.message },
      });
      return;
    }

    if (data?.success) {
      this.#notificationContext?.peek("positive", {
        data: { headline: "Test sent", message: `Test email sent to ${data.recipient}` },
      });
      this._testEmailRecipient = "";
      if (this._activePath.includes("tab/deliveries")) {
        void this._loadDeliveries();
      }
    } else {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Test failed", message: data?.errorMessage || "Unknown error" },
      });
    }
  }

  private async _handleCopyToken(path: string): Promise<void> {
    const tokenText = `{{${path}}}`;
    try {
      await navigator.clipboard?.writeText(tokenText);
      this.#notificationContext?.peek("positive", {
        data: { headline: "Token copied", message: `Copied ${tokenText} to clipboard.` },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Copy unavailable", message: `Token: ${tokenText}` },
      });
    }
  }

  private async _handleOpenDelivery(delivery: EmailDeliveryDto): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_EMAIL_DELIVERY_DETAIL_MODAL, {
      data: { deliveryId: delivery.id },
    });

    const result = await modal?.onSubmit().catch(() => modal?.getValue());
    if (this.#isConnected && result?.retried) {
      void this._loadDeliveries();
    }
  }

  private async _handleRetryDelivery(e: Event, delivery: EmailDeliveryDto): Promise<void> {
    e.stopPropagation();
    if (this._retryingDeliveryId === delivery.id || !delivery.canRetry) return;

    this._retryingDeliveryId = delivery.id;
    const { error } = await MerchelloApi.retryEmailDelivery(delivery.id);
    if (!this.#isConnected) return;
    this._retryingDeliveryId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Retry failed", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Delivery queued", message: "Email delivery re-queued for sending." },
    });
    void this._loadDeliveries();
  }

  private _handleDeliveriesStatusChange(e: Event): void {
    this._deliveriesStatusFilter = (e.target as HTMLSelectElement).value;
    this._deliveriesPage = 1;
    void this._loadDeliveries();
  }

  private _handleDeliveriesPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._deliveriesPage = e.detail.page;
    void this._loadDeliveries();
  }

  private _getEmailsListHref(): string {
    return getEmailsListHref();
  }

  private _hasDetailsErrors(): boolean {
    return !!(
      this._fieldErrors.name ||
      this._fieldErrors.topic ||
      this._fieldErrors.templatePath ||
      this._fieldErrors.toExpression ||
      this._fieldErrors.subjectExpression
    );
  }

  private _getSelectedTemplateInfo(): EmailTemplateDto | undefined {
    if (!this._formData.templatePath) return undefined;
    return this._templates.find(
      (t) => t.path.toLowerCase() === this._formData.templatePath!.toLowerCase(),
    );
  }

  private _getTemplateMismatchWarning(): string | null {
    const topic = this._formData.topic;
    const template = this._getSelectedTemplateInfo();
    if (!topic || !template || template.compatibleTopics.length === 0) {
      return null;
    }

    const isCompatible = template.compatibleTopics.some(
      (t) => t.toLowerCase() === topic.toLowerCase(),
    );
    if (isCompatible) return null;

    return `Template "${template.path}" expects ${template.modelTypeName ?? "a different notification model"}, which does not match topic "${topic}". Preview before enabling.`;
  }

  private _formatTemplateLabel(template: EmailTemplateDto, isCompatible: boolean): string {
    const sourceBadge =
      template.source === "SiteOverride"
        ? "Site Override"
        : template.source === "BuiltIn"
          ? "Built-in"
          : "Custom";
    const compatPrefix = isCompatible ? "★ " : "";
    return `${compatPrefix}${template.displayName} (${sourceBadge})`;
  }

  private _renderMetadataWarning(): unknown {
    if (!this._metadataError) return nothing;

    return html`
      <div class="inline-warning" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._metadataError}</span>
        <uui-button look="secondary" label="Retry metadata load" @click=${() => void this._loadMetadata()}>
          Retry
        </uui-button>
      </div>
    `;
  }

  private _renderTopicDataWarning(): unknown {
    if (!this._topicDataError || !this._formData.topic) return nothing;

    return html`
      <div class="inline-warning" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._topicDataError}</span>
        <uui-button
          look="secondary"
          label="Retry topic data load"
          @click=${() => {
            if (this._formData.topic) void this._loadTokensForTopic(this._formData.topic);
          }}>
          Retry
        </uui-button>
      </div>
    `;
  }

  private _renderTabs(): unknown {
    return html`
      <uui-tab-group slot="header">
        <uui-tab
          label="Details"
          href="${this._routerPath}/tab/details"
          ?active=${this._activePath.includes("tab/details")}>
          Details
          ${this._hasDetailsErrors()
            ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>`
            : nothing}
        </uui-tab>
        <uui-tab
          label="Advanced"
          href="${this._routerPath}/tab/advanced"
          ?active=${this._activePath.includes("tab/advanced")}>
          Advanced
        </uui-tab>
        ${!this._isNew
          ? html`
              <uui-tab
                label="Deliveries"
                href="${this._routerPath}/tab/deliveries"
                ?active=${this._activePath.includes("tab/deliveries")}>
                Deliveries
                ${this._email && this._email.totalFailed > 0
                  ? html`<uui-badge slot="extra" color="danger">${this._email.totalFailed}</uui-badge>`
                  : nothing}
              </uui-tab>
            `
          : nothing}
      </uui-tab-group>
    `;
  }

  private _renderActiveTabContent(): unknown {
    if (this._activePath.includes("tab/advanced")) {
      return this._renderAdvancedTab();
    }
    if (this._activePath.includes("tab/deliveries") && !this._isNew) {
      return this._renderDeliveriesTab();
    }
    return this._renderDetailsTab();
  }

  private _renderTopicOptions(disabled: boolean): unknown {
    const options: Array<{ name: string; value: string; selected: boolean }> = [
      { name: "Select a topic...", value: "", selected: !this._formData.topic },
    ];

    for (const category of this._topicCategories) {
      if (this._isSimpleMode) {
        const normalized = category.category.toLowerCase();
        if (normalized === "fulfilment" || normalized === "fulfillment") {
          continue;
        }
      }
      for (const topic of category.topics) {
        options.push({
          name: `${category.category} - ${topic.displayName}`,
          value: topic.topic,
          selected: this._formData.topic === topic.topic,
        });
      }
    }

    return html`
      <uui-select label="Topic" ?disabled=${disabled} .options=${options} @change=${this._handleTopicChange}></uui-select>
    `;
  }

  private _renderTemplateOptions(disabled: boolean): unknown {
    const selectedTopic = this._formData.topic?.toLowerCase() ?? "";
    const compatible: EmailTemplateDto[] = [];
    const others: EmailTemplateDto[] = [];

    for (const template of this._templates) {
      const isMatch =
        selectedTopic.length > 0 &&
        template.compatibleTopics.some((t) => t.toLowerCase() === selectedTopic);
      if (isMatch) {
        compatible.push(template);
      } else {
        others.push(template);
      }
    }

    const options: Array<{ name: string; value: string; selected: boolean; group?: string }> = [
      { name: "Select a template...", value: "", selected: !this._formData.templatePath },
    ];

    for (const template of compatible) {
      options.push({
        name: this._formatTemplateLabel(template, true),
        value: template.path,
        selected: this._formData.templatePath === template.path,
        group: "Compatible Templates",
      });
    }

    for (const template of others) {
      options.push({
        name: this._formatTemplateLabel(template, false),
        value: template.path,
        selected: this._formData.templatePath === template.path,
        group: compatible.length > 0 ? "Other Templates" : undefined,
      });
    }

    // Preserve a manually configured/custom template path not currently in discovery list
    if (
      this._formData.templatePath &&
      !this._templates.some((t) => t.path === this._formData.templatePath)
    ) {
      options.push({
        name: `${this._formData.templatePath} (Not found)`,
        value: this._formData.templatePath,
        selected: true,
      });
    }

    return html`
      <uui-select label="Template" ?disabled=${disabled} .options=${options} @change=${this._handleTemplateChange}></uui-select>
    `;
  }

  private _renderDetailsTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const mismatchWarning = this._getTemplateMismatchWarning();

    return html`
      ${this._renderMetadataWarning()}
      ${this._renderTopicDataWarning()}
      ${mismatchWarning
        ? html`
            <div class="inline-warning" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${mismatchWarning}</span>
            </div>
          `
        : nothing}

      <uui-box headline="Email Configuration">
        <umb-property-layout label="Description" description="Optional description for this email">
          <uui-textarea
            slot="editor"
            label="Description"
            ?disabled=${!canWriteSettings}
            .value=${this._formData.description || ""}
            @input=${this._handleDescriptionChange}
            placeholder="Describe when this email is sent...">
          </uui-textarea>
        </umb-property-layout>

        <umb-property-layout label="Topic" description="The notification event that triggers this email" mandatory>
          <div slot="editor">
            ${this._renderTopicOptions(!canWriteSettings)}
            ${this._fieldErrors.topic
              ? html`<div class="field-error">${this._fieldErrors.topic}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Template"
          description="Built-in MJML templates are marked ★ when compatible with the selected topic. Override any template under /Views/Emails/."
          mandatory>
          <div slot="editor">
            ${this._renderTemplateOptions(!canWriteSettings)}
            ${this._fieldErrors.templatePath
              ? html`<div class="field-error">${this._fieldErrors.templatePath}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="To"
          description="Recipient email address expression. Type {{ for tokens or use {{token | fallback}}."
          mandatory>
          <div slot="editor">
            <merchello-token-autocomplete
              .value=${this._formData.toExpression || ""}
              .tokens=${this._availableTokens}
              ?disabled=${!canWriteSettings}
              label="To expression"
              placeholder="e.g., {{invoice.billingAddress.email}}"
              @value-changed=${this._handleToExpressionChange}>
            </merchello-token-autocomplete>
            ${this._fieldErrors.toExpression
              ? html`<div class="field-error">${this._fieldErrors.toExpression}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Subject"
          description="Email subject line expression. Type {{ for tokens or use {{token | fallback}}."
          mandatory>
          <div slot="editor">
            <merchello-token-autocomplete
              .value=${this._formData.subjectExpression || ""}
              .tokens=${this._availableTokens}
              ?disabled=${!canWriteSettings}
              label="Subject expression"
              placeholder="e.g., Order #{{invoice.invoiceNumber}} Confirmed"
              @value-changed=${this._handleSubjectExpressionChange}>
            </merchello-token-autocomplete>
            ${this._fieldErrors.subjectExpression
              ? html`<div class="field-error">${this._fieldErrors.subjectExpression}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout label="Enabled" description="Enable or disable this email">
          <uui-toggle
            slot="editor"
            label="Enabled"
            ?disabled=${!canWriteSettings}
            .checked=${this._formData.enabled ?? true}
            @change=${this._handleEnabledChange}>
            <uui-visually-hidden>Enabled</uui-visually-hidden>
          </uui-toggle>
        </umb-property-layout>
      </uui-box>

      ${this._availableTokens.length > 0
        ? html`
            <uui-box>
              <div class="token-helper-header" slot="header">
                <span>Available Tokens (${this._availableTokens.length})</span>
                <uui-button
                  compact
                  look="secondary"
                  label=${this._showTokenHelper ? "Hide tokens" : "Show tokens"}
                  @click=${() => { this._showTokenHelper = !this._showTokenHelper; }}>
                  ${this._showTokenHelper ? "Hide" : "Browse & Copy Tokens"}
                </uui-button>
              </div>
              ${this._showTokenHelper
                ? html`
                    <p class="tokens-description">
                      Click any token to copy it to your clipboard, or type <code>{{</code> directly in any field.
                    </p>
                    <div class="token-chips">
                      ${this._availableTokens.map(
                        (token) => html`
                          <button
                            type="button"
                            class="token-chip"
                            title=${token.description || token.displayName}
                            @click=${() => void this._handleCopyToken(token.path)}>
                            <code>{{${token.path}}}</code>
                          </button>
                        `,
                      )}
                    </div>
                  `
                : html`
                    <p class="tokens-hint">
                      Type <code>{{</code> in any expression field for autocomplete, or click "Browse & Copy Tokens" to view all ${this._availableTokens.length} tokens for this topic.
                    </p>
                  `}
            </uui-box>
          `
        : nothing}

      <uui-box headline="Preview & Test">
        <div class="test-email-row">
          ${!this._isNew && canWriteSettings
            ? html`
                <uui-input
                  type="email"
                  .value=${this._testEmailRecipient}
                  @input=${(e: Event) => {
                    this._testEmailRecipient = (e.target as HTMLInputElement).value;
                  }}
                  placeholder="Enter recipient email..."
                  label="Test recipient">
                </uui-input>
                <uui-button
                  look="secondary"
                  label="Send Test"
                  ?disabled=${!this._testEmailRecipient.trim() || this._isSendingTest}
                  @click=${this._handleSendTest}>
                  ${this._isSendingTest ? "Sending..." : "Send Test"}
                </uui-button>
              `
            : nothing}
          <uui-button
            look="secondary"
            label="Preview Email"
            ?disabled=${!this._canPreview()}
            @click=${this._handlePreview}>
            <uui-icon name="icon-eye"></uui-icon>
            ${this._isNew || this._isDirty ? "Preview Draft" : "Preview"}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderAdvancedTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      ${this._renderTopicDataWarning()}

      <uui-box headline="Sender & Recipients">
        <umb-property-layout
          label="From"
          description="Override the default sender address. Leave empty to use Store Settings default.">
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.fromExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label="From expression"
            placeholder="e.g., noreply@store.com or {{store.email}}"
            @value-changed=${this._handleFromExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>

        <umb-property-layout
          label="Reply-To"
          description="Optional Reply-To address expression. Overrides the store default Reply-To address.">
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.replyToExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label="Reply-To expression"
            placeholder="e.g., support@store.com or {{store.email}}"
            @value-changed=${this._handleReplyToExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>

        <umb-property-layout
          label="CC"
          description="Carbon copy recipients. Separate multiple addresses with commas.">
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.ccExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label="CC expression"
            placeholder="e.g., manager@store.com"
            @value-changed=${this._handleCcExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>

        <umb-property-layout
          label="BCC"
          description="Blind carbon copy recipients. Separate multiple addresses with commas.">
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.bccExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label="BCC expression"
            placeholder="e.g., archive@store.com"
            @value-changed=${this._handleBccExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>
      </uui-box>

      ${this._availableAttachments.length > 0
        ? html`
            <uui-box headline="Attachments">
              <p class="attachments-description">
                Select files to attach to this email. Attachments are generated dynamically
                based on the notification data.
              </p>
              <div class="attachments-list">
                ${this._availableAttachments.map(
                  (attachment) => html`
                    <div class="attachment-item">
                      <uui-checkbox
                        label=${`Attach ${attachment.displayName}`}
                        ?disabled=${!canWriteSettings}
                        .checked=${(this._formData.attachmentAliases || []).includes(attachment.alias)}
                        @change=${(e: Event) => {
                          const checkbox = e.target as HTMLInputElement;
                          this._handleAttachmentToggle(attachment.alias, checkbox.checked);
                        }}>
                        <div class="attachment-info">
                          <span class="attachment-icon"><uui-icon name="icon-paperclip"></uui-icon></span>
                          <span class="attachment-name">${attachment.displayName}</span>
                          ${attachment.description
                            ? html`<span class="attachment-description">${attachment.description}</span>`
                            : nothing}
                        </div>
                      </uui-checkbox>
                    </div>
                  `,
                )}
              </div>
            </uui-box>
          `
        : this._formData.topic
          ? html`
              <uui-box headline="Attachments">
                <p class="no-attachments">No attachments available for this topic.</p>
              </uui-box>
            `
          : nothing}

      ${this._availableTokens.length > 0
        ? html`
            <uui-box headline="Available Tokens">
              <p class="tokens-description">
                Click any token to copy it, or type <code>{{</code> in any expression field for autocomplete.
              </p>
              <div class="tokens-list">
                ${this._availableTokens.map(
                  (token) => html`
                    <div class="token-item">
                      <button
                        type="button"
                        class="token-copy-btn"
                        @click=${() => void this._handleCopyToken(token.path)}>
                        <code class="token-path">{{${token.path}}}</code>
                      </button>
                      <span class="token-name">${token.displayName}</span>
                      ${token.description
                        ? html`<span class="token-description">${token.description}</span>`
                        : nothing}
                    </div>
                  `,
                )}
              </div>
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderDeliveriesTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const statusOptions = [
      { name: "All statuses", value: "", selected: this._deliveriesStatusFilter === "" },
      { name: "Succeeded", value: "2", selected: this._deliveriesStatusFilter === "2" },
      { name: "Failed", value: "3", selected: this._deliveriesStatusFilter === "3" },
      { name: "Retrying", value: "4", selected: this._deliveriesStatusFilter === "4" },
      { name: "Pending", value: "0", selected: this._deliveriesStatusFilter === "0" },
      { name: "Abandoned", value: "5", selected: this._deliveriesStatusFilter === "5" },
    ];
    const pagination: PaginationState = {
      page: this._deliveriesPage,
      pageSize: 20,
      totalItems: this._deliveriesTotalItems,
      totalPages: this._deliveriesTotalPages,
    };

    return html`
      <uui-box headline="Delivery History">
        <div class="deliveries-toolbar">
          <uui-select
            label="Filter delivery status"
            .options=${statusOptions}
            @change=${this._handleDeliveriesStatusChange}>
          </uui-select>
          <uui-button
            look="secondary"
            label="Refresh deliveries"
            ?disabled=${this._isLoadingDeliveries}
            @click=${() => void this._loadDeliveries()}>
            <uui-icon name="icon-refresh"></uui-icon>
            Refresh
          </uui-button>
        </div>

        ${this._isLoadingDeliveries
          ? html`<div class="deliveries-loading"><uui-loader></uui-loader></div>`
          : this._deliveriesError
            ? html`
                <div class="inline-warning" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._deliveriesError}</span>
                </div>
              `
            : this._deliveries.length === 0
              ? html`<p class="no-attachments">No deliveries recorded yet for this email configuration.</p>`
              : html`
                  <div class="deliveries-table-wrapper">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>Recipient</uui-table-head-cell>
                        <uui-table-head-cell>Subject</uui-table-head-cell>
                        <uui-table-head-cell>Status</uui-table-head-cell>
                        <uui-table-head-cell>Attempts</uui-table-head-cell>
                        <uui-table-head-cell>Date</uui-table-head-cell>
                        <uui-table-head-cell class="actions-header">Actions</uui-table-head-cell>
                      </uui-table-head>
                      ${this._deliveries.map(
                        (delivery) => html`
                          <uui-table-row
                            class="clickable-row"
                            tabindex="0"
                            @click=${() => void this._handleOpenDelivery(delivery)}>
                            <uui-table-cell>${delivery.emailRecipients || "—"}</uui-table-cell>
                            <uui-table-cell>
                              <div class="delivery-subject-cell">
                                <span>${delivery.emailSubject || "—"}</span>
                                ${delivery.errorMessage
                                  ? html`<span class="delivery-error-inline">${delivery.errorMessage}</span>`
                                  : nothing}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <merchello-status-badge
                                .cssClass=${delivery.statusCssClass}
                                .label=${delivery.statusDisplay}>
                              </merchello-status-badge>
                            </uui-table-cell>
                            <uui-table-cell class="tabular">${delivery.attemptNumber}</uui-table-cell>
                            <uui-table-cell>${formatRelativeDate(delivery.dateSent ?? delivery.dateCreated)}</uui-table-cell>
                            <uui-table-cell class="actions-cell">
                              <uui-button
                                compact
                                look="secondary"
                                label="Inspect delivery"
                                @click=${(e: Event) => {
                                  e.stopPropagation();
                                  void this._handleOpenDelivery(delivery);
                                }}>
                                <uui-icon name="icon-eye"></uui-icon>
                              </uui-button>
                              ${canWriteSettings && delivery.canRetry
                                ? html`
                                    <uui-button
                                      compact
                                      look="secondary"
                                      label="Retry delivery"
                                      ?disabled=${this._retryingDeliveryId === delivery.id}
                                      @click=${(e: Event) => void this._handleRetryDelivery(e, delivery)}>
                                      <uui-icon name="icon-refresh"></uui-icon>
                                    </uui-button>
                                  `
                                : nothing}
                            </uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  </div>

                  ${this._deliveriesTotalPages > 1
                    ? html`
                        <merchello-pagination
                          .state=${pagination}
                          .disabled=${this._isLoadingDeliveries}
                          @page-change=${this._handleDeliveriesPageChange}>
                        </merchello-pagination>
                      `
                    : nothing}
                `}
      </uui-box>
    `;
  }

  override render() {
    if (this._workspaceIsLoading || this._isLoadingMetadata) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._workspaceError) {
      return html`
        <div class="load-error">
          <uui-icon name="icon-alert"></uui-icon>
          <h2>Unable to load email configuration</h2>
          <p>${this._workspaceError}</p>
          <uui-button look="secondary" href=${this._getEmailsListHref()} label="Back to Emails">
            Back to Emails
          </uui-button>
        </div>
      `;
    }

    if (!this._email) {
      return html`
        <div class="load-error">
          <uui-icon name="icon-alert"></uui-icon>
          <h2>Email configuration not found</h2>
          <p>The requested email configuration could not be found.</p>
          <uui-button look="secondary" href=${this._getEmailsListHref()} label="Back to Emails">
            Back to Emails
          </uui-button>
        </div>
      `;
    }

    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <uui-button
          slot="header"
          compact
          href=${this._getEmailsListHref()}
          label="Back to Emails"
          class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <div id="header" slot="header">
          <umb-icon name="icon-mailbox"></umb-icon>
          <uui-input
            id="name-input"
            label="Email name"
            ?disabled=${!canWriteSettings}
            .value=${this._formData.name || ""}
            @input=${this._handleNameChange}
            placeholder="Enter email name..."
            ?invalid=${!!this._fieldErrors.name}>
          </uui-input>
          ${this._isDirty && canWriteSettings
            ? html`<uui-tag color="warning" look="secondary">Unsaved changes</uui-tag>`
            : nothing}
        </div>

        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <div class="tab-content">
            ${this._renderActiveTabContent()}
          </div>
        </umb-body-layout>

        ${canWriteSettings
          ? html`
              <umb-footer-layout slot="footer">
                <uui-button
                  slot="actions"
                  look="secondary"
                  label="Preview Email"
                  ?disabled=${!this._canPreview()}
                  @click=${this._handlePreview}>
                  <uui-icon name="icon-eye"></uui-icon>
                  ${this._isNew || this._isDirty ? "Preview Draft" : "Preview"}
                </uui-button>
                <uui-button
                  slot="actions"
                  label=${this._isNew ? "Create email" : "Save changes"}
                  look="primary"
                  color="positive"
                  @click=${this._handleSave}
                  ?disabled=${this._isSaving}>
                  ${this._isSaving ? "Saving..." : this._isNew ? "Create Email" : "Save Changes"}
                </uui-button>
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
        height: 100%;
        --uui-tab-background: var(--uui-color-surface);
      }

      .back-button {
        margin-right: var(--uui-size-space-2);
      }

      #header {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex: 1;
        padding: var(--uui-size-space-4) 0;
      }

      #header umb-icon {
        font-size: 24px;
        color: var(--uui-color-text-alt);
      }

      #name-input {
        flex: 1 1 auto;
        --uui-input-border-color: transparent;
        --uui-input-background-color: transparent;
        font-size: var(--uui-type-h5-size);
        font-weight: 700;
      }

      #name-input:hover,
      #name-input:focus-within {
        --uui-input-border-color: var(--uui-color-border);
        --uui-input-background-color: var(--uui-color-surface);
      }

      #name-input[invalid] {
        --uui-input-border-color: var(--uui-color-danger);
      }

      uui-tab-group {
        --uui-tab-divider: var(--uui-color-border);
        width: 100%;
      }

      uui-tab {
        overflow: visible;
      }

      uui-tab uui-badge {
        position: relative;
        top: -2px;
      }

      umb-router-slot {
        display: none;
      }

      .tab-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
        padding: var(--uui-size-layout-1);
      }

      uui-box {
        --uui-box-default-padding: var(--uui-size-space-5);
      }

      umb-property-layout uui-select {
        width: 100%;
      }

      .field-error {
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
        margin-top: var(--uui-size-space-2);
      }

      .inline-warning {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
        padding: var(--uui-size-space-3);
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-left: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        border-radius: var(--uui-border-radius);
      }

      .inline-warning uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .token-helper-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        width: 100%;
        gap: var(--uui-size-space-3);
        font-weight: 700;
      }

      .tokens-hint {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .token-chips {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .token-chip,
      .token-copy-btn {
        border: 1px solid var(--uui-color-border);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        padding: 3px 8px;
        cursor: pointer;
        font-family: monospace;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-interactive);
      }

      .token-chip:hover,
      .token-copy-btn:hover {
        background: var(--uui-color-surface-emphasis);
        border-color: var(--uui-color-interactive);
      }

      .test-email-row {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
      }

      .test-email-row uui-button uui-icon,
      umb-footer-layout uui-button uui-icon {
        margin-right: var(--uui-size-space-1);
      }

      .test-email-row uui-input {
        flex: 1;
      }

      .tokens-description {
        color: var(--uui-color-text-alt);
        margin: 0 0 var(--uui-size-space-3) 0;
        font-size: var(--uui-type-small-size);
      }

      .tokens-description code,
      .tokens-hint code {
        background: var(--uui-color-surface-alt);
        padding: 2px 6px;
        border-radius: var(--uui-border-radius);
        font-family: monospace;
      }

      .tokens-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .token-item {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        align-items: baseline;
        padding: var(--uui-size-space-2);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .token-path {
        font-family: monospace;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-interactive);
      }

      .token-name {
        font-weight: 500;
      }

      .token-description {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
        flex-basis: 100%;
      }

      .deliveries-toolbar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-4);
        flex-wrap: wrap;
      }

      .deliveries-loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }

      .deliveries-table-wrapper {
        overflow-x: auto;
      }

      uui-table-row.clickable-row {
        cursor: pointer;
      }

      uui-table-row.clickable-row:hover {
        background: var(--uui-color-surface-emphasis);
      }

      .delivery-subject-cell {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .delivery-error-inline {
        font-size: 0.75rem;
        color: var(--uui-color-danger);
        max-width: 340px;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .tabular {
        font-variant-numeric: tabular-nums;
      }

      .actions-header {
        text-align: right;
      }

      .actions-cell {
        display: flex;
        justify-content: flex-end;
        gap: var(--uui-size-space-1);
      }

      .loading {
        display: flex;
        justify-content: center;
        align-items: center;
        height: 100%;
      }

      .load-error {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        gap: var(--uui-size-space-2);
        text-align: center;
        height: 100%;
        padding: var(--uui-size-layout-1);
      }

      .load-error h2 {
        margin: 0;
      }

      .load-error p {
        margin: 0 0 var(--uui-size-space-3);
        color: var(--uui-color-text-alt);
      }

      .attachments-description {
        color: var(--uui-color-text-alt);
        margin-bottom: var(--uui-size-space-4);
      }

      .attachments-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .attachment-item {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .attachment-info {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .attachment-icon {
        display: flex;
        align-items: center;
        justify-content: center;
        width: 24px;
        height: 24px;
        color: var(--uui-color-interactive);
      }

      .attachment-name {
        font-weight: 500;
      }

      .attachment-description {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
        flex-basis: 100%;
        margin-left: 26px;
      }

      .no-attachments {
        color: var(--uui-color-text-alt);
        font-style: italic;
        margin: 0;
      }

      @media (max-width: 767px) {
        .test-email-row {
          flex-direction: column;
          align-items: stretch;
        }

        .test-email-row uui-button {
          width: 100%;
          justify-content: center;
        }
      }
    `,
  ];
}

export default MerchelloEmailEditorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-email-editor": MerchelloEmailEditorElement;
  }
}
