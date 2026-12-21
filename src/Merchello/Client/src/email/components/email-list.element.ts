import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  EmailConfigurationDto,
  EmailConfigurationListParams,
  EmailSmtpStatusDto,
  EmailTopicCategoryDto,
} from "@email/types/email.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings, isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import {
  getStoreSettingsTabHref,
  navigateToEmailCreate,
  navigateToEmailDetail,
} from "@shared/utils/navigation.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

type EnabledFilterValue = "all" | "enabled" | "disabled";
type EmailSortValue = "name:asc" | "topic:asc" | "lastsentutc:desc" | "datemodified:desc";

@customElement("merchello-email-list")
export class MerchelloEmailListElement extends UmbElementMixin(LitElement) {
  @state() private _emails: EmailConfigurationDto[] = [];
  @state() private _categories: EmailTopicCategoryDto[] = [];
  @state() private _smtpStatus: EmailSmtpStatusDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _searchInputValue = "";
  @state() private _searchTerm = "";
  @state() private _selectedCategory: string | null = null;
  @state() private _enabledFilter: EnabledFilterValue = "all";
  @state() private _sortValue: EmailSortValue = "name:asc";
  @state() private _isDeletingEmailId: string | null = null;
  @state() private _isTogglingEmailIds = new Set<string>();
  @state() private _isCreatingStarters = false;
  @state() private _isSimpleMode = isSimpleMode();

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #unsubscribeStoreSettings?: () => void;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestToken = 0;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  #handleStoreChanged = (): void => {
    this._page = 1;
    void this._initializeAndLoad();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener("merchello:store-changed", this.#handleStoreChanged);
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._isSimpleMode = settings.isSimpleMode;
    });
    void this._initializeAndLoad();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener("merchello:store-changed", this.#handleStoreChanged);
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    try {
      const settings = await getStoreSettings();
      if (!this.#isConnected) return;
      this._pageSize = settings.defaultPaginationPageSize;
    } catch {
      // Keep default page size
    }

    const [categoriesResult, smtpResult] = await Promise.all([
      MerchelloApi.getEmailTopicsGrouped(),
      MerchelloApi.getEmailSmtpStatus(),
    ]);
    if (!this.#isConnected) return;

    if (categoriesResult.data) {
      this._categories = categoriesResult.data;
    }
    if (categoriesResult.error) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloEmail_categoriesUnavailableHeadline",
            "Categories unavailable",
          ),
          message: categoriesResult.error.message,
        },
      });
    }
    if (smtpResult.data) {
      this._smtpStatus = smtpResult.data;
    }

    await this._loadEmails();
  }

  private async _loadEmails(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;
    const requestToken = ++this.#loadRequestToken;

    const [sortBy, sortDirection] = this._sortValue.split(":");
    const params: EmailConfigurationListParams = {
      page: this._page,
      pageSize: this._pageSize,
      sortBy,
      sortDirection,
    };

    if (this._searchTerm.trim()) {
      params.searchTerm = this._searchTerm.trim();
    }

    if (this._selectedCategory) {
      params.category = this._selectedCategory;
    }

    if (this._enabledFilter === "enabled") {
      params.enabled = true;
    } else if (this._enabledFilter === "disabled") {
      params.enabled = false;
    }

    const { data, error } = await MerchelloApi.getEmailConfigurations(params);

    if (!this.#isConnected || requestToken !== this.#loadRequestToken) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._emails = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _hasActiveFilters(): boolean {
    return (
      this._searchTerm.trim().length > 0 ||
      this._selectedCategory !== null ||
      this._enabledFilter !== "all"
    );
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._searchInputValue = input.value;

    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }

    this._searchDebounceTimer = setTimeout(() => {
      if (!this.#isConnected) return;
      this._searchTerm = this._searchInputValue;
      this._page = 1;
      void this._loadEmails();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._searchInputValue = "";
    this._searchTerm = "";
    this._page = 1;
    void this._loadEmails();
  }

  private _handleClearFilters(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._searchInputValue = "";
    this._searchTerm = "";
    this._selectedCategory = null;
    this._enabledFilter = "all";
    this._page = 1;
    void this._loadEmails();
  }

  private _handleCategoryChange(category: string | null): void {
    this._selectedCategory = category;
    this._page = 1;
    void this._loadEmails();
  }

  private _handleEnabledFilterChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value as EnabledFilterValue;
    this._enabledFilter = value;
    this._page = 1;
    void this._loadEmails();
  }

  private _handleSortChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value as EmailSortValue;
    this._sortValue = value;
    this._page = 1;
    void this._loadEmails();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadEmails();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleCreateEmail(): void {
    navigateToEmailCreate();
  }

  private async _handleCreateStarterEmails(): Promise<void> {
    if (this._isCreatingStarters) return;

    const createStarterLabel = localizeTerm(
      this,
      "merchelloEmail_createStarterEmailsHeadline",
      "Create Starter Emails",
    );
    const confirmModal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: createStarterLabel,
        content: localizeTerm(
          this,
          "merchelloEmail_createStarterEmailsContent",
          "This creates ready-to-use email configurations for all core store workflows (Order Confirmation, Payments, Shipping, Password Reset, Digital Downloads, Supplier Orders, and Abandoned Cart recovery) using Merchello's built-in MJML templates. Existing topics are never overwritten, and new starter emails start disabled so you can preview and enable them when ready.",
        ),
        confirmLabel: createStarterLabel,
        color: "positive",
      },
    });

    try {
      await confirmModal?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._isCreatingStarters = true;
    const { data, error } = await MerchelloApi.createStarterEmails({ enableByDefault: false });
    if (!this.#isConnected) return;
    this._isCreatingStarters = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloEmail_createStarterEmailsFailedHeadline",
            "Failed to create starter emails",
          ),
          message:
            error?.message ||
            localizeTerm(this, "merchelloEmail_genericError", "An error occurred."),
        },
      });
      return;
    }

    this.#notificationContext?.peek(data.createdCount > 0 ? "positive" : "default", {
      data: {
        headline:
          data.createdCount > 0
            ? localizeTerm(
                this,
                "merchelloEmail_starterEmailsCreatedHeadline",
                "Starter emails created",
              )
            : localizeTerm(
                this,
                "merchelloEmail_starterEmailsUpToDateHeadline",
                "Starter emails up to date",
              ),
        message: data.message,
      },
    });

    await this._loadEmails();
  }

  private _handleEditEmail(email: EmailConfigurationDto): void {
    navigateToEmailDetail(email.id);
  }

  private _isInteractiveElement(event: Event): boolean {
    const interactiveTags = new Set([
      "A",
      "BUTTON",
      "UUI-BUTTON",
      "UUI-TOGGLE",
      "INPUT",
      "UUI-CHECKBOX",
      "SELECT",
      "UUI-SELECT",
    ]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowKeydown(e: KeyboardEvent, email: EmailConfigurationDto, isBusy: boolean): void {
    if (isBusy || (e.key !== "Enter" && e.key !== " ")) {
      return;
    }
    if (this._isInteractiveElement(e)) {
      return;
    }
    e.preventDefault();
    this._handleEditEmail(email);
  }

  private _setTogglingState(emailId: string, isToggling: boolean): void {
    if (isToggling) {
      this._isTogglingEmailIds = new Set([...this._isTogglingEmailIds, emailId]);
      return;
    }

    const next = new Set(this._isTogglingEmailIds);
    next.delete(emailId);
    this._isTogglingEmailIds = next;
  }

  private async _handleToggleEnabled(e: Event, email: EmailConfigurationDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();
    if (this._isDeletingEmailId === email.id || this._isTogglingEmailIds.has(email.id)) {
      return;
    }

    const idx = this._emails.findIndex((item) => item.id === email.id);
    if (idx === -1) return;

    const originalEmails = [...this._emails];
    this._setTogglingState(email.id, true);
    this._emails = [
      ...this._emails.slice(0, idx),
      { ...email, enabled: !email.enabled },
      ...this._emails.slice(idx + 1),
    ];

    try {
      const { error } = await MerchelloApi.toggleEmailConfiguration(email.id);

      if (!this.#isConnected) return;

      if (error) {
        this._emails = originalEmails;
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloEmail_failedHeadline", "Failed"),
            message: error.message,
          },
        });
      }
    } finally {
      this._setTogglingState(email.id, false);
    }
  }

  private async _handleDeleteEmail(e: Event, email: EmailConfigurationDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();
    if (this._isDeletingEmailId === email.id || this._isTogglingEmailIds.has(email.id)) {
      return;
    }

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloEmail_deleteEmailHeadline", "Delete email"),
        content: localizeTerm(
          this,
          "merchelloEmail_deleteEmailContent",
          'Delete "%0%". Any queued deliveries for this configuration will be stopped. This action cannot be undone.',
          email.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._isDeletingEmailId = email.id;

    try {
      const { error } = await MerchelloApi.deleteEmailConfiguration(email.id);

      if (!this.#isConnected) return;
      this._isDeletingEmailId = null;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_deletedHeadline", "Deleted"),
          message: localizeTerm(
            this,
            "merchelloEmail_emailDeletedMessage",
            'Email "%0%" has been deleted.',
            email.name,
          ),
        },
      });
      void this._loadEmails();
    } finally {
      if (this._isDeletingEmailId === email.id) {
        this._isDeletingEmailId = null;
      }
    }
  }

  private _renderSmtpBanner(): unknown {
    if (!this._smtpStatus || this._smtpStatus.isConfigured) {
      return nothing;
    }

    return html`
      <div class="smtp-warning" role="status">
        <uui-icon name="icon-alert"></uui-icon>
        <div class="smtp-warning-text">
          <strong>${localizeTerm(
            this,
            "merchelloEmail_smtpNotConfiguredTitle",
            "SMTP is not configured in Umbraco.",
          )}</strong>
          <span>${this._smtpStatus.message}</span>
        </div>
      </div>
    `;
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <uui-box>
        <div class="error-banner" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button look="secondary" label=${retryLabel} @click=${() => this._loadEmails()}>
            ${retryLabel}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this._hasActiveFilters()) {
      const clearFiltersLabel = localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters");
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloEmail_noEmailsFoundHeadline", "No emails found")}
          message=${localizeTerm(
            this,
            "merchelloEmail_noEmailsFoundMessage",
            "Try adjusting your search or filter.",
          )}>
          <uui-button slot="actions" look="secondary" label=${clearFiltersLabel} @click=${this._handleClearFilters}>
            ${clearFiltersLabel}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const createStarterLabel = localizeTerm(
      this,
      "merchelloEmail_createStarterEmailsHeadline",
      "Create Starter Emails",
    );
    const addCustomEmailLabel = localizeTerm(
      this,
      "merchelloEmail_addCustomEmail",
      "Add Custom Email",
    );

    return html`
      <merchello-empty-state
        icon="icon-mailbox"
        headline=${localizeTerm(
          this,
          "merchelloEmail_noEmailsConfiguredHeadline",
          "No emails configured",
        )}
        message=${localizeTerm(
          this,
          "merchelloEmail_noEmailsConfiguredMessage",
          "Generate starter emails backed by Merchello's built-in responsive MJML templates, or create a custom email from scratch.",
        )}>
        ${canWriteSettings
          ? html`
              <uui-button
                slot="actions"
                look="primary"
                color="positive"
                label=${createStarterLabel}
                ?disabled=${this._isCreatingStarters}
                @click=${this._handleCreateStarterEmails}>
                ${this._isCreatingStarters
                  ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
                  : createStarterLabel}
              </uui-button>
              <uui-button
                slot="actions"
                look="secondary"
                label=${addCustomEmailLabel}
                @click=${this._handleCreateEmail}>
                ${addCustomEmailLabel}
              </uui-button>
            `
          : nothing}
      </merchello-empty-state>
    `;
  }

  private _renderSearchAndFilters(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const enabledOptions = [
      {
        name: localizeTerm(this, "merchelloEmail_allStatuses", "All statuses"),
        value: "all",
        selected: this._enabledFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloEmail_enabledOnly", "Enabled only"),
        value: "enabled",
        selected: this._enabledFilter === "enabled",
      },
      {
        name: localizeTerm(this, "merchelloEmail_disabledOnly", "Disabled only"),
        value: "disabled",
        selected: this._enabledFilter === "disabled",
      },
    ];
    const sortOptions = [
      {
        name: localizeTerm(this, "merchelloEmail_sortNameAsc", "Sort: Name (A–Z)"),
        value: "name:asc",
        selected: this._sortValue === "name:asc",
      },
      {
        name: localizeTerm(this, "merchelloEmail_sortTopicAsc", "Sort: Topic"),
        value: "topic:asc",
        selected: this._sortValue === "topic:asc",
      },
      {
        name: localizeTerm(this, "merchelloEmail_sortLastSentDesc", "Sort: Last Sent"),
        value: "lastsentutc:desc",
        selected: this._sortValue === "lastsentutc:desc",
      },
      {
        name: localizeTerm(
          this,
          "merchelloEmail_sortRecentlyModifiedDesc",
          "Sort: Recently Modified",
        ),
        value: "datemodified:desc",
        selected: this._sortValue === "datemodified:desc",
      },
    ];
    const createStarterLabel = localizeTerm(
      this,
      "merchelloEmail_createStarterEmailsHeadline",
      "Create Starter Emails",
    );
    const addEmailLabel = localizeTerm(this, "merchelloEmail_addEmail", "Add Email");
    const allTabLabel = localizeTerm(this, "merchelloCommon_all", "All");
    const storeEmailThemeLabel = localizeTerm(
      this,
      "merchelloEmail_storeEmailTheme",
      "Store Email Theme",
    );

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              placeholder=${localizeTerm(
                this,
                "merchelloEmail_searchPlaceholder",
                "Search emails...",
              )}
              .value=${this._searchInputValue}
              @input=${this._handleSearchInput}
              label=${localizeTerm(this, "merchelloEmail_searchLabel", "Search emails")}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._searchInputValue
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloEmail_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>

          <div class="filter-controls">
            <uui-select
              label=${localizeTerm(
                this,
                "merchelloEmail_filterByEnabledStatusAria",
                "Filter by enabled status",
              )}
              .options=${enabledOptions}
              @change=${this._handleEnabledFilterChange}>
            </uui-select>
            <uui-select
              label=${localizeTerm(
                this,
                "merchelloEmail_sortConfigurationsAria",
                "Sort email configurations",
              )}
              .options=${sortOptions}
              @change=${this._handleSortChange}>
            </uui-select>
          </div>

          <div class="header-actions">
            <uui-button
              look="outline"
              href=${getStoreSettingsTabHref("email")}
              label=${storeEmailThemeLabel}>
              <uui-icon name="icon-palette"></uui-icon>
              ${storeEmailThemeLabel}
            </uui-button>
            ${canWriteSettings
              ? html`
                  <uui-button
                    look="secondary"
                    label=${createStarterLabel}
                    ?disabled=${this._isCreatingStarters}
                    @click=${this._handleCreateStarterEmails}>
                    ${this._isCreatingStarters
                      ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
                      : createStarterLabel}
                  </uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${addEmailLabel}
                    @click=${this._handleCreateEmail}>
                    ${addEmailLabel}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._categories.length > 0
          ? html`
              <uui-tab-group class="tabs">
                <uui-tab
                  label=${allTabLabel}
                  ?active=${!this._selectedCategory}
                  @click=${() => this._handleCategoryChange(null)}>
                  ${allTabLabel}
                </uui-tab>
                ${this._categories
                  .filter((cat) => {
                    if (!this._isSimpleMode) return true;
                    const normalized = cat.category.toLowerCase();
                    return normalized !== "fulfilment" && normalized !== "fulfillment";
                  })
                  .map(
                    (cat) => html`
                      <uui-tab
                        label=${cat.category}
                        ?active=${this._selectedCategory === cat.category}
                        @click=${() => this._handleCategoryChange(cat.category)}>
                        ${cat.category}
                      </uui-tab>
                    `,
                  )}
              </uui-tab-group>
            `
          : nothing}
      </div>
    `;
  }

  private _renderEmailRow(email: EmailConfigurationDto): unknown {
    const isDeleting = this._isDeletingEmailId === email.id;
    const isToggling = this._isTogglingEmailIds.has(email.id);
    const isBusy = isDeleting || isToggling;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <uui-table-row
        class="clickable ${isBusy ? "busy" : ""}"
        tabindex="0"
        @click=${() => {
          if (!isBusy) {
            this._handleEditEmail(email);
          }
        }}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, email, isBusy)}>
        <uui-table-cell>
          <div class="email-info">
            <span class="email-name">${email.name}</span>
            ${email.description
              ? html`<span class="email-description">${email.description}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <div class="topic-info">
            <span class="topic-name">${email.topicDisplayName || email.topic}</span>
            ${email.topicCategory
              ? html`<span class="topic-category">${email.topicCategory}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          ${email.useCustomCopy && !email.templatePath
            ? html`<uui-tag look="secondary" color="default">${localizeTerm(
                this,
                "merchelloEmail_customCopyTag",
                "Custom Copy",
              )}</uui-tag>`
            : email.templatePath}
        </uui-table-cell>
        <uui-table-cell class="center">
          <uui-toggle
            .checked=${email.enabled}
            ?disabled=${isBusy || !canWriteSettings}
            @click=${(e: Event) => e.stopPropagation()}
            @change=${(e: Event) => this._handleToggleEnabled(e, email)}
            label=${localizeTerm(
              this,
              "merchelloEmail_toggleEnabledAria",
              "Toggle %0% enabled status",
              email.name,
            )}>
            <uui-visually-hidden>
              ${email.enabled
                ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
                : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
            </uui-visually-hidden>
          </uui-toggle>
        </uui-table-cell>
        <uui-table-cell class="center">
          <div class="stats">
            <span class="stat-sent">
              ${localizeTerm(this, "merchelloEmail_sentCount", "%0% sent", email.totalSent)}
            </span>
            ${email.totalFailed > 0
              ? html`<span class="stat-failed">${localizeTerm(
                  this,
                  "merchelloEmail_failedCount",
                  "%0% failed",
                  email.totalFailed,
                )}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell class="last-sent-cell">${email.lastSentUtc ? formatRelativeDate(email.lastSentUtc) : "-"}</uui-table-cell>
        <uui-table-cell>
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              ?disabled=${isBusy}
              label=${localizeTerm(this, "merchelloEmail_editEmailAria", "Edit email %0%", email.name)}
              @click=${(e: Event) => {
                e.stopPropagation();
                this._handleEditEmail(email);
              }}>
              <uui-icon name=${canWriteSettings ? "icon-edit" : "icon-eye"}></uui-icon>
            </uui-button>
            ${canWriteSettings
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    color="danger"
                    ?disabled=${isBusy}
                    label=${localizeTerm(
                      this,
                      "merchelloEmail_deleteEmailAria",
                      "Delete email %0%",
                      email.name,
                    )}
                    @click=${(e: Event) => this._handleDeleteEmail(e, email)}>
                    <uui-icon name=${isDeleting ? "icon-hourglass" : "icon-trash"}></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderEmailsTable(): unknown {
    return html`
      <div class="table-container">
        <uui-table class="emails-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloEmail_colTopic", "Topic")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloEmail_colTemplate", "Template")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloEmail_colStats", "Stats")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloEmail_colLastSent", "Last Sent")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._emails.map((email) => this._renderEmailRow(email))}
        </uui-table>
      </div>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._emails.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderEmailsTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="emails-container layout-container">
          ${this._renderSmtpBanner()}
          ${this._renderSearchAndFilters()}
          ${this._renderContent()}

          ${this._emails.length > 0 && !this._isLoading
            ? html`
                <merchello-pagination
                  .state=${this._getPaginationState()}
                  .disabled=${this._isLoading}
                  @page-change=${this._handlePageChange}>
                </merchello-pagination>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .smtp-warning {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        color: var(--uui-color-text);
      }

      .smtp-warning uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .smtp-warning-text {
        display: flex;
        flex-direction: column;
        gap: 2px;
        font-size: var(--uui-type-small-size);
      }

      .search-box {
        max-width: 340px;
      }

      .filter-controls {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .header-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .emails-container {
        min-width: 0;
        max-width: 100%;
      }

      .tabs {
        max-width: 100%;
        overflow-x: auto;
      }

      .emails-table {
        width: 100%;
      }

      uui-table-head-cell {
        white-space: nowrap;
      }

      uui-table-cell.center,
      .last-sent-cell {
        white-space: nowrap;
      }

      uui-table-head-cell.center,
      uui-table-cell.center {
        text-align: center;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      uui-table-row.clickable:focus-visible {
        background: var(--uui-color-surface-emphasis);
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: -2px;
      }

      uui-table-row.clickable.busy {
        cursor: progress;
      }

      .email-info {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        min-width: 180px;
        max-width: 340px;
        white-space: normal;
      }

      .email-name {
        font-weight: 500;
        color: var(--uui-color-interactive);
      }

      .email-description {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        line-height: 1.35;
      }

      .topic-info {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        min-width: 140px;
        white-space: normal;
      }

      .topic-name {
        font-weight: 500;
      }

      .topic-category {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .stats {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        font-size: var(--uui-type-small-size);
        font-variant-numeric: tabular-nums;
      }

      .stat-sent {
        color: var(--uui-color-positive);
      }

      .stat-failed {
        color: var(--uui-color-danger);
      }

      .actions-header {
        text-align: end;
      }

      .actions-cell {
        display: flex;
        gap: var(--uui-size-space-1);
        justify-content: flex-end;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
        flex-wrap: wrap;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloEmailListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-email-list": MerchelloEmailListElement;
  }
}
