import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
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
  EmailPreviewDto,
  PreviewEmailDraftDto,
} from "@email/types/email.types.js";
import type { MerchelloEmailsWorkspaceContext } from "@email/contexts/email-workspace.context.js";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  navigateToEmailDetail,
  getEmailsListHref,
  getStoreSettingsTabHref,
} from "@shared/utils/navigation.js";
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
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@localization/components/email-translation-panel.element.js";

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
  @state() private _livePreview: EmailPreviewDto | null = null;
  @state() private _isLoadingLivePreview = false;
  @state() private _livePreviewError: string | null = null;
  @state() private _previewViewport: "desktop" | "mobile" = "desktop";
  @state() private _isLoadingStarterCopy = false;
  @state() private _bodyTokenSearch = "";
  @state() private _showAllTopicTokens = false;
  @state() private _showStoreTokens = false;
  @state() private _showLinkPopover = false;
  @state() private _linkPopoverUrl = "";
  @state() private _linkPopoverLabel = "";
  @state() private _linkPopoverError: string | null = null;
  @state() private _textareaAutocompleteTarget: "body" | "footer" | null = null;
  @state() private _textareaAutocompleteTokens: TokenInfoDto[] = [];
  @state() private _textareaAutocompleteIndex = 0;

  #workspaceContext?: MerchelloEmailsWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #saveShortcut!: MerchelloSaveShortcutController;
  #unsubscribeStoreSettings?: () => void;
  #isConnected = false;
  #topicDataRequestId = 0;
  #deliveriesRequestId = 0;
  #livePreviewRequestId = 0;
  #livePreviewTimer?: ReturnType<typeof setTimeout>;
  #linkSelectionStart = 0;
  #linkSelectionEnd = 0;

  private _routes: UmbRoute[] = [
    { path: "tab/details", component: stubComponent },
    { path: "tab/content", component: stubComponent },
    { path: "tab/advanced", component: stubComponent },
    { path: "tab/deliveries", component: stubComponent },
    { path: "", redirectTo: "tab/details" },
    { path: "**", redirectTo: "tab/details" },
  ];

  constructor() {
    super();
    this.#saveShortcut = new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () =>
        !this._isSaving &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite),
      isDirty: () => this._isDirty,
      sameWorkspacePrefix: () => {
        if (this._isNew) return "edit/emails/create";
        return this._email?.id ? `edit/emails/${this._email.id}` : undefined;
      },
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
          if (this._activePath.includes("tab/content") && this._canPreview()) {
            this._scheduleLivePreview(true);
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
    if (this.#livePreviewTimer !== undefined) {
      clearTimeout(this.#livePreviewTimer);
      this.#livePreviewTimer = undefined;
    }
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
      case "headingExpression":
      case "bodyContent":
      case "ctaLabelExpression":
      case "ctaUrlExpression":
      case "footerCopyExpression":
        this._formData = { ...this._formData, [normalized]: typeof value === "string" ? value : null };
        this._markDirty();
        if (this._activePath.includes("tab/content")) {
          this._scheduleLivePreview();
        }
        return { success: true };
      case "enabled":
      case "useCustomCopy":
      case "includeOrderSummary":
        this._formData = { ...this._formData, [normalized]: Boolean(value) };
        this._markDirty();
        if (this._activePath.includes("tab/content")) {
          this._scheduleLivePreview();
        }
        return { success: true };
      default:
        return {
          success: false,
          error: localizeTerm(
            this,
            "merchelloEmail_unsupportedEmailField",
            'Unsupported email field "%0%".',
            normalized,
          ),
        };
    }
  }

  private async _handleWorkspaceSubmit(): Promise<void> {
    if (!this._validate()) {
      const errors = Object.values(this._fieldErrors).filter(Boolean);
      throw new Error(
        errors.join("; ") ||
          localizeTerm(this, "merchelloEmail_validationFailed", "Email validation failed."),
      );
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
    if (this._activePath.includes("tab/content")) {
      this._scheduleLivePreview();
    }
  }

  private _handleUseCustomCopyChange(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    const isBodyEmpty =
      !this._formData.headingExpression?.trim() && !this._formData.bodyContent?.trim();
    this._formData = {
      ...this._formData,
      useCustomCopy: checked,
      includeOrderSummary: this._formData.includeOrderSummary ?? true,
    };
    this._markDirty();
    if (checked) {
      this._clearFieldError("templatePath");
    } else {
      this._clearFieldError("bodyContent");
    }
    if (checked && isBodyEmpty && this._formData.topic) {
      void this._handleLoadStarterCopy(true);
    } else if (this._activePath.includes("tab/content")) {
      this._scheduleLivePreview(true);
    }
  }

  private _handleHeadingExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, headingExpression: e.detail.value || null };
    this._markDirty();
    this._clearFieldError("bodyContent");
    this._scheduleLivePreview();
  }

  private _handleBodyContentInput(e: Event): void {
    const textarea = e.target as HTMLTextAreaElement;
    this._formData = { ...this._formData, bodyContent: textarea.value };
    this._markDirty();
    this._clearFieldError("bodyContent");
    this._updateTextareaAutocomplete("body", textarea);
    this._scheduleLivePreview();
  }

  private _handleCtaLabelExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, ctaLabelExpression: e.detail.value || null };
    this._markDirty();
    this._scheduleLivePreview();
  }

  private _handleCtaUrlExpressionChange(e: CustomEvent<{ value: string }>): void {
    this._formData = { ...this._formData, ctaUrlExpression: e.detail.value || null };
    this._markDirty();
    this._scheduleLivePreview();
  }

  private _handleFooterCopyChange(e: Event): void {
    const textarea = e.target as HTMLTextAreaElement;
    this._formData = { ...this._formData, footerCopyExpression: textarea.value || null };
    this._markDirty();
    this._updateTextareaAutocomplete("footer", textarea);
    this._scheduleLivePreview();
  }

  private _handleIncludeOrderSummaryChange(e: Event): void {
    const toggle = e.target as HTMLInputElement;
    this._formData = { ...this._formData, includeOrderSummary: toggle.checked };
    this._markDirty();
    this._clearFieldError("bodyContent");
    this._scheduleLivePreview(true);
  }

  private _getSortedTokens(): { topicTokens: TokenInfoDto[]; storeTokens: TokenInfoDto[] } {
    const topicTokens: TokenInfoDto[] = [];
    const storeTokens: TokenInfoDto[] = [];
    for (const token of this._availableTokens) {
      if (token.path.toLowerCase().startsWith("store.")) {
        storeTokens.push(token);
      } else {
        topicTokens.push(token);
      }
    }
    return { topicTokens, storeTokens };
  }

  private _getPrioritizedTokens(): TokenInfoDto[] {
    const { topicTokens, storeTokens } = this._getSortedTokens();
    return [...topicTokens, ...storeTokens];
  }

  private _updateTextareaAutocomplete(target: "body" | "footer", textarea: HTMLTextAreaElement): void {
    const cursorPos = textarea.selectionStart ?? 0;
    const beforeCursor = textarea.value.slice(0, cursorPos);
    const lastOpen = beforeCursor.lastIndexOf("{{");
    const lastClose = beforeCursor.lastIndexOf("}}");
    if (lastOpen > lastClose && lastOpen !== -1) {
      const partial = beforeCursor.slice(lastOpen + 2).trim().toLowerCase();
      const ordered = this._getPrioritizedTokens();
      const matches = partial
        ? ordered.filter(
            (t) =>
              t.path.toLowerCase().includes(partial) ||
              t.displayName.toLowerCase().includes(partial),
          )
        : ordered;
      this._textareaAutocompleteTarget = matches.length > 0 ? target : null;
      this._textareaAutocompleteTokens = matches.slice(0, 20);
      this._textareaAutocompleteIndex = 0;
    } else if (this._textareaAutocompleteTarget === target) {
      this._closeTextareaAutocomplete();
    }
  }

  private _closeTextareaAutocomplete(): void {
    this._textareaAutocompleteTarget = null;
    this._textareaAutocompleteTokens = [];
    this._textareaAutocompleteIndex = 0;
  }

  private _handleTextareaKeyDown(target: "body" | "footer", e: KeyboardEvent): void {
    if (this._textareaAutocompleteTarget !== target || this._textareaAutocompleteTokens.length === 0) {
      return;
    }

    switch (e.key) {
      case "ArrowDown":
        e.preventDefault();
        this._textareaAutocompleteIndex = Math.min(
          this._textareaAutocompleteIndex + 1,
          this._textareaAutocompleteTokens.length - 1,
        );
        break;
      case "ArrowUp":
        e.preventDefault();
        this._textareaAutocompleteIndex = Math.max(this._textareaAutocompleteIndex - 1, 0);
        break;
      case "Enter":
      case "Tab":
        e.preventDefault();
        this._applyTextareaAutocompleteToken(
          target,
          this._textareaAutocompleteTokens[this._textareaAutocompleteIndex],
        );
        break;
      case "Escape":
        e.preventDefault();
        this._closeTextareaAutocomplete();
        break;
    }
  }

  private _applyTextareaAutocompleteToken(target: "body" | "footer", token: TokenInfoDto): void {
    const selector = target === "body" ? "#custom-body-editor" : "#custom-footer-editor";
    const textarea = this.shadowRoot?.querySelector<HTMLTextAreaElement>(selector);
    const current =
      target === "body"
        ? (this._formData.bodyContent ?? "")
        : (this._formData.footerCopyExpression ?? "");
    const cursorPos = textarea?.selectionStart ?? current.length;
    const beforeCursor = current.slice(0, cursorPos);
    const lastOpen = beforeCursor.lastIndexOf("{{");
    if (lastOpen === -1) {
      this._closeTextareaAutocomplete();
      return;
    }

    const before = current.slice(0, lastOpen);
    let after = current.slice(cursorPos);
    const nextClose = after.indexOf("}}");
    const nextOpen = after.indexOf("{{");
    if (nextClose !== -1 && (nextOpen === -1 || nextClose < nextOpen)) {
      const between = after.slice(0, nextClose);
      if (/^[a-zA-Z0-9_.\s]*$/.test(between)) {
        after = after.slice(nextClose + 2);
      }
    }

    const updated = `${before}{{${token.path}}}${after}`;
    if (target === "body") {
      this._formData = { ...this._formData, bodyContent: updated };
      this._clearFieldError("bodyContent");
    } else {
      this._formData = { ...this._formData, footerCopyExpression: updated };
    }
    this._markDirty();
    this._scheduleLivePreview();
    this._closeTextareaAutocomplete();

    const newCaret = lastOpen + token.path.length + 4;
    requestAnimationFrame(() => {
      textarea?.focus();
      textarea?.setSelectionRange(newCaret, newCaret);
    });
  }

  private _insertIntoBodyEditor(before: string, after = "", defaultSelection = ""): void {
    const textarea = this.shadowRoot?.querySelector<HTMLTextAreaElement>("#custom-body-editor");
    const current = this._formData.bodyContent ?? "";
    if (!textarea) {
      this._formData = {
        ...this._formData,
        bodyContent: `${current}${before}${defaultSelection}${after}`,
      };
      this._markDirty();
      this._clearFieldError("bodyContent");
      this._scheduleLivePreview();
      return;
    }

    const start = textarea.selectionStart ?? current.length;
    const end = textarea.selectionEnd ?? current.length;
    const selected = current.slice(start, end) || defaultSelection;
    const replacement = `${before}${selected}${after}`;
    const updated = `${current.slice(0, start)}${replacement}${current.slice(end)}`;
    this._formData = { ...this._formData, bodyContent: updated };
    this._markDirty();
    this._clearFieldError("bodyContent");
    this._scheduleLivePreview();

    const caretStart = start + before.length;
    const caretEnd = caretStart + selected.length;
    requestAnimationFrame(() => {
      textarea.focus();
      textarea.setSelectionRange(caretStart, caretEnd);
    });
  }

  private _insertIntoFooterEditor(text: string): void {
    const textarea = this.shadowRoot?.querySelector<HTMLTextAreaElement>("#custom-footer-editor");
    const current = this._formData.footerCopyExpression ?? "";
    if (!textarea) {
      this._formData = { ...this._formData, footerCopyExpression: `${current}${text}` };
      this._markDirty();
      this._scheduleLivePreview();
      return;
    }

    const start = textarea.selectionStart ?? current.length;
    const end = textarea.selectionEnd ?? current.length;
    const updated = `${current.slice(0, start)}${text}${current.slice(end)}`;
    this._formData = { ...this._formData, footerCopyExpression: updated };
    this._markDirty();
    this._scheduleLivePreview();
    const caret = start + text.length;
    requestAnimationFrame(() => {
      textarea.focus();
      textarea.setSelectionRange(caret, caret);
    });
  }

  private _handleOpenLinkPopover(): void {
    const textarea = this.shadowRoot?.querySelector<HTMLTextAreaElement>("#custom-body-editor");
    const current = this._formData.bodyContent ?? "";
    const start = textarea?.selectionStart ?? current.length;
    const end = textarea?.selectionEnd ?? current.length;
    this.#linkSelectionStart = start;
    this.#linkSelectionEnd = end;
    const selectedText = current.slice(start, end);
    this._linkPopoverLabel =
      selectedText ||
      localizeTerm(this, "merchelloEmail_placeholderLinkText", "link text");
    this._linkPopoverUrl = "";
    this._linkPopoverError = null;
    this._showLinkPopover = true;
  }

  private _isValidLinkExpression(rawUrl: string): boolean {
    const trimmed = rawUrl.trim();
    if (!trimmed) return false;
    if (/^\{\{[a-zA-Z0-9_.]+(?:\s*\|\s*[^}]+)?\}\}/.test(trimmed)) return true;
    if (/^https?:\/\/\S+$/i.test(trimmed)) return true;
    if (/^mailto:[^\s<>]+@[^\s<>]+$/i.test(trimmed)) return true;
    if (/^\/(?!\/)\S*$/.test(trimmed)) return true;
    return false;
  }

  private _escapeHtmlAttribute(value: string): string {
    return value
      .replace(/&/g, "&amp;")
      .replace(/"/g, "&quot;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;");
  }

  private _handleConfirmInsertLink(): void {
    const url = this._linkPopoverUrl.trim();
    if (!this._isValidLinkExpression(url)) {
      this._linkPopoverError = localizeTerm(
        this,
        "merchelloEmail_linkUrlInvalid",
        "Enter a valid https://, http://, mailto:, or {{token}} URL.",
      );
      return;
    }

    const label =
      this._linkPopoverLabel.trim() ||
      localizeTerm(this, "merchelloEmail_placeholderLinkText", "link text");
    const anchorHtml = `<a href="${this._escapeHtmlAttribute(url)}">${this._escapeHtmlAttribute(label)}</a>`;

    const current = this._formData.bodyContent ?? "";
    const start = Math.min(this.#linkSelectionStart, current.length);
    const end = Math.min(Math.max(this.#linkSelectionEnd, start), current.length);
    const updated = `${current.slice(0, start)}${anchorHtml}${current.slice(end)}`;
    this._formData = { ...this._formData, bodyContent: updated };
    this._markDirty();
    this._clearFieldError("bodyContent");
    this._scheduleLivePreview();
    this._showLinkPopover = false;
    this._linkPopoverError = null;

    const textarea = this.shadowRoot?.querySelector<HTMLTextAreaElement>("#custom-body-editor");
    const caret = start + anchorHtml.length;
    requestAnimationFrame(() => {
      textarea?.focus();
      textarea?.setSelectionRange(caret, caret);
    });
  }

  private _handleInsertTokenIntoBody(path: string): void {
    this._insertIntoBodyEditor(`{{${path}}}`);
  }

  private _hasExistingCustomCopy(): boolean {
    return Boolean(
      this._formData.headingExpression?.trim() ||
        this._formData.bodyContent?.trim() ||
        this._formData.ctaLabelExpression?.trim() ||
        this._formData.ctaUrlExpression?.trim() ||
        this._formData.footerCopyExpression?.trim(),
    );
  }

  private async _confirmOverwrite(
    headline: string,
    content: string,
    confirmLabel: string,
  ): Promise<boolean> {
    if (!this.#modalManager) return true;
    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline,
        content,
        confirmLabel,
        color: "danger",
      },
    });
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private async _handleLoadStarterCopy(silent = false): Promise<void> {
    const topic = this._formData.topic;
    if (!topic || this._isLoadingStarterCopy) return;

    if (!silent && this._hasExistingCustomCopy()) {
      const confirmed = await this._confirmOverwrite(
        localizeTerm(this, "merchelloEmail_replaceCopyHeadline", "Replace Custom Email Copy"),
        localizeTerm(
          this,
          "merchelloEmail_replaceCopyContent",
          "Loading starter copy will replace your current heading, body, call-to-action, and footer copy.",
        ),
        localizeTerm(this, "merchelloEmail_loadStarterCopy", "Load Starter Copy"),
      );
      if (!confirmed || !this.#isConnected) return;
    }

    this._isLoadingStarterCopy = true;
    const { data, error } = await MerchelloApi.getEmailTopicStarterCopy(topic);
    if (!this.#isConnected) return;
    this._isLoadingStarterCopy = false;

    if (error || !data) {
      if (!silent) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloEmail_starterCopyFailedHeadline", "Starter copy unavailable"),
            message: error?.message ?? localizeTerm(this, "merchelloEmail_unknownError", "Unknown error"),
          },
        });
      }
      return;
    }

    this._formData = {
      ...this._formData,
      useCustomCopy: true,
      headingExpression: data.headingExpression,
      bodyContent: data.bodyContent,
      ctaLabelExpression: data.ctaLabelExpression,
      ctaUrlExpression: data.ctaUrlExpression,
      footerCopyExpression: data.footerCopyExpression,
      includeOrderSummary: data.includeOrderSummary,
    };
    this._markDirty();
    this._clearFieldError("templatePath");
    this._clearFieldError("bodyContent");
    this._scheduleLivePreview(true);

    if (!silent) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_starterCopyLoadedHeadline", "Starter copy loaded"),
          message: localizeTerm(
            this,
            "merchelloEmail_starterCopyLoadedMessage",
            "Loaded editable starter copy for this topic. Save when ready.",
          ),
        },
      });
    }
  }

  private async _handleClearCustomCopy(): Promise<void> {
    if (this._hasExistingCustomCopy()) {
      const confirmed = await this._confirmOverwrite(
        localizeTerm(this, "merchelloEmail_clearCopyHeadline", "Clear Custom Email Copy"),
        localizeTerm(
          this,
          "merchelloEmail_clearCopyContent",
          "Clearing custom copy will remove your current heading, body, call-to-action, and footer copy.",
        ),
        localizeTerm(this, "merchelloEmail_clearCustomCopy", "Clear Copy"),
      );
      if (!confirmed || !this.#isConnected) return;
    }

    this._formData = {
      ...this._formData,
      headingExpression: null,
      bodyContent: null,
      ctaLabelExpression: null,
      ctaUrlExpression: null,
      footerCopyExpression: null,
      includeOrderSummary: true,
    };
    this._markDirty();
    this._scheduleLivePreview(true);
  }

  private _buildPreviewDraft(): PreviewEmailDraftDto {
    return {
      topic: this._formData.topic!,
      templatePath: this._formData.templatePath || "",
      toExpression: this._formData.toExpression || null,
      subjectExpression: this._formData.subjectExpression || null,
      ccExpression: this._formData.ccExpression || null,
      bccExpression: this._formData.bccExpression || null,
      fromExpression: this._formData.fromExpression || null,
      replyToExpression: this._formData.replyToExpression || null,
      attachmentAliases: this._formData.attachmentAliases || [],
      useCustomCopy: Boolean(this._formData.useCustomCopy),
      headingExpression: this._formData.headingExpression || null,
      bodyContent: this._formData.bodyContent || null,
      ctaLabelExpression: this._formData.ctaLabelExpression || null,
      ctaUrlExpression: this._formData.ctaUrlExpression || null,
      footerCopyExpression: this._formData.footerCopyExpression || null,
      includeOrderSummary: this._formData.includeOrderSummary ?? true,
    };
  }

  private _scheduleLivePreview(immediate = false): void {
    if (this.#livePreviewTimer !== undefined) {
      clearTimeout(this.#livePreviewTimer);
      this.#livePreviewTimer = undefined;
    }

    if (!this._canPreview()) {
      this._livePreview = null;
      this._livePreviewError = null;
      this._isLoadingLivePreview = false;
      return;
    }

    if (immediate) {
      void this._refreshLivePreview();
      return;
    }

    this.#livePreviewTimer = setTimeout(() => {
      this.#livePreviewTimer = undefined;
      void this._refreshLivePreview();
    }, 400);
  }

  private async _refreshLivePreview(): Promise<void> {
    if (!this._canPreview()) {
      this._livePreview = null;
      this._livePreviewError = null;
      return;
    }

    const requestId = ++this.#livePreviewRequestId;
    this._isLoadingLivePreview = true;
    this._livePreviewError = null;

    const { data, error } = await MerchelloApi.previewEmailDraft(this._buildPreviewDraft());
    if (!this.#isConnected || requestId !== this.#livePreviewRequestId) return;

    this._isLoadingLivePreview = false;
    if (error) {
      this._livePreview = null;
      this._livePreviewError = error.message;
      return;
    }

    if (data && !data.success) {
      this._livePreview = null;
      this._livePreviewError =
        data.errorMessage || localizeTerm(this, "merchelloEmail_previewFailed", "Failed to render preview.");
      return;
    }

    this._livePreview = data ?? null;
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
    if (this._activePath.includes("tab/content") && this._canPreview()) {
      this._scheduleLivePreview(true);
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
      errors.name = localizeTerm(this, "merchelloEmail_nameRequired", "Name is required");
    }
    if (!this._formData.topic) {
      errors.topic = localizeTerm(this, "merchelloEmail_topicRequired", "Topic is required");
    }
    if (!this._formData.useCustomCopy && !this._formData.templatePath) {
      errors.templatePath = localizeTerm(
        this,
        "merchelloEmail_templateRequired",
        "Template is required",
      );
    }
    if (
      this._formData.useCustomCopy &&
      !this._formData.headingExpression?.trim() &&
      !this._formData.bodyContent?.trim() &&
      this._formData.includeOrderSummary === false
    ) {
      errors.bodyContent = localizeTerm(
        this,
        "merchelloEmail_customCopyContentRequired",
        "Enter a heading, body content, or enable the dynamic summary when using custom copy.",
      );
    }
    if (!this._formData.toExpression?.trim()) {
      errors.toExpression = localizeTerm(
        this,
        "merchelloEmail_toExpressionRequired",
        "To expression is required",
      );
    }
    if (!this._formData.subjectExpression?.trim()) {
      errors.subjectExpression = localizeTerm(
        this,
        "merchelloEmail_subjectExpressionRequired",
        "Subject expression is required",
      );
    }

    this._fieldErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;

    if (!this._validate()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloEmail_validationErrorHeadline",
            "Validation error",
          ),
          message: localizeTerm(
            this,
            "merchelloEmail_fixErrorsBeforeSaving",
            "Please fix the errors before saving.",
          ),
        },
      });
      return;
    }

    this._isSaving = true;

    try {
      if (this._isNew) {
        const createDto: CreateEmailConfigurationDto = {
          name: this._formData.name!,
          topic: this._formData.topic!,
          templatePath: this._formData.templatePath ?? "",
          toExpression: this._formData.toExpression!,
          subjectExpression: this._formData.subjectExpression!,
          enabled: this._formData.enabled ?? true,
          ccExpression: this._formData.ccExpression,
          bccExpression: this._formData.bccExpression,
          fromExpression: this._formData.fromExpression,
          replyToExpression: this._formData.replyToExpression,
          description: this._formData.description,
          attachmentAliases: this._formData.attachmentAliases || [],
          useCustomCopy: Boolean(this._formData.useCustomCopy),
          headingExpression: this._formData.headingExpression || null,
          bodyContent: this._formData.bodyContent || null,
          ctaLabelExpression: this._formData.ctaLabelExpression || null,
          ctaUrlExpression: this._formData.ctaUrlExpression || null,
          footerCopyExpression: this._formData.footerCopyExpression || null,
          includeOrderSummary: this._formData.includeOrderSummary ?? true,
        };

        const { data, error } = await MerchelloApi.createEmailConfiguration(createDto);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloEmail_createFailedHeadline", "Create failed"),
              message: error.message,
            },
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
            data: {
              headline: localizeTerm(this, "merchelloEmail_emailCreatedHeadline", "Email created"),
              message: localizeTerm(
                this,
                "merchelloEmail_emailCreatedMessage",
                '"%0%" has been created.',
                data.name,
              ),
            },
          });
          this.#saveShortcut.allowNextNavigation();
          navigateToEmailDetail(data.id);
        }
      } else {
        const updateDto: UpdateEmailConfigurationDto = {
          name: this._formData.name!,
          topic: this._formData.topic!,
          templatePath: this._formData.templatePath ?? "",
          toExpression: this._formData.toExpression!,
          subjectExpression: this._formData.subjectExpression!,
          enabled: this._formData.enabled ?? true,
          ccExpression: this._formData.ccExpression,
          bccExpression: this._formData.bccExpression,
          fromExpression: this._formData.fromExpression,
          replyToExpression: this._formData.replyToExpression,
          description: this._formData.description,
          attachmentAliases: this._formData.attachmentAliases || [],
          useCustomCopy: Boolean(this._formData.useCustomCopy),
          headingExpression: this._formData.headingExpression || null,
          bodyContent: this._formData.bodyContent || null,
          ctaLabelExpression: this._formData.ctaLabelExpression || null,
          ctaUrlExpression: this._formData.ctaUrlExpression || null,
          footerCopyExpression: this._formData.footerCopyExpression || null,
          includeOrderSummary: this._formData.includeOrderSummary ?? true,
        };

        const { data, error } = await MerchelloApi.updateEmailConfiguration(this._email!.id, updateDto);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloEmail_updateFailedHeadline", "Update failed"),
              message: error.message,
            },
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
            data: {
              headline: localizeTerm(this, "merchelloEmail_emailSavedHeadline", "Email saved"),
              message: localizeTerm(
                this,
                "merchelloEmail_changesSavedMessage",
                "Changes have been saved.",
              ),
            },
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
    if (!this._formData.topic) return false;
    return Boolean(this._formData.useCustomCopy || this._formData.templatePath);
  }

  private _handlePreview(): void {
    if (!this._canPreview()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_cannotPreviewHeadline", "Cannot preview"),
          message: localizeTerm(
            this,
            "merchelloEmail_selectTopicAndTemplateFirst",
            "Select a topic and template first.",
          ),
        },
      });
      return;
    }

    const useDraft = this._isNew || this._isDirty || !this._email?.id;
    const draft: PreviewEmailDraftDto | undefined = useDraft
      ? this._buildPreviewDraft()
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
        data: {
          headline: localizeTerm(this, "merchelloEmail_testFailedHeadline", "Test failed"),
          message: error.message,
        },
      });
      return;
    }

    if (data?.success) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_testSentHeadline", "Test sent"),
          message: localizeTerm(
            this,
            "merchelloEmail_testSentMessage",
            "Test email sent to %0%",
            data.recipient,
          ),
        },
      });
      this._testEmailRecipient = "";
      if (this._activePath.includes("tab/deliveries")) {
        void this._loadDeliveries();
      }
    } else {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_testFailedHeadline", "Test failed"),
          message:
            data?.errorMessage ||
            localizeTerm(this, "merchelloEmail_unknownError", "Unknown error"),
        },
      });
    }
  }

  private async _handleCopyToken(path: string): Promise<void> {
    const tokenText = `{{${path}}}`;
    try {
      await navigator.clipboard?.writeText(tokenText);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_tokenCopiedHeadline", "Token copied"),
          message: localizeTerm(
            this,
            "merchelloEmail_tokenCopiedMessage",
            "Copied %0% to clipboard.",
            tokenText,
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloEmail_copyUnavailableHeadline",
            "Copy unavailable",
          ),
          message: localizeTerm(
            this,
            "merchelloEmail_tokenFallbackMessage",
            "Token: %0%",
            tokenText,
          ),
        },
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
        data: {
          headline: localizeTerm(this, "merchelloEmail_retryFailedHeadline", "Retry failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloEmail_deliveryQueuedHeadline", "Delivery queued"),
        message: localizeTerm(
          this,
          "merchelloEmail_deliveryRequeuedMessage",
          "Email delivery re-queued for sending.",
        ),
      },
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

  private _hasContentErrors(): boolean {
    return !!(this._fieldErrors.subjectExpression || this._fieldErrors.bodyContent);
  }

  private _handleDeliveryRowKeydown(e: KeyboardEvent, delivery: EmailDeliveryDto): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    const target = e.target;
    if (
      target instanceof Element &&
      target.closest("a, button, uui-button, input, select, textarea")
    ) {
      return;
    }
    e.preventDefault();
    void this._handleOpenDelivery(delivery);
  }

  private _renderCrossTabErrorBanner(): unknown {
    const isOnContent = this._activePath.includes("tab/content");
    const isOnAdvanced = this._activePath.includes("tab/advanced");
    const isOnDeliveries = this._activePath.includes("tab/deliveries");
    const isOnDetails = !isOnContent && !isOnAdvanced && !isOnDeliveries;

    const hasDetailsFieldErrors = Boolean(
      this._fieldErrors.name ||
        this._fieldErrors.topic ||
        this._fieldErrors.templatePath ||
        this._fieldErrors.toExpression ||
        (!isOnDetails && !isOnContent && this._fieldErrors.subjectExpression),
    );
    const hasContentFieldErrors = Boolean(this._fieldErrors.bodyContent);

    const tabsWithErrors: string[] = [];
    if (!isOnDetails && hasDetailsFieldErrors) {
      tabsWithErrors.push(localizeTerm(this, "merchelloEmail_tabDetails", "Details"));
    }
    if (!isOnContent && hasContentFieldErrors) {
      tabsWithErrors.push(localizeTerm(this, "merchelloEmail_tabContent", "Content & Preview"));
    }

    if (tabsWithErrors.length === 0) return nothing;

    return html`
      <div class="inline-warning" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloEmail_errorsOnOtherTab",
            "Fix the highlighted validation errors on the %0% tab before saving.",
            tabsWithErrors.join(" / "),
          )}
        </span>
      </div>
    `;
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

    const expectedModel =
      template.modelTypeName ??
      localizeTerm(
        this,
        "merchelloEmail_differentNotificationModel",
        "a different notification model",
      );
    return localizeTerm(
      this,
      "merchelloEmail_templateMismatchWarning",
      'Template "%0%" expects %1%, which does not match topic "%2%". Preview before enabling.',
      template.path,
      expectedModel,
      topic,
    );
  }

  private _formatTemplateLabel(template: EmailTemplateDto, isCompatible: boolean): string {
    const sourceBadge =
      template.source === "SiteOverride"
        ? localizeTerm(this, "merchelloEmail_sourceSiteOverride", "Site Override")
        : template.source === "BuiltIn"
          ? localizeTerm(this, "merchelloEmail_sourceBuiltIn", "Built-in")
          : localizeTerm(this, "merchelloEmail_sourceCustom", "Custom");
    const compatPrefix = isCompatible ? "★ " : "";
    return `${compatPrefix}${template.displayName} (${sourceBadge})`;
  }

  private _renderMetadataWarning(): unknown {
    if (!this._metadataError) return nothing;

    return html`
      <div class="inline-warning" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._metadataError}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(
            this,
            "merchelloEmail_retryMetadataLoadAria",
            "Retry metadata load",
          )}
          @click=${() => void this._loadMetadata()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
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
          label=${localizeTerm(
            this,
            "merchelloEmail_retryTopicDataLoadAria",
            "Retry topic data load",
          )}
          @click=${() => {
            if (this._formData.topic) void this._loadTokensForTopic(this._formData.topic);
          }}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderTabs(): unknown {
    const tabDetailsLabel = localizeTerm(this, "merchelloEmail_tabDetails", "Details");
    const tabContentLabel = localizeTerm(this, "merchelloEmail_tabContent", "Content & Preview");
    const tabAdvancedLabel = localizeTerm(this, "merchelloEmail_tabAdvanced", "Advanced");
    const tabDeliveriesLabel = localizeTerm(this, "merchelloEmail_tabDeliveries", "Deliveries");
    return html`
      <uui-tab-group slot="header">
        <uui-tab
          label=${tabDetailsLabel}
          href="${this._routerPath}/tab/details"
          ?active=${this._activePath.includes("tab/details")}>
          ${tabDetailsLabel}
          ${this._hasDetailsErrors()
            ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>`
            : nothing}
        </uui-tab>
        <uui-tab
          label=${tabContentLabel}
          href="${this._routerPath}/tab/content"
          ?active=${this._activePath.includes("tab/content")}>
          ${tabContentLabel}
          ${this._hasContentErrors()
            ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>`
            : this._formData.useCustomCopy
              ? html`<uui-badge slot="extra" color="positive">✓</uui-badge>`
              : nothing}
        </uui-tab>
        <uui-tab
          label=${tabAdvancedLabel}
          href="${this._routerPath}/tab/advanced"
          ?active=${this._activePath.includes("tab/advanced")}>
          ${tabAdvancedLabel}
        </uui-tab>
        ${!this._isNew
          ? html`
              <uui-tab
                label=${tabDeliveriesLabel}
                href="${this._routerPath}/tab/deliveries"
                ?active=${this._activePath.includes("tab/deliveries")}>
                ${tabDeliveriesLabel}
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
    if (this._activePath.includes("tab/content")) {
      return this._renderContentTab();
    }
    if (this._activePath.includes("tab/advanced")) {
      return this._renderAdvancedTab();
    }
    if (this._activePath.includes("tab/deliveries") && !this._isNew) {
      return this._renderDeliveriesTab();
    }
    return this._renderDetailsTab();
  }

  private _renderTextareaAutocomplete(target: "body" | "footer"): unknown {
    if (
      this._textareaAutocompleteTarget !== target ||
      this._textareaAutocompleteTokens.length === 0
    ) {
      return nothing;
    }

    return html`
      <div
        class="textarea-autocomplete-dropdown"
        role="listbox"
        aria-label=${localizeTerm(
          this,
          "merchelloEmail_tokenSuggestionsAria",
          "%0% token suggestions",
          target === "body"
            ? localizeTerm(this, "merchelloEmail_bodyContentLabel", "Body Content")
            : localizeTerm(this, "merchelloEmail_footerCopyLabel", "Per-Email Footer Copy"),
        )}>
        ${this._textareaAutocompleteTokens.map(
          (token, index) => html`
            <div
              role="option"
              aria-selected=${index === this._textareaAutocompleteIndex ? "true" : "false"}
              class="textarea-autocomplete-item ${index === this._textareaAutocompleteIndex ? "selected" : ""}"
              @mousedown=${(e: MouseEvent) => {
                e.preventDefault();
                this._applyTextareaAutocompleteToken(target, token);
              }}
              @mouseenter=${() => {
                this._textareaAutocompleteIndex = index;
              }}>
              <code>{{${token.path}}}</code>
              <span>${token.displayName}</span>
            </div>
          `,
        )}
      </div>
    `;
  }

  private _renderBodyTokenPicker(): unknown {
    if (this._availableTokens.length === 0) return nothing;
    const { topicTokens, storeTokens } = this._getSortedTokens();
    const query = this._bodyTokenSearch.trim().toLowerCase();
    const filterFn = (t: TokenInfoDto): boolean =>
      !query ||
      t.path.toLowerCase().includes(query) ||
      t.displayName.toLowerCase().includes(query) ||
      (t.description ?? "").toLowerCase().includes(query);

    const filteredTopic = topicTokens.filter(filterFn);
    const filteredStore = storeTokens.filter(filterFn);
    const defaultVisibleLimit = 16;
    const visibleTopic =
      query || this._showAllTopicTokens
        ? filteredTopic
        : filteredTopic.slice(0, defaultVisibleLimit);
    const showStoreChips = Boolean(query) || this._showStoreTokens;

    return html`
      <div class="inline-token-picker">
        <div class="inline-token-picker-top">
          <span class="inline-token-picker-label">
            ${localizeTerm(
              this,
              "merchelloEmail_insertTokenPrompt",
              "Click to insert token at cursor:",
            )}
          </span>
          <uui-input
            class="token-search-input"
            type="search"
            label=${localizeTerm(this, "merchelloEmail_searchTokensPlaceholder", "Search tokens...")}
            placeholder=${localizeTerm(this, "merchelloEmail_searchTokensPlaceholder", "Search tokens...")}
            .value=${this._bodyTokenSearch}
            @input=${(e: Event) => {
              this._bodyTokenSearch = (e.target as HTMLInputElement).value;
            }}></uui-input>
        </div>

        ${filteredTopic.length === 0 && filteredStore.length === 0
          ? html`
              <p class="token-empty-hint">
                ${localizeTerm(this, "merchelloEmail_noMatchingTokens", "No tokens match your search.")}
              </p>
            `
          : html`
              ${filteredTopic.length > 0
                ? html`
                    <div class="token-group-section">
                      <div class="token-group-header">
                        <span class="token-group-title">
                          ${localizeTerm(
                            this,
                            "merchelloEmail_topicTokensGroup",
                            "Topic Tokens (%0%)",
                            filteredTopic.length,
                          )}
                        </span>
                        ${!query && filteredTopic.length > defaultVisibleLimit
                          ? html`
                              <uui-button
                                compact
                                look="secondary"
                                label=${this._showAllTopicTokens
                                  ? localizeTerm(this, "merchelloEmail_showFewerTokens", "Show fewer")
                                  : localizeTerm(
                                      this,
                                      "merchelloEmail_showAllTokens",
                                      "Show all (%0%)",
                                      filteredTopic.length,
                                    )}
                                @click=${() => {
                                  this._showAllTopicTokens = !this._showAllTopicTokens;
                                }}>
                                ${this._showAllTopicTokens
                                  ? localizeTerm(this, "merchelloEmail_showFewerTokens", "Show fewer")
                                  : localizeTerm(
                                      this,
                                      "merchelloEmail_showAllTokens",
                                      "Show all (%0%)",
                                      filteredTopic.length,
                                    )}
                              </uui-button>
                            `
                          : nothing}
                      </div>
                      <div class="token-chips compact">
                        ${visibleTopic.map(
                          (token) => html`
                            <button
                              type="button"
                              class="token-chip"
                              title=${token.description || token.displayName}
                              @click=${() => this._handleInsertTokenIntoBody(token.path)}>
                              <code>{{${token.path}}}</code>
                            </button>
                          `,
                        )}
                      </div>
                    </div>
                  `
                : nothing}

              ${filteredStore.length > 0
                ? html`
                    <div class="token-group-section">
                      <div class="token-group-header">
                        <span class="token-group-title">
                          ${localizeTerm(
                            this,
                            "merchelloEmail_storeTokensGroup",
                            "Store Tokens (%0%)",
                            filteredStore.length,
                          )}
                        </span>
                        ${!query
                          ? html`
                              <uui-button
                                compact
                                look="secondary"
                                label=${showStoreChips
                                  ? localizeTerm(this, "merchelloEmail_hide", "Hide")
                                  : localizeTerm(
                                      this,
                                      "merchelloEmail_showAllTokens",
                                      "Show all (%0%)",
                                      filteredStore.length,
                                    )}
                                @click=${() => {
                                  this._showStoreTokens = !this._showStoreTokens;
                                }}>
                                ${showStoreChips
                                  ? localizeTerm(this, "merchelloEmail_hide", "Hide")
                                  : localizeTerm(
                                      this,
                                      "merchelloEmail_showAllTokens",
                                      "Show all (%0%)",
                                      filteredStore.length,
                                    )}
                              </uui-button>
                            `
                          : nothing}
                      </div>
                      ${showStoreChips
                        ? html`
                            <div class="token-chips compact">
                              ${filteredStore.map(
                                (token) => html`
                                  <button
                                    type="button"
                                    class="token-chip"
                                    title=${token.description || token.displayName}
                                    @click=${() => this._handleInsertTokenIntoBody(token.path)}>
                                    <code>{{${token.path}}}</code>
                                  </button>
                                `,
                              )}
                            </div>
                          `
                        : nothing}
                    </div>
                  `
                : nothing}
            `}
      </div>
    `;
  }

  private _renderContentTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const useCustomCopy = Boolean(this._formData.useCustomCopy);
    const selectedTemplate = this._getSelectedTemplateInfo();
    const isHostOverride = selectedTemplate?.source === "SiteOverride";
    const prioritizedTokens = this._getPrioritizedTokens();
    const useCustomCopyLabel = localizeTerm(
      this,
      "merchelloEmail_useCustomCopyLabel",
      "Use Custom No-Code Copy",
    );
    const includeSummaryLabel = localizeTerm(
      this,
      "merchelloEmail_includeSummaryLabel",
      "Include Dynamic Order / Activity Summary",
    );
    const footerQuickTokens = this._availableTokens.filter((t) =>
      ["store.name", "store.email", "store.phone", "store.websiteUrl"].includes(t.path),
    );

    return html`
      ${this._renderTopicDataWarning()}
      ${isHostOverride
        ? html`
            <div class="inline-info" role="status">
              <uui-icon name="icon-info"></uui-icon>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloEmail_siteOverrideAdvisory",
                  'A host Razor override exists for "%0%" under /Views/Emails/. Leave Custom Copy disabled to keep rendering your .cshtml override, or enable Custom Copy to override it from Backoffice.',
                  selectedTemplate?.path ?? "",
                )}
              </span>
            </div>
          `
        : nothing}

      <div class="content-customizer-container">
        <div class="content-customizer-grid">
          <div class="content-editor-column">
            <uui-box
              headline=${localizeTerm(
                this,
                "merchelloEmail_customCopyHeadline",
                "Editable Email Copy",
              )}>
              <umb-property-layout
                orientation="vertical"
                label=${useCustomCopyLabel}
                description=${localizeTerm(
                  this,
                  "merchelloEmail_useCustomCopyDescription",
                  "Customize the heading, body content, call-to-action button, and footer copy directly in Backoffice while keeping your Store Email Theme and header/footer branding.",
                )}>
                <div slot="editor" class="custom-copy-toggle-row">
                  <uui-toggle
                    label=${useCustomCopyLabel}
                    ?disabled=${!canWriteSettings}
                    .checked=${useCustomCopy}
                    @change=${this._handleUseCustomCopyChange}>
                    ${useCustomCopy
                      ? localizeTerm(this, "merchelloEmail_customCopyEnabledState", "Using Backoffice Custom Copy")
                      : localizeTerm(this, "merchelloEmail_customCopyDisabledState", "Using Razor Template File")}
                  </uui-toggle>
                  ${canWriteSettings && this._formData.topic
                    ? html`
                        <div class="custom-copy-actions">
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloEmail_loadStarterCopy", "Load Starter Copy")}
                            ?disabled=${this._isLoadingStarterCopy}
                            @click=${() => void this._handleLoadStarterCopy(false)}>
                            <uui-icon name="icon-wand"></uui-icon>
                            ${localizeTerm(this, "merchelloEmail_loadStarterCopy", "Load Starter Copy")}
                          </uui-button>
                          ${useCustomCopy
                            ? html`
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloEmail_clearCustomCopy", "Clear Copy")}
                                  @click=${() => void this._handleClearCustomCopy()}>
                                  ${localizeTerm(this, "merchelloEmail_clearCustomCopy", "Clear Copy")}
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      `
                    : nothing}
                </div>
              </umb-property-layout>

              <umb-property-layout
                orientation="vertical"
                label=${localizeTerm(this, "merchelloEmail_subjectLabel", "Subject")}
                description=${localizeTerm(
                  this,
                  "merchelloEmail_subjectHint",
                  "Email subject line expression. Type {{ for tokens or use {{token | fallback}}.",
                )}
                mandatory>
                <div slot="editor">
                  <merchello-token-autocomplete
                    .value=${this._formData.subjectExpression || ""}
                    .tokens=${prioritizedTokens}
                    ?disabled=${!canWriteSettings}
                    label=${localizeTerm(this, "merchelloEmail_subjectExpressionAria", "Subject expression")}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloEmail_subjectPlaceholder",
                      "e.g., Order #{{invoice.invoiceNumber}} Confirmed",
                    )}
                    @value-changed=${this._handleSubjectExpressionChange}>
                  </merchello-token-autocomplete>
                  ${this._fieldErrors.subjectExpression
                    ? html`<div class="field-error" role="alert">${this._fieldErrors.subjectExpression}</div>`
                    : nothing}
                </div>
              </umb-property-layout>

              ${useCustomCopy
                ? html`
                    <umb-property-layout
                      orientation="vertical"
                      label=${localizeTerm(this, "merchelloEmail_headingLabel", "Email Heading")}
                      description=${localizeTerm(
                        this,
                        "merchelloEmail_headingDescription",
                        "Primary headline rendered at the top of the email body. Supports {{token}} expressions.",
                      )}>
                      <merchello-token-autocomplete
                        slot="editor"
                        .value=${this._formData.headingExpression || ""}
                        .tokens=${prioritizedTokens}
                        ?disabled=${!canWriteSettings}
                        label=${localizeTerm(this, "merchelloEmail_headingLabel", "Email Heading")}
                        placeholder=${localizeTerm(
                          this,
                          "merchelloEmail_headingPlaceholder",
                          "e.g., Thank you for your order, {{invoice.billingAddress.name | there}}!",
                        )}
                        @value-changed=${this._handleHeadingExpressionChange}>
                      </merchello-token-autocomplete>
                    </umb-property-layout>

                    <umb-property-layout
                      orientation="vertical"
                      label=${localizeTerm(this, "merchelloEmail_bodyContentLabel", "Body Content")}
                      description=${localizeTerm(
                        this,
                        "merchelloEmail_bodyContentDescription",
                        "Write plain text or simple HTML (paragraphs, bold, italic, headings, lists, and links). Unsafe scripts and styles are automatically stripped.",
                      )}>
                      <div slot="editor" class="rich-body-editor">
                        ${canWriteSettings
                          ? html`
                              <div class="formatting-toolbar" role="toolbar" aria-label=${localizeTerm(this, "merchelloEmail_formattingToolbarAria", "Text formatting")}>
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloEmail_formatBold", "Bold")}
                                  @click=${() =>
                                    this._insertIntoBodyEditor(
                                      "<strong>",
                                      "</strong>",
                                      localizeTerm(this, "merchelloEmail_placeholderBoldText", "bold text"),
                                    )}>
                                  <strong>B</strong>
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloEmail_formatItalic", "Italic")}
                                  @click=${() =>
                                    this._insertIntoBodyEditor(
                                      "<em>",
                                      "</em>",
                                      localizeTerm(this, "merchelloEmail_placeholderItalicText", "italic text"),
                                    )}>
                                  <em>I</em>
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloEmail_formatParagraph", "Paragraph")}
                                  @click=${() =>
                                    this._insertIntoBodyEditor(
                                      "<p>",
                                      "</p>",
                                      localizeTerm(this, "merchelloEmail_placeholderParagraphText", "Paragraph text"),
                                    )}>
                                  P
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloEmail_formatHeading", "Subheading")}
                                  @click=${() =>
                                    this._insertIntoBodyEditor(
                                      "<h3>",
                                      "</h3>",
                                      localizeTerm(this, "merchelloEmail_placeholderHeadingText", "Section Heading"),
                                    )}>
                                  H3
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloEmail_formatBulletList", "Bullet List")}
                                  @click=${() =>
                                    this._insertIntoBodyEditor(
                                      "<ul>\n  <li>",
                                      "</li>\n</ul>",
                                      localizeTerm(this, "merchelloEmail_placeholderListItemText", "List item"),
                                    )}>
                                  ${localizeTerm(this, "merchelloEmail_formatBulletListShort", "• List")}
                                </uui-button>
                                <uui-button
                                  compact
                                  look=${this._showLinkPopover ? "primary" : "secondary"}
                                  label=${localizeTerm(this, "merchelloEmail_formatLink", "Insert Link")}
                                  aria-expanded=${this._showLinkPopover ? "true" : "false"}
                                  @click=${() => {
                                    if (this._showLinkPopover) {
                                      this._showLinkPopover = false;
                                    } else {
                                      this._handleOpenLinkPopover();
                                    }
                                  }}>
                                  ${localizeTerm(this, "merchelloEmail_formatLinkShort", "Link")}
                                </uui-button>
                              </div>

                              ${this._showLinkPopover
                                ? html`
                                    <div class="link-popover" role="group" aria-label=${localizeTerm(this, "merchelloEmail_formatLink", "Insert Link")}>
                                      <div class="link-popover-fields">
                                        <uui-input
                                          type="text"
                                          label=${localizeTerm(this, "merchelloEmail_linkUrlLabel", "Link URL")}
                                          placeholder=${localizeTerm(
                                            this,
                                            "merchelloEmail_linkUrlPlaceholder",
                                            "https://example.com or {{store.websiteUrl}}",
                                          )}
                                          .value=${this._linkPopoverUrl}
                                          @input=${(e: Event) => {
                                            this._linkPopoverUrl = (e.target as HTMLInputElement).value;
                                            this._linkPopoverError = null;
                                          }}></uui-input>
                                        <uui-input
                                          type="text"
                                          label=${localizeTerm(this, "merchelloEmail_linkLabelInputLabel", "Link Text")}
                                          placeholder=${localizeTerm(this, "merchelloEmail_placeholderLinkText", "link text")}
                                          .value=${this._linkPopoverLabel}
                                          @input=${(e: Event) => {
                                            this._linkPopoverLabel = (e.target as HTMLInputElement).value;
                                          }}></uui-input>
                                      </div>
                                      ${this._linkPopoverError
                                        ? html`<div class="field-error" role="alert">${this._linkPopoverError}</div>`
                                        : nothing}
                                      <div class="link-popover-actions">
                                        <uui-button
                                          compact
                                          look="secondary"
                                          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                                          @click=${() => {
                                            this._showLinkPopover = false;
                                            this._linkPopoverError = null;
                                          }}>
                                          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                                        </uui-button>
                                        <uui-button
                                          compact
                                          look="primary"
                                          label=${localizeTerm(this, "merchelloEmail_insertLinkAction", "Insert Link")}
                                          @click=${this._handleConfirmInsertLink}>
                                          ${localizeTerm(this, "merchelloEmail_insertLinkAction", "Insert Link")}
                                        </uui-button>
                                      </div>
                                    </div>
                                  `
                                : nothing}
                            `
                          : nothing}
                        <div class="textarea-autocomplete-wrapper">
                          <textarea
                            id="custom-body-editor"
                            class="body-textarea"
                            rows="10"
                            aria-label=${localizeTerm(this, "merchelloEmail_bodyContentLabel", "Body Content")}
                            ?disabled=${!canWriteSettings}
                            .value=${this._formData.bodyContent || ""}
                            placeholder=${localizeTerm(
                              this,
                              "merchelloEmail_bodyContentPlaceholder",
                              "<p>Hi {{invoice.billingAddress.name | there}},</p>\n<p>We have received your order #{{invoice.invoiceNumber}}.</p>",
                            )}
                            @input=${this._handleBodyContentInput}
                            @keydown=${(e: KeyboardEvent) => this._handleTextareaKeyDown("body", e)}
                            @blur=${() => {
                              if (this._textareaAutocompleteTarget === "body") {
                                this._closeTextareaAutocomplete();
                              }
                            }}></textarea>
                          ${this._renderTextareaAutocomplete("body")}
                        </div>
                        ${this._fieldErrors.bodyContent
                          ? html`<div class="field-error" role="alert">${this._fieldErrors.bodyContent}</div>`
                          : nothing}

                        ${canWriteSettings ? this._renderBodyTokenPicker() : nothing}
                      </div>
                    </umb-property-layout>

                    <umb-property-layout
                      orientation="vertical"
                      label=${includeSummaryLabel}
                      description=${localizeTerm(
                        this,
                        "merchelloEmail_includeSummaryDescription",
                        "Automatically include order items & totals, shipment tracking, abandoned cart items, or return details when available for this topic.",
                      )}>
                      <uui-toggle
                        slot="editor"
                        label=${includeSummaryLabel}
                        ?disabled=${!canWriteSettings}
                        .checked=${this._formData.includeOrderSummary ?? true}
                        @change=${this._handleIncludeOrderSummaryChange}>
                        <uui-visually-hidden>${includeSummaryLabel}</uui-visually-hidden>
                      </uui-toggle>
                    </umb-property-layout>

                    <umb-property-layout
                      orientation="vertical"
                      label=${localizeTerm(this, "merchelloEmail_ctaLabel", "Call-to-Action Label")}
                      description=${localizeTerm(
                        this,
                        "merchelloEmail_ctaLabelDescription",
                        "Optional primary button label (leave empty to hide the button). Supports {{token}} expressions.",
                      )}>
                      <merchello-token-autocomplete
                        slot="editor"
                        .value=${this._formData.ctaLabelExpression || ""}
                        .tokens=${prioritizedTokens}
                        ?disabled=${!canWriteSettings}
                        label=${localizeTerm(this, "merchelloEmail_ctaLabel", "Call-to-Action Label")}
                        placeholder=${localizeTerm(this, "merchelloEmail_ctaLabelPlaceholder", "e.g., View Your Order")}
                        @value-changed=${this._handleCtaLabelExpressionChange}>
                      </merchello-token-autocomplete>
                    </umb-property-layout>

                    <umb-property-layout
                      orientation="vertical"
                      label=${localizeTerm(this, "merchelloEmail_ctaUrlLabel", "Call-to-Action URL")}
                      description=${localizeTerm(
                        this,
                        "merchelloEmail_ctaUrlDescription",
                        "Destination URL for the button (https://, http://, mailto:, or a {{token}} expression).",
                      )}>
                      <merchello-token-autocomplete
                        slot="editor"
                        .value=${this._formData.ctaUrlExpression || ""}
                        .tokens=${prioritizedTokens}
                        ?disabled=${!canWriteSettings}
                        label=${localizeTerm(this, "merchelloEmail_ctaUrlLabel", "Call-to-Action URL")}
                        placeholder=${localizeTerm(
                          this,
                          "merchelloEmail_ctaUrlPlaceholder",
                          "e.g., {{store.websiteUrl}} or {{shipment.trackingUrl}}",
                        )}
                        @value-changed=${this._handleCtaUrlExpressionChange}>
                      </merchello-token-autocomplete>
                    </umb-property-layout>

                    <umb-property-layout
                      orientation="vertical"
                      label=${localizeTerm(this, "merchelloEmail_footerCopyLabel", "Per-Email Footer Copy")}
                      description=${localizeTerm(
                        this,
                        "merchelloEmail_footerCopyDescription",
                        "Optional note rendered above the store footer and social links. Supports {{token}} expressions.",
                      )}>
                      <div slot="editor" class="rich-body-editor">
                        <div class="textarea-autocomplete-wrapper">
                          <textarea
                            id="custom-footer-editor"
                            class="footer-textarea"
                            rows="3"
                            aria-label=${localizeTerm(this, "merchelloEmail_footerCopyLabel", "Per-Email Footer Copy")}
                            ?disabled=${!canWriteSettings}
                            .value=${this._formData.footerCopyExpression || ""}
                            placeholder=${localizeTerm(
                              this,
                              "merchelloEmail_footerCopyPlaceholder",
                              "e.g., Questions about your order? Reply directly to this email.",
                            )}
                            @input=${this._handleFooterCopyChange}
                            @keydown=${(e: KeyboardEvent) => this._handleTextareaKeyDown("footer", e)}
                            @blur=${() => {
                              if (this._textareaAutocompleteTarget === "footer") {
                                this._closeTextareaAutocomplete();
                              }
                            }}></textarea>
                          ${this._renderTextareaAutocomplete("footer")}
                        </div>
                        ${canWriteSettings && footerQuickTokens.length > 0
                          ? html`
                              <div class="footer-token-row">
                                <span class="inline-token-picker-label">
                                  ${localizeTerm(
                                    this,
                                    "merchelloEmail_insertFooterTokenPrompt",
                                    "Insert token into footer:",
                                  )}
                                </span>
                                <div class="token-chips">
                                  ${footerQuickTokens.map(
                                    (token) => html`
                                      <button
                                        type="button"
                                        class="token-chip"
                                        title=${token.description || token.displayName}
                                        @click=${() => this._insertIntoFooterEditor(`{{${token.path}}}`)}>
                                        <code>{{${token.path}}}</code>
                                      </button>
                                    `,
                                  )}
                                </div>
                              </div>
                            `
                          : nothing}
                      </div>
                    </umb-property-layout>
                  `
                : html`
                    <div class="custom-copy-inactive-note">
                      <p>
                        ${localizeTerm(
                          this,
                          "merchelloEmail_razorModeSummary",
                          "This email currently renders using the selected Razor MJML template. Store Email Theme colours, header logo, footer text, and social links configured in Store Settings still apply automatically.",
                        )}
                      </p>
                    </div>
                  `}
            </uui-box>
          </div>

          <div class="content-preview-column">
            <uui-box>
              <div class="live-preview-header" slot="header">
                <span>${localizeTerm(this, "merchelloEmail_livePreviewHeadline", "Live Preview")}</span>
                <div class="live-preview-controls">
                  <uui-button
                    compact
                    look=${this._previewViewport === "desktop" ? "primary" : "secondary"}
                    aria-pressed=${this._previewViewport === "desktop" ? "true" : "false"}
                    label=${localizeTerm(this, "merchelloEmail_viewportDesktop", "Desktop")}
                    @click=${() => {
                      this._previewViewport = "desktop";
                    }}>
                    ${localizeTerm(this, "merchelloEmail_viewportDesktop", "Desktop")}
                  </uui-button>
                  <uui-button
                    compact
                    look=${this._previewViewport === "mobile" ? "primary" : "secondary"}
                    aria-pressed=${this._previewViewport === "mobile" ? "true" : "false"}
                    label=${localizeTerm(this, "merchelloEmail_viewportMobile", "Mobile")}
                    @click=${() => {
                      this._previewViewport = "mobile";
                    }}>
                    ${localizeTerm(this, "merchelloEmail_viewportMobile", "Mobile")}
                  </uui-button>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
                    ?disabled=${!this._canPreview() || this._isLoadingLivePreview}
                    @click=${() => this._scheduleLivePreview(true)}>
                    <uui-icon name="icon-refresh"></uui-icon>
                  </uui-button>
                </div>
              </div>

              ${!this._canPreview()
                ? html`
                    <p class="live-preview-empty">
                      ${localizeTerm(
                        this,
                        "merchelloEmail_selectTopicAndTemplateFirst",
                        "Select a topic and template first.",
                      )}
                    </p>
                  `
                : html`
                    ${this._livePreview?.subject
                      ? html`
                          <div class="live-preview-subject">
                            <strong>${localizeTerm(this, "merchelloEmail_subjectLabel", "Subject")}:</strong>
                            <span>${this._livePreview.subject}</span>
                          </div>
                        `
                      : nothing}

                    ${this._livePreview?.warnings && this._livePreview.warnings.length > 0
                      ? html`
                          <div class="inline-warning" role="status">
                            <uui-icon name="icon-alert"></uui-icon>
                            <ul>
                              ${this._livePreview.warnings.map((w) => html`<li>${w}</li>`)}
                            </ul>
                          </div>
                        `
                      : nothing}

                    ${this._livePreviewError
                      ? html`
                          <div class="inline-warning" role="alert">
                            <uui-icon name="icon-alert"></uui-icon>
                            <span>${this._livePreviewError}</span>
                          </div>
                        `
                      : nothing}

                    <div class="live-preview-frame-shell ${this._previewViewport === "mobile" ? "mobile" : ""}">
                      ${this._isLoadingLivePreview
                        ? html`<div class="live-preview-loading"><uui-loader></uui-loader></div>`
                        : nothing}
                      ${this._livePreview?.body
                        ? html`
                            <iframe
                              class="live-preview-iframe"
                              sandbox=""
                              title=${localizeTerm(this, "merchelloEmail_livePreviewHeadline", "Live Preview")}
                              .srcdoc=${this._livePreview.body}></iframe>
                          `
                        : nothing}
                    </div>
                  `}
            </uui-box>
          </div>
        </div>
      </div>
    `;
  }

  private _renderTopicOptions(disabled: boolean): unknown {
    const options: Array<{ name: string; value: string; selected: boolean }> = [
      {
        name: localizeTerm(this, "merchelloEmail_selectTopicOption", "Select a topic..."),
        value: "",
        selected: !this._formData.topic,
      },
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
      <uui-select
        label=${localizeTerm(this, "merchelloEmail_colTopic", "Topic")}
        ?disabled=${disabled}
        .options=${options}
        @change=${this._handleTopicChange}></uui-select>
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

    const compatibleGroup = localizeTerm(
      this,
      "merchelloEmail_compatibleTemplatesGroup",
      "Compatible Templates",
    );
    const otherGroup = localizeTerm(this, "merchelloEmail_otherTemplatesGroup", "Other Templates");

    const options: Array<{ name: string; value: string; selected: boolean; group?: string }> = [
      {
        name: localizeTerm(this, "merchelloEmail_selectTemplateOption", "Select a template..."),
        value: "",
        selected: !this._formData.templatePath,
      },
    ];

    for (const template of compatible) {
      options.push({
        name: this._formatTemplateLabel(template, true),
        value: template.path,
        selected: this._formData.templatePath === template.path,
        group: compatibleGroup,
      });
    }

    for (const template of others) {
      options.push({
        name: this._formatTemplateLabel(template, false),
        value: template.path,
        selected: this._formData.templatePath === template.path,
        group: compatible.length > 0 ? otherGroup : undefined,
      });
    }

    // Preserve a manually configured/custom template path not currently in discovery list
    if (
      this._formData.templatePath &&
      !this._templates.some((t) => t.path === this._formData.templatePath)
    ) {
      options.push({
        name: localizeTerm(
          this,
          "merchelloEmail_templateNotFoundOption",
          "%0% (Not found)",
          this._formData.templatePath,
        ),
        value: this._formData.templatePath,
        selected: true,
      });
    }

    return html`
      <uui-select
        label=${localizeTerm(this, "merchelloEmail_colTemplate", "Template")}
        ?disabled=${disabled}
        .options=${options}
        @change=${this._handleTemplateChange}></uui-select>
    `;
  }

  private _renderDetailsTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const mismatchWarning = this._getTemplateMismatchWarning();
    const descriptionLabel = localizeTerm(this, "merchelloCommon_description", "Description");
    const enabledLabel = localizeTerm(this, "merchelloCommon_enabled", "Enabled");
    const sendTestLabel = localizeTerm(this, "merchelloEmail_sendTest", "Send Test");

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

      <uui-box
        headline=${localizeTerm(this, "merchelloEmail_emailConfigHeadline", "Email Configuration")}>
        <umb-property-layout
          label=${descriptionLabel}
          description=${localizeTerm(
            this,
            "merchelloEmail_descriptionHint",
            "Optional description for this email",
          )}>
          <uui-textarea
            slot="editor"
            label=${descriptionLabel}
            ?disabled=${!canWriteSettings}
            .value=${this._formData.description || ""}
            @input=${this._handleDescriptionChange}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_descriptionPlaceholder",
              "Describe when this email is sent...",
            )}>
          </uui-textarea>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_colTopic", "Topic")}
          description=${localizeTerm(
            this,
            "merchelloEmail_topicHint",
            "The notification event that triggers this email",
          )}
          mandatory>
          <div slot="editor">
            ${this._renderTopicOptions(!canWriteSettings)}
            ${this._fieldErrors.topic
              ? html`<div class="field-error">${this._fieldErrors.topic}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_colTemplate", "Template")}
          description=${localizeTerm(
            this,
            "merchelloEmail_templateHint",
            "Built-in MJML templates are marked ★ when compatible with the selected topic. Override any template under /Views/Emails/.",
          )}
          ?mandatory=${!this._formData.useCustomCopy}>
          <div slot="editor">
            ${this._renderTemplateOptions(!canWriteSettings)}
            ${this._fieldErrors.templatePath
              ? html`<div class="field-error">${this._fieldErrors.templatePath}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_toLabel", "To")}
          description=${localizeTerm(
            this,
            "merchelloEmail_toHint",
            "Recipient email address expression. Type {{ for tokens or use {{token | fallback}}.",
          )}
          mandatory>
          <div slot="editor">
            <merchello-token-autocomplete
              .value=${this._formData.toExpression || ""}
              .tokens=${this._availableTokens}
              ?disabled=${!canWriteSettings}
              label=${localizeTerm(this, "merchelloEmail_toExpressionAria", "To expression")}
              placeholder=${localizeTerm(
                this,
                "merchelloEmail_toPlaceholder",
                "e.g., {{invoice.billingAddress.email}}",
              )}
              @value-changed=${this._handleToExpressionChange}>
            </merchello-token-autocomplete>
            ${this._fieldErrors.toExpression
              ? html`<div class="field-error">${this._fieldErrors.toExpression}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_subjectLabel", "Subject")}
          description=${localizeTerm(
            this,
            "merchelloEmail_subjectHint",
            "Email subject line expression. Type {{ for tokens or use {{token | fallback}}.",
          )}
          mandatory>
          <div slot="editor">
            <merchello-token-autocomplete
              .value=${this._formData.subjectExpression || ""}
              .tokens=${this._availableTokens}
              ?disabled=${!canWriteSettings}
              label=${localizeTerm(
                this,
                "merchelloEmail_subjectExpressionAria",
                "Subject expression",
              )}
              placeholder=${localizeTerm(
                this,
                "merchelloEmail_subjectPlaceholder",
                "e.g., Order #{{invoice.invoiceNumber}} Confirmed",
              )}
              @value-changed=${this._handleSubjectExpressionChange}>
            </merchello-token-autocomplete>
            ${this._fieldErrors.subjectExpression
              ? html`<div class="field-error">${this._fieldErrors.subjectExpression}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${enabledLabel}
          description=${localizeTerm(
            this,
            "merchelloEmail_enabledHint",
            "Enable or disable this email",
          )}>
          <uui-toggle
            slot="editor"
            label=${enabledLabel}
            ?disabled=${!canWriteSettings}
            .checked=${this._formData.enabled ?? true}
            @change=${this._handleEnabledChange}>
            <uui-visually-hidden>${enabledLabel}</uui-visually-hidden>
          </uui-toggle>
        </umb-property-layout>
      </uui-box>

      ${this._availableTokens.length > 0
        ? html`
            <uui-box>
              <div class="token-helper-header" slot="header">
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloEmail_availableTokensCount",
                    "Available Tokens (%0%)",
                    this._availableTokens.length,
                  )}
                </span>
                <uui-button
                  compact
                  look="secondary"
                  label=${this._showTokenHelper
                    ? localizeTerm(this, "merchelloEmail_hideTokensAria", "Hide tokens")
                    : localizeTerm(this, "merchelloEmail_showTokensAria", "Show tokens")}
                  @click=${() => { this._showTokenHelper = !this._showTokenHelper; }}>
                  ${this._showTokenHelper
                    ? localizeTerm(this, "merchelloEmail_hide", "Hide")
                    : localizeTerm(
                        this,
                        "merchelloEmail_browseAndCopyTokens",
                        "Browse & Copy Tokens",
                      )}
                </uui-button>
              </div>
              ${this._showTokenHelper
                ? html`
                    <p class="tokens-description">
                      ${localizeTerm(
                        this,
                        "merchelloEmail_tokensClickToCopyPrefix",
                        "Click any token to copy it to your clipboard, or type",
                      )}
                      <code>{{</code>
                      ${localizeTerm(
                        this,
                        "merchelloEmail_tokensClickToCopySuffix",
                        "directly in any field.",
                      )}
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
                      ${localizeTerm(
                        this,
                        "merchelloEmail_tokensAutocompleteHintPrefix",
                        "Type",
                      )}
                      <code>{{</code>
                      ${localizeTerm(
                        this,
                        "merchelloEmail_tokensAutocompleteHintSuffix",
                        'in any expression field for autocomplete, or click "Browse & Copy Tokens" to view all %0% tokens for this topic.',
                        this._availableTokens.length,
                      )}
                    </p>
                  `}
            </uui-box>
          `
        : nothing}

      <uui-box
        headline=${localizeTerm(this, "merchelloEmail_previewAndTestHeadline", "Preview & Test")}>
        <div class="test-email-row">
          ${!this._isNew && canWriteSettings
            ? html`
                <uui-input
                  type="email"
                  .value=${this._testEmailRecipient}
                  @input=${(e: Event) => {
                    this._testEmailRecipient = (e.target as HTMLInputElement).value;
                  }}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloEmail_enterRecipientPlaceholder",
                    "Enter recipient email...",
                  )}
                  label=${localizeTerm(this, "merchelloEmail_testRecipientAria", "Test recipient")}>
                </uui-input>
                <uui-button
                  look="secondary"
                  label=${sendTestLabel}
                  ?disabled=${!this._testEmailRecipient.trim() || this._isSendingTest}
                  @click=${this._handleSendTest}>
                  ${this._isSendingTest
                    ? localizeTerm(this, "merchelloCommon_sending", "Sending...")
                    : sendTestLabel}
                </uui-button>
              `
            : nothing}
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloEmail_previewEmailAria", "Preview Email")}
            ?disabled=${!this._canPreview()}
            @click=${this._handlePreview}>
            <uui-icon name="icon-eye"></uui-icon>
            ${this._isNew || this._isDirty
              ? localizeTerm(this, "merchelloEmail_previewDraft", "Preview Draft")
              : localizeTerm(this, "merchelloCommon_preview", "Preview")}
          </uui-button>
        </div>
      </uui-box>

      ${!this._isNew && this._email?.id
        ? html`
            <merchello-email-translation-panel
              .emailConfigurationId=${this._email.id}
              .defaultSubject=${this._formData.subjectExpression ?? ""}
              .defaultTemplatePath=${this._formData.templatePath ?? ""}
              ?canWrite=${canWriteSettings}
            ></merchello-email-translation-panel>
          `
        : nothing}
    `;
  }

  private _renderAdvancedTab(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      ${this._renderTopicDataWarning()}

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloEmail_senderAndRecipientsHeadline",
          "Sender & Recipients",
        )}>
        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_fromLabel", "From")}
          description=${localizeTerm(
            this,
            "merchelloEmail_fromHint",
            "Override the default sender address. Leave empty to use Store Settings default.",
          )}>
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.fromExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label=${localizeTerm(this, "merchelloEmail_fromExpressionAria", "From expression")}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_fromPlaceholder",
              "e.g., noreply@store.com or {{store.email}}",
            )}
            @value-changed=${this._handleFromExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_replyToLabel", "Reply-To")}
          description=${localizeTerm(
            this,
            "merchelloEmail_replyToHint",
            "Optional Reply-To address expression. Overrides the store default Reply-To address.",
          )}>
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.replyToExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label=${localizeTerm(
              this,
              "merchelloEmail_replyToExpressionAria",
              "Reply-To expression",
            )}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_replyToPlaceholder",
              "e.g., support@store.com or {{store.email}}",
            )}
            @value-changed=${this._handleReplyToExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_ccLabel", "CC")}
          description=${localizeTerm(
            this,
            "merchelloEmail_ccHint",
            "Carbon copy recipients. Separate multiple addresses with commas.",
          )}>
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.ccExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label=${localizeTerm(this, "merchelloEmail_ccExpressionAria", "CC expression")}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_ccPlaceholder",
              "e.g., manager@store.com",
            )}
            @value-changed=${this._handleCcExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloEmail_bccLabel", "BCC")}
          description=${localizeTerm(
            this,
            "merchelloEmail_bccHint",
            "Blind carbon copy recipients. Separate multiple addresses with commas.",
          )}>
          <merchello-token-autocomplete
            slot="editor"
            .value=${this._formData.bccExpression || ""}
            .tokens=${this._availableTokens}
            ?disabled=${!canWriteSettings}
            label=${localizeTerm(this, "merchelloEmail_bccExpressionAria", "BCC expression")}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_bccPlaceholder",
              "e.g., archive@store.com",
            )}
            @value-changed=${this._handleBccExpressionChange}>
          </merchello-token-autocomplete>
        </umb-property-layout>
      </uui-box>

      ${this._availableAttachments.length > 0
        ? html`
            <uui-box
              headline=${localizeTerm(this, "merchelloEmail_attachmentsHeadline", "Attachments")}>
              <p class="attachments-description">
                ${localizeTerm(
                  this,
                  "merchelloEmail_attachmentsDescription",
                  "Select files to attach to this email. Attachments are generated dynamically based on the notification data.",
                )}
              </p>
              <div class="attachments-list">
                ${this._availableAttachments.map(
                  (attachment) => html`
                    <div class="attachment-item">
                      <uui-checkbox
                        label=${localizeTerm(
                          this,
                          "merchelloEmail_attachAria",
                          "Attach %0%",
                          attachment.displayName,
                        )}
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
              <uui-box
                headline=${localizeTerm(this, "merchelloEmail_attachmentsHeadline", "Attachments")}>
                <p class="no-attachments">
                  ${localizeTerm(
                    this,
                    "merchelloEmail_noAttachmentsForTopic",
                    "No attachments available for this topic.",
                  )}
                </p>
              </uui-box>
            `
          : nothing}

      ${this._availableTokens.length > 0
        ? html`
            <uui-box
              headline=${localizeTerm(
                this,
                "merchelloEmail_availableTokensHeadline",
                "Available Tokens",
              )}>
              <p class="tokens-description">
                ${localizeTerm(
                  this,
                  "merchelloEmail_tokensAdvancedPrefix",
                  "Click any token to copy it, or type",
                )}
                <code>{{</code>
                ${localizeTerm(
                  this,
                  "merchelloEmail_tokensAdvancedSuffix",
                  "in any expression field for autocomplete.",
                )}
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
      {
        name: localizeTerm(this, "merchelloEmail_allStatuses", "All statuses"),
        value: "",
        selected: this._deliveriesStatusFilter === "",
      },
      {
        name: localizeTerm(this, "merchelloStatus_succeeded", "Succeeded"),
        value: "2",
        selected: this._deliveriesStatusFilter === "2",
      },
      {
        name: localizeTerm(this, "merchelloStatus_failed", "Failed"),
        value: "3",
        selected: this._deliveriesStatusFilter === "3",
      },
      {
        name: localizeTerm(this, "merchelloEmail_retryingStatus", "Retrying"),
        value: "4",
        selected: this._deliveriesStatusFilter === "4",
      },
      {
        name: localizeTerm(this, "merchelloStatus_pending", "Pending"),
        value: "0",
        selected: this._deliveriesStatusFilter === "0",
      },
      {
        name: localizeTerm(this, "merchelloStatus_abandoned", "Abandoned"),
        value: "5",
        selected: this._deliveriesStatusFilter === "5",
      },
    ];
    const pagination: PaginationState = {
      page: this._deliveriesPage,
      pageSize: 20,
      totalItems: this._deliveriesTotalItems,
      totalPages: this._deliveriesTotalPages,
    };

    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloEmail_deliveryHistoryHeadline", "Delivery History")}>
        <div class="deliveries-toolbar">
          <uui-select
            label=${localizeTerm(
              this,
              "merchelloEmail_filterDeliveryStatusAria",
              "Filter delivery status",
            )}
            .options=${statusOptions}
            @change=${this._handleDeliveriesStatusChange}>
          </uui-select>
          <uui-button
            look="secondary"
            label=${localizeTerm(
              this,
              "merchelloEmail_refreshDeliveriesAria",
              "Refresh deliveries",
            )}
            ?disabled=${this._isLoadingDeliveries}
            @click=${() => void this._loadDeliveries()}>
            <uui-icon name="icon-refresh"></uui-icon>
            ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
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
              ? html`<p class="no-attachments">${localizeTerm(
                  this,
                  "merchelloEmail_noDeliveriesRecorded",
                  "No deliveries recorded yet for this email configuration.",
                )}</p>`
              : html`
                  <div class="table-container deliveries-table-wrapper">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloEmail_colRecipient", "Recipient")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloEmail_subjectLabel", "Subject")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloEmail_colAttempts", "Attempts")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
                        <uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._deliveries.map(
                        (delivery) => html`
                          <uui-table-row
                            class="clickable-row"
                            tabindex="0"
                            @click=${() => void this._handleOpenDelivery(delivery)}
                            @keydown=${(e: KeyboardEvent) => this._handleDeliveryRowKeydown(e, delivery)}>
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
                                .label=${localizeStatusLabel(
                                  this,
                                  delivery.statusDisplay,
                                  delivery.statusCssClass,
                                )}>
                              </merchello-status-badge>
                            </uui-table-cell>
                            <uui-table-cell class="tabular">${delivery.attemptNumber}</uui-table-cell>
                            <uui-table-cell>${formatRelativeDate(delivery.dateSent ?? delivery.dateCreated)}</uui-table-cell>
                            <uui-table-cell class="actions-cell">
                              <uui-button
                                compact
                                look="secondary"
                                label=${localizeTerm(
                                  this,
                                  "merchelloEmail_inspectDeliveryAria",
                                  "Inspect delivery",
                                )}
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
                                      label=${localizeTerm(
                                        this,
                                        "merchelloEmail_retryDeliveryAria",
                                        "Retry delivery",
                                      )}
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

    const backToEmailsLabel = localizeTerm(this, "merchelloEmail_backToEmails", "Back to Emails");

    if (this._workspaceError) {
      return html`
        <div class="load-error">
          <uui-icon name="icon-alert"></uui-icon>
          <h2>${localizeTerm(
            this,
            "merchelloEmail_unableToLoadHeadline",
            "Unable to load email configuration",
          )}</h2>
          <p>${this._workspaceError}</p>
          <uui-button look="secondary" href=${this._getEmailsListHref()} label=${backToEmailsLabel}>
            ${backToEmailsLabel}
          </uui-button>
        </div>
      `;
    }

    if (!this._email) {
      return html`
        <div class="load-error">
          <uui-icon name="icon-alert"></uui-icon>
          <h2>${localizeTerm(
            this,
            "merchelloEmail_notFoundHeadline",
            "Email configuration not found",
          )}</h2>
          <p>${localizeTerm(
            this,
            "merchelloEmail_notFoundMessage",
            "The requested email configuration could not be found.",
          )}</p>
          <uui-button look="secondary" href=${this._getEmailsListHref()} label=${backToEmailsLabel}>
            ${backToEmailsLabel}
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
          label=${backToEmailsLabel}
          class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <div id="header" slot="header">
          <umb-icon name="icon-mailbox"></umb-icon>
          <uui-input
            id="name-input"
            label=${localizeTerm(this, "merchelloEmail_emailNameAria", "Email name")}
            ?disabled=${!canWriteSettings}
            .value=${this._formData.name || ""}
            @input=${this._handleNameChange}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_enterEmailNamePlaceholder",
              "Enter email name...",
            )}
            ?invalid=${!!this._fieldErrors.name}>
          </uui-input>
          ${this._isDirty && canWriteSettings
            ? html`<uui-tag color="warning" look="secondary">${localizeTerm(
                this,
                "merchelloEmail_unsavedChangesTag",
                "Unsaved changes",
              )}</uui-tag>`
            : nothing}
          <uui-button
            look="outline"
            compact
            href=${getStoreSettingsTabHref("email")}
            label=${localizeTerm(this, "merchelloEmail_storeEmailTheme", "Store Email Theme")}>
            <uui-icon name="icon-palette"></uui-icon>
            ${localizeTerm(this, "merchelloEmail_storeEmailTheme", "Store Email Theme")}
          </uui-button>
        </div>

        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <div class="tab-content">
            ${this._renderCrossTabErrorBanner()}
            ${this._renderActiveTabContent()}
          </div>
        </umb-body-layout>

        ${canWriteSettings
          ? html`
              <umb-footer-layout slot="footer">
                <uui-button
                  slot="actions"
                  look="secondary"
                  label=${localizeTerm(this, "merchelloEmail_previewEmailAria", "Preview Email")}
                  ?disabled=${!this._canPreview()}
                  @click=${this._handlePreview}>
                  <uui-icon name="icon-eye"></uui-icon>
                  ${this._isNew || this._isDirty
                    ? localizeTerm(this, "merchelloEmail_previewDraft", "Preview Draft")
                    : localizeTerm(this, "merchelloCommon_preview", "Preview")}
                </uui-button>
                <uui-button
                  slot="actions"
                  label=${this._isNew
                    ? localizeTerm(this, "merchelloEmail_createEmailAria", "Create email")
                    : localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")}
                  look="primary"
                  color="positive"
                  @click=${this._handleSave}
                  ?disabled=${this._isSaving}>
                  ${this._isSaving
                    ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                    : this._isNew
                      ? localizeTerm(this, "merchelloEmail_createEmailButton", "Create Email")
                      : localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")}
                </uui-button>
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
      :host {
        display: block;
        height: 100%;
        --uui-tab-background: var(--uui-color-surface);
      }

      .back-button {
        margin-inline-end: var(--uui-size-space-2);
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
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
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
        margin-inline-end: var(--uui-size-space-1);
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
        text-align: end;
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
        margin-inline-start: 26px;
      }

      .no-attachments {
        color: var(--uui-color-text-alt);
        font-style: italic;
        margin: 0;
      }

      .inline-info {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-default-standalone);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        font-size: var(--uui-type-small-size);
      }

      .content-customizer-container {
        container-type: inline-size;
      }

      .content-customizer-grid {
        display: grid;
        grid-template-columns: minmax(0, 1.15fr) minmax(0, 0.85fr);
        gap: var(--uui-size-layout-1);
        align-items: start;
      }

      .content-editor-column {
        min-width: 0;
      }

      .content-preview-column {
        position: sticky;
        top: var(--uui-size-space-4);
        min-width: 0;
      }

      .content-preview-column .inline-warning {
        min-width: 0;
        max-width: 100%;
        box-sizing: border-box;
        overflow-wrap: anywhere;
        word-break: break-word;
      }

      .content-preview-column .inline-warning ul {
        margin: 0;
        padding-inline-start: 1.25rem;
        min-width: 0;
        overflow-wrap: anywhere;
      }

      .content-preview-column .inline-warning span,
      .content-preview-column .inline-warning li {
        overflow-wrap: anywhere;
        word-break: break-word;
      }

      .custom-copy-toggle-row {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
      }

      .custom-copy-actions {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .rich-body-editor {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .formatting-toolbar {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-1);
      }

      .body-textarea,
      .footer-textarea {
        width: 100%;
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
        font-size: 0.85rem;
        line-height: 1.5;
        resize: vertical;
        box-sizing: border-box;
      }

      .body-textarea {
        min-height: 200px;
      }

      .footer-textarea {
        min-height: 76px;
      }

      .textarea-autocomplete-wrapper {
        position: relative;
      }

      .textarea-autocomplete-dropdown {
        position: absolute;
        top: 100%;
        inset-inline: 0;
        max-height: 220px;
        overflow-y: auto;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        box-shadow: var(--uui-shadow-depth-3);
        z-index: 20;
        margin-top: 2px;
      }

      .textarea-autocomplete-item {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        cursor: pointer;
        border-bottom: 1px solid var(--uui-color-border);
        font-size: var(--uui-type-small-size);
      }

      .textarea-autocomplete-item:last-child {
        border-bottom: none;
      }

      .textarea-autocomplete-item:hover,
      .textarea-autocomplete-item.selected {
        background: var(--uui-color-surface-emphasis);
      }

      .link-popover {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .link-popover-fields {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
        gap: var(--uui-size-space-2);
      }

      .link-popover-fields uui-input {
        width: 100%;
      }

      .link-popover-actions {
        display: flex;
        justify-content: flex-end;
        gap: var(--uui-size-space-2);
      }

      .inline-token-picker {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .inline-token-picker-top {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .token-search-input {
        min-width: 180px;
        flex: 0 1 240px;
      }

      .token-group-section {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .token-group-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
      }

      .token-group-title {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text);
      }

      .token-empty-hint {
        margin: 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        font-style: italic;
      }

      .footer-token-row {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .inline-token-picker-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .token-chips.compact {
        max-height: 140px;
        overflow-y: auto;
      }

      .custom-copy-inactive-note {
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .custom-copy-inactive-note p {
        margin: 0;
      }

      .live-preview-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        width: 100%;
        flex-wrap: wrap;
      }

      .live-preview-controls {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-1);
      }

      .live-preview-subject {
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
        display: flex;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .live-preview-frame-shell {
        position: relative;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        overflow-x: auto;
        overflow-y: hidden;
        min-height: 540px;
        display: flex;
        justify-content: center;
      }

      .live-preview-frame-shell.mobile .live-preview-iframe {
        width: 375px;
        max-width: 100%;
        border-inline-start: 1px solid var(--uui-color-border);
        border-inline-end: 1px solid var(--uui-color-border);
        box-shadow: 0 2px 10px rgba(0, 0, 0, 0.08);
      }

      .live-preview-iframe {
        width: 100%;
        height: 580px;
        border: none;
        background: #ffffff;
      }

      .live-preview-loading {
        position: absolute;
        inset: 0;
        display: flex;
        align-items: center;
        justify-content: center;
        background: color-mix(in srgb, var(--uui-color-surface) 75%, transparent);
        z-index: 2;
      }

      .live-preview-empty {
        color: var(--uui-color-text-alt);
        margin: 0;
      }

      @container (max-width: 1080px) {
        .content-customizer-grid {
          grid-template-columns: 1fr;
        }

        .content-preview-column {
          position: static;
        }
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
