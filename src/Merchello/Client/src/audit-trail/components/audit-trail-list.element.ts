import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import {
  AuditAction,
  ExportFormat,
  type AuditTrailEntryListItemDto,
  type AuditTrailFilterOptionsDto,
  type AuditTrailQueryParams,
} from "@audit-trail/types/audit-trail.types.js";
import { MERCHELLO_AUDIT_ENTRY_DETAIL_MODAL } from "@audit-trail/modals/audit-entry-detail-modal.token.js";
import {
  AUDIT_ACTION_LIST,
  localizeAuditAction,
  localizeAuditEntityType,
  localizeAuditSource,
} from "@audit-trail/utils/audit-trail-localization.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import { getAuditEntityHref } from "@shared/utils/navigation.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-audit-trail-list")
export class MerchelloAuditTrailListElement extends UmbElementMixin(LitElement) {
  @state() private _entries: AuditTrailEntryListItemDto[] = [];
  @state() private _filterOptions: AuditTrailFilterOptionsDto = { entityTypes: [], sources: [] };
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _exportingFormat: ExportFormat | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;

  @state() private _searchTerm = "";
  @state() private _entityType = "";
  @state() private _actionFilter = "";
  @state() private _sourceFilter = "";
  @state() private _fromDate = "";
  @state() private _toDate = "";
  @state() private _correlationId = "";

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  #handleStoreChanged = (): void => {
    this._page = 1;
    void this._initializeAndLoad();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._applyQueryParamsFromUrl();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._initializeAndLoad();
  }

  private _applyQueryParamsFromUrl(): void {
    if (typeof window === "undefined") return;
    const params = new URLSearchParams(window.location.search);
    const searchTerm = params.get("searchTerm")?.trim();
    const entityType = params.get("entityType")?.trim();
    if (searchTerm) {
      this._searchTerm = searchTerm;
    }
    if (entityType) {
      this._entityType = entityType;
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._clearSearchDebounceTimer();
  }

  private _clearSearchDebounceTimer(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize;

    const { data: options } = await MerchelloApi.getAuditTrailFilterOptions();
    if (!this.#isConnected) return;
    if (options) {
      this._filterOptions = options;
    }

    await this._loadEntries();
  }

  private static _localDateToUtcIso(dateStr: string, endOfDay: boolean): string | undefined {
    const parts = dateStr.split("-").map(Number);
    if (parts.length !== 3 || parts.some((n) => Number.isNaN(n))) {
      return undefined;
    }
    const [year, month, day] = parts;
    const localDate = endOfDay
      ? new Date(year, month - 1, day, 23, 59, 59, 999)
      : new Date(year, month - 1, day, 0, 0, 0, 0);
    return Number.isNaN(localDate.getTime()) ? undefined : localDate.toISOString();
  }

  private _buildQueryParams(): AuditTrailQueryParams {
    const params: AuditTrailQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
    };

    if (this._searchTerm.trim()) {
      params.searchTerm = this._searchTerm.trim();
    }
    if (this._entityType) {
      params.entityType = this._entityType;
    }
    if (this._actionFilter) {
      const parsed = Number(this._actionFilter);
      if (!Number.isNaN(parsed)) {
        params.action = parsed as AuditAction;
      }
    }
    if (this._sourceFilter) {
      params.source = this._sourceFilter;
    }
    if (this._correlationId) {
      params.correlationId = this._correlationId;
    }
    if (this._fromDate) {
      const fromIso = MerchelloAuditTrailListElement._localDateToUtcIso(this._fromDate, false);
      if (fromIso) {
        params.fromDate = fromIso;
      }
    }
    if (this._toDate) {
      const toIso = MerchelloAuditTrailListElement._localDateToUtcIso(this._toDate, true);
      if (toIso) {
        params.toDate = toIso;
      }
    }

    return params;
  }

  private async _loadEntries(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.queryAuditTrail(this._buildQueryParams());
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._entries = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _hasActiveFilters(): boolean {
    return Boolean(
      this._searchTerm.trim() ||
        this._entityType ||
        this._actionFilter ||
        this._sourceFilter ||
        this._fromDate ||
        this._toDate ||
        this._correlationId,
    );
  }

  private _handleSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._clearSearchDebounceTimer();
    this._searchDebounceTimer = setTimeout(() => {
      this._searchDebounceTimer = null;
      this._searchTerm = value;
      this._page = 1;
      void this._loadEntries();
    }, 300);
  }

  private _handleSearchClear(): void {
    this._clearSearchDebounceTimer();
    this._searchTerm = "";
    this._page = 1;
    void this._loadEntries();
  }

  private _handleClearFilters(): void {
    this._clearSearchDebounceTimer();
    this._searchTerm = "";
    this._entityType = "";
    this._actionFilter = "";
    this._sourceFilter = "";
    this._fromDate = "";
    this._toDate = "";
    this._correlationId = "";
    this._page = 1;
    void this._loadEntries();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadEntries();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private async _handleInspectEntry(entry: AuditTrailEntryListItemDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_AUDIT_ENTRY_DETAIL_MODAL, {
      data: { entryId: entry.id },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result?.filterCorrelationId) {
      this._correlationId = result.filterCorrelationId;
      this._page = 1;
      void this._loadEntries();
    }
  }

  private static _isInteractiveTarget(target: EventTarget | null): boolean {
    return (
      target instanceof Element &&
      Boolean(target.closest("a, button, uui-button, input, select, textarea, uui-input, uui-select"))
    );
  }

  private _handleRowKeydown(e: KeyboardEvent, entry: AuditTrailEntryListItemDto): void {
    if (MerchelloAuditTrailListElement._isInteractiveTarget(e.target)) {
      return;
    }
    if (e.key !== "Enter" && e.key !== " ") {
      return;
    }
    e.preventDefault();
    void this._handleInspectEntry(entry);
  }

  private async _handleExport(format: ExportFormat): Promise<void> {
    if (this._exportingFormat !== null) return;
    this._exportingFormat = format;

    const query = this._buildQueryParams();
    try {
      const { data, error } = await MerchelloApi.exportAuditTrail({
        format,
        entityType: query.entityType,
        action: query.action,
        source: query.source,
        correlationId: query.correlationId,
        searchTerm: query.searchTerm,
        fromDate: query.fromDate,
        toDate: query.toDate,
      });

      if (!this.#isConnected) return;

      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloAuditTrail_exportFailedHeadline", "Export failed"),
            message: error?.message ?? "",
          },
        });
        return;
      }

      const objectUrl = URL.createObjectURL(data.blob);
      try {
        const anchor = document.createElement("a");
        anchor.href = objectUrl;
        anchor.download = data.filename;
        anchor.setAttribute("data-router-slot", "disabled");
        anchor.click();
      } finally {
        URL.revokeObjectURL(objectUrl);
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloAuditTrail_exportSuccessHeadline", "Audit export downloaded"),
          message: localizeTerm(
            this,
            "merchelloAuditTrail_exportSuccessMessage",
            "Downloaded %0%.",
            data.filename,
          ),
        },
      });
    } finally {
      if (this.#isConnected) {
        this._exportingFormat = null;
      }
    }
  }

  private _getEntityTypeOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const entityTypes =
      this._entityType && !this._filterOptions.entityTypes.includes(this._entityType)
        ? [this._entityType, ...this._filterOptions.entityTypes]
        : this._filterOptions.entityTypes;

    return [
      {
        name: localizeTerm(this, "merchelloAuditTrail_filterAllEntityTypes", "All entity types"),
        value: "",
        selected: this._entityType === "",
      },
      ...entityTypes.map((type) => ({
        name: localizeAuditEntityType(this, type),
        value: type,
        selected: this._entityType === type,
      })),
    ];
  }

  private _getActionOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloAuditTrail_filterAllActions", "All actions"),
        value: "",
        selected: this._actionFilter === "",
      },
      ...AUDIT_ACTION_LIST.map((action) => ({
        name: localizeAuditAction(this, action),
        value: String(action),
        selected: this._actionFilter === String(action),
      })),
    ];
  }

  private _getSourceOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloAuditTrail_filterAllSources", "All sources"),
        value: "",
        selected: this._sourceFilter === "",
      },
      ...this._filterOptions.sources.map((src) => ({
        name: localizeAuditSource(this, src),
        value: src,
        selected: this._sourceFilter === src,
      })),
    ];
  }

  private _renderFilters(): unknown {
    const exportCsvLabel = localizeTerm(this, "merchelloAuditTrail_exportCsv", "Export CSV");
    const exportJsonLabel = localizeTerm(this, "merchelloAuditTrail_exportJson", "Export JSON");
    const exportPdfLabel = localizeTerm(this, "merchelloAuditTrail_exportPdf", "Export PDF");
    const clearFiltersLabel = localizeTerm(this, "merchelloAuditTrail_clearFilters", "Clear Filters");
    const canExport = this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport);
    const isExporting = this._exportingFormat !== null;

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              placeholder=${localizeTerm(
                this,
                "merchelloAuditTrail_searchPlaceholder",
                "Search references, descriptions, actors...",
              )}
              .value=${this._searchTerm}
              @input=${this._handleSearchInput}
              label=${localizeTerm(this, "merchelloAuditTrail_searchLabel", "Search audit trail")}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._searchTerm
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
          ${canExport
            ? html`
                <div class="header-actions">
                  <uui-button
                    look="secondary"
                    ?disabled=${isExporting}
                    .state=${this._exportingFormat === ExportFormat.Csv ? "waiting" : undefined}
                    label=${exportCsvLabel}
                    @click=${() => this._handleExport(ExportFormat.Csv)}>
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${exportCsvLabel}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    ?disabled=${isExporting}
                    .state=${this._exportingFormat === ExportFormat.Json ? "waiting" : undefined}
                    label=${exportJsonLabel}
                    @click=${() => this._handleExport(ExportFormat.Json)}>
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${exportJsonLabel}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    ?disabled=${isExporting}
                    .state=${this._exportingFormat === ExportFormat.Pdf ? "waiting" : undefined}
                    label=${exportPdfLabel}
                    @click=${() => this._handleExport(ExportFormat.Pdf)}>
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${exportPdfLabel}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        <div class="filter-controls">
          <uui-select
            class="filter-select"
            label=${localizeTerm(this, "merchelloAuditTrail_filterEntityType", "Entity Type")}
            .options=${this._getEntityTypeOptions()}
            @change=${(e: Event) => {
              this._entityType = (e.target as HTMLSelectElement).value;
              this._page = 1;
              void this._loadEntries();
            }}>
          </uui-select>

          <uui-select
            class="filter-select"
            label=${localizeTerm(this, "merchelloAuditTrail_filterAction", "Action")}
            .options=${this._getActionOptions()}
            @change=${(e: Event) => {
              this._actionFilter = (e.target as HTMLSelectElement).value;
              this._page = 1;
              void this._loadEntries();
            }}>
          </uui-select>

          <uui-select
            class="filter-select"
            label=${localizeTerm(this, "merchelloAuditTrail_filterSource", "Source")}
            .options=${this._getSourceOptions()}
            @change=${(e: Event) => {
              this._sourceFilter = (e.target as HTMLSelectElement).value;
              this._page = 1;
              void this._loadEntries();
            }}>
          </uui-select>

          <div class="date-filter-field">
            <label class="date-filter-label" for="audit-from-date">
              ${localizeTerm(this, "merchelloAuditTrail_fromLabel", "From")}
            </label>
            <uui-input
              id="audit-from-date"
              class="filter-date"
              type="date"
              max=${this._toDate || nothing}
              .value=${this._fromDate}
              label=${localizeTerm(this, "merchelloAuditTrail_filterFromDate", "From Date")}
              @change=${(e: Event) => {
                this._fromDate = (e.target as HTMLInputElement).value;
                this._page = 1;
                void this._loadEntries();
              }}>
            </uui-input>
          </div>

          <div class="date-filter-field">
            <label class="date-filter-label" for="audit-to-date">
              ${localizeTerm(this, "merchelloAuditTrail_toLabel", "To")}
            </label>
            <uui-input
              id="audit-to-date"
              class="filter-date"
              type="date"
              min=${this._fromDate || nothing}
              .value=${this._toDate}
              label=${localizeTerm(this, "merchelloAuditTrail_filterToDate", "To Date")}
              @change=${(e: Event) => {
                this._toDate = (e.target as HTMLInputElement).value;
                this._page = 1;
                void this._loadEntries();
              }}>
            </uui-input>
          </div>

          ${this._hasActiveFilters()
            ? html`
                <uui-button look="secondary" compact label=${clearFiltersLabel} @click=${this._handleClearFilters}>
                  ${clearFiltersLabel}
                </uui-button>
              `
            : nothing}
        </div>

        ${this._correlationId
          ? html`
              <div class="active-chips">
                <span class="correlation-chip">
                  <span>${localizeTerm(
                    this,
                    "merchelloAuditTrail_correlationFilterActive",
                    "Correlation: %0%",
                    this._correlationId,
                  )}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(
                      this,
                      "merchelloAuditTrail_clearCorrelationFilter",
                      "Clear correlation filter",
                    )}
                    @click=${() => {
                      this._correlationId = "";
                      this._page = 1;
                      void this._loadEntries();
                    }}>
                    <uui-icon name="icon-wrong"></uui-icon>
                  </uui-button>
                </span>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderRow(entry: AuditTrailEntryListItemDto): unknown {
    const entityHref = getAuditEntityHref(
      entry.entityType,
      entry.entityId,
      entry.parentEntityType,
      entry.parentEntityId,
    );
    const changeBadge =
      entry.changeCount > 0
        ? entry.changeCount === 1
          ? localizeTerm(this, "merchelloAuditTrail_changesCountSingular", "%0% change", 1)
          : localizeTerm(
              this,
              "merchelloAuditTrail_changesCountPlural",
              "%0% changes",
              entry.changeCount,
            )
        : null;

    const actorName =
      entry.userName ||
      entry.userEmail ||
      localizeTerm(this, "merchelloAuditTrail_systemActor", "System");
    const actionLabel = localizeAuditAction(this, entry.action, entry.actionLabel);
    const entityTypeLabel = localizeAuditEntityType(this, entry.entityType);
    const sourceLabel = entry.source ? localizeAuditSource(this, entry.source) : null;
    const entityIdentity = entry.entityReference
      ? `${entityTypeLabel} ${entry.entityReference}`
      : `${entityTypeLabel} (${actionLabel})`;
    const inspectLabel = localizeTerm(
      this,
      "merchelloAuditTrail_inspectNamedEntry",
      "Inspect %0%",
      entityIdentity,
    );

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${() => this._handleInspectEntry(entry)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, entry)}>
        <uui-table-cell class="timestamp-cell">
          ${formatDateTime(entry.dateCreated)}
        </uui-table-cell>
        <uui-table-cell>
          <div class="entity-cell">
            <span class="entity-type">${entityTypeLabel}</span>
            ${entry.entityReference
              ? entityHref
                ? html`
                    <a
                      class="entity-link"
                      href=${entityHref}
                      @click=${(e: Event) => e.stopPropagation()}>
                      ${entry.entityReference}
                    </a>
                  `
                : html`<span class="entity-ref">${entry.entityReference}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell class="nowrap-col">
          <span class="badge ${entry.actionCssClass}">${actionLabel}</span>
        </uui-table-cell>
        <uui-table-cell>
          <div class="summary-cell">
            <span class="summary-text">${entry.actionDescription || actionLabel}</span>
            ${changeBadge ? html`<span class="change-pill">${changeBadge}</span>` : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <div class="actor-cell">
            <span class="actor-name">${actorName}</span>
            ${entry.userEmail && entry.userEmail !== actorName
              ? html`<span class="actor-email">${entry.userEmail}</span>`
              : nothing}
            ${sourceLabel ? html`<span class="source-tag">${sourceLabel}</span>` : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell class="actions-col">
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              label=${inspectLabel}
              title=${inspectLabel}
              @click=${(e: Event) => {
                e.stopPropagation();
                void this._handleInspectEntry(entry);
              }}>
              <uui-icon name="icon-eye"></uui-icon>
            </uui-button>
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
      return html`
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloAuditTrail_couldNotLoadHeadline",
            "Could not load audit trail",
          )}>
          <div class="error-content">
            <p>${this._errorMessage}</p>
            <uui-button look="secondary" label=${retryLabel} @click=${this._loadEntries}>
              ${retryLabel}
            </uui-button>
          </div>
        </uui-box>
      `;
    }

    if (this._entries.length === 0) {
      return html`
        <merchello-empty-state
          icon="icon-history"
          headline=${localizeTerm(this, "merchelloAuditTrail_emptyHeadline", "No audit entries found")}
          message=${localizeTerm(
            this,
            "merchelloAuditTrail_emptyMessage",
            "Adjust your filters or date range, or perform actions in your store to record compliance events.",
          )}>
        </merchello-empty-state>
      `;
    }

    return html`
      <div class="table-container">
        <uui-table class="merchello-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colTimestamp", "Timestamp")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colEntity", "Entity")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colAction", "Action")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colSummary", "Summary")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colActor", "Actor")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._entries.map((entry) => this._renderRow(entry))}
        </uui-table>
      </div>
    `;
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="layout-container">
          <p class="intro-text">
            ${localizeTerm(
              this,
              "merchelloAuditTrail_intro",
              "Immutable compliance log of order, payment, catalog, customer, settings, webhook, and API key actions scoped to the active store.",
            )}
          </p>
          ${this._renderFilters()}
          ${this._renderContent()}
          ${this._entries.length > 0 && !this._isLoading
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
    badgeStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .intro-text {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
        align-items: flex-start;
      }

      .filter-controls {
        display: flex;
        flex-wrap: wrap;
        align-items: flex-end;
        gap: var(--uui-size-space-2);
      }

      .filter-select {
        flex: 1 1 130px;
        min-width: 125px;
        max-width: 185px;
      }

      .date-filter-field {
        display: flex;
        flex-direction: column;
        gap: 2px;
        flex: 0 1 142px;
        min-width: 128px;
      }

      .date-filter-label {
        font-size: 0.72rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .filter-date {
        min-width: 0;
        width: 100%;
      }

      .active-chips {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .correlation-chip {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: 2px 8px;
        border-radius: 999px;
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        font-size: var(--uui-type-small-size);
      }

      .merchello-table {
        --uui-table-cell-padding: var(--uui-size-space-3) var(--uui-size-space-2);
      }

      .timestamp-cell {
        font-size: 0.78rem;
        font-variant-numeric: tabular-nums;
        min-width: 118px;
        max-width: 155px;
        white-space: normal;
        line-height: 1.35;
      }

      .entity-cell,
      .actor-cell {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .entity-type {
        font-weight: 600;
        font-size: 0.85rem;
      }

      .entity-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-size: var(--uui-type-small-size);
      }

      .entity-link:hover {
        text-decoration: underline;
      }

      .entity-ref,
      .actor-email {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .summary-cell {
        display: flex;
        flex-direction: column;
        gap: 4px;
        min-width: 175px;
        max-width: 440px;
      }

      .summary-text {
        white-space: normal;
        overflow-wrap: break-word;
        word-break: normal;
        line-height: 1.4;
      }

      .change-pill {
        align-self: flex-start;
        font-size: 0.72rem;
        padding: 1px 6px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text-alt);
      }

      .source-tag {
        align-self: flex-start;
        display: inline-block;
        font-size: 0.72rem;
        padding: 1px 6px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text-alt);
      }
    `,
  ];
}

export default MerchelloAuditTrailListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-audit-trail-list": MerchelloAuditTrailListElement;
  }
}
