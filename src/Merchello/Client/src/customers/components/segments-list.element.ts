import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { CustomerSegmentListItemDto } from "@customers/types/segment.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatNumber, formatShortDate } from "@shared/utils/formatting.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import {
  getSegmentDetailHref,
  getSegmentCreateHref,
  navigateToSegmentDetail,
} from "@shared/utils/navigation.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/merchello-status-badge.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-segments-list")
export class MerchelloSegmentsListElement extends UmbElementMixin(LitElement) {
  @state() private _segments: CustomerSegmentListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _deletingId: string | null = null;
  @state() private _exportingId: string | null = null;
  @state() private _searchTerm = "";
  @state() private _typeFilter: "" | "Automated" | "Manual" = "";

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

  #handleStoreChanged = (): void => {
    void this._loadSegments();
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._loadSegments();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private _getFilteredSegments(): CustomerSegmentListItemDto[] {
    const query = this._searchTerm.trim().toLowerCase();
    return this._segments.filter((seg) => {
      if (this._typeFilter && seg.segmentType !== this._typeFilter) {
        return false;
      }
      if (query) {
        const hay = `${seg.name ?? ""} ${seg.description ?? ""}`.toLowerCase();
        if (!hay.includes(query)) return false;
      }
      return true;
    });
  }

  private _isAnchorClick(event: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "SELECT"]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowClick(event: Event, segment: CustomerSegmentListItemDto): void {
    if (this._isAnchorClick(event)) return;
    navigateToSegmentDetail(segment.id);
  }

  private _handleRowKeydown(event: KeyboardEvent, segment: CustomerSegmentListItemDto): void {
    if (event.key !== "Enter" && event.key !== " ") return;
    if (this._isAnchorClick(event)) return;
    event.preventDefault();
    navigateToSegmentDetail(segment.id);
  }

  private async _loadSegments(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getCustomerSegments();

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._segments = data;
    }

    this._isLoading = false;
  }

  private async _handleExport(segment: CustomerSegmentListItemDto): Promise<void> {
    if (this._exportingId || !this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport)) return;

    this._exportingId = segment.id;
    const { blob, filename, error } = await MerchelloApi.exportSegmentCsv(segment.id);
    if (!this.#isConnected) return;
    this._exportingId = null;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_exportFailedHeadline", "Export failed"),
          message: error?.message ?? localizeTerm(this, "merchelloCustomers_exportSegmentFailedMessage", "Unable to export segment CSV."),
        },
      });
      return;
    }

    triggerBlobDownload(blob, filename ?? "merchello-segment.csv");
  }

  private async _handleDelete(segment: CustomerSegmentListItemDto): Promise<void> {
    if (segment.isSystemSegment) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_cannotDeleteHeadline", "Cannot delete"),
          message: localizeTerm(this, "merchelloCustomers_systemSegmentsCannotBeDeleted", "System segments cannot be deleted."),
        },
      });
      return;
    }

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_deleteSegment", "Delete segment"),
        content: localizeTerm(
          this,
          "merchelloCustomers_deleteSegmentConfirmMessage",
          'Deleting "%0%" removes this segment and cannot be undone.',
          segment.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCustomers_deleteSegment", "Delete segment"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    this._deletingId = segment.id;
    const { error } = await MerchelloApi.deleteCustomerSegment(segment.id);

    if (!this.#isConnected) return;

    this._deletingId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_deleteFailedHeadline", "Delete failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_segmentDeletedHeadline", "Segment deleted"),
        message: localizeTerm(this, "merchelloCustomers_segmentDeletedMessage", '"%0%" has been deleted.', segment.name),
      },
    });
    this._loadSegments();
  }

  private _getSegmentTypeBadgeColor(type: string): string {
    return type === "Automated" ? "positive" : "default";
  }

  private _getSegmentTypeLabel(type: string): string {
    if (type === "Automated") {
      return localizeTerm(this, "merchelloCustomers_segmentTypeAutomated", "Automated");
    }
    if (type === "Manual") {
      return localizeTerm(this, "merchelloCustomers_segmentTypeManual", "Manual");
    }
    return type;
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloCustomers_retryLoadingSegments", "Retry loading segments")}
          @click=${() => this._loadSegments()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    const hasFilter = Boolean(this._searchTerm.trim() || this._typeFilter);
    if (hasFilter) {
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloCustomers_noSegmentsMatchingFilters", "No matching segments")}
          message=${localizeTerm(this, "merchelloCustomers_tryAdjustingFilters", "Try adjusting your search or filter criteria.")}>
          <uui-button
            slot="action"
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
            @click=${() => {
              this._searchTerm = "";
              this._typeFilter = "";
            }}>
            ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-users"
        headline=${localizeTerm(this, "merchelloCustomers_noSegmentsYet", "No segments yet")}
        message=${localizeTerm(
          this,
          "merchelloCustomers_noSegmentsYetDescription",
          "Create segments to group customers for targeted marketing and pricing.",
        )}>
        ${this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite)
          ? html`
              <uui-button
                slot="action"
                look="primary"
                color="positive"
                href=${getSegmentCreateHref()}
                label=${localizeTerm(this, "merchelloCustomers_createSegment", "Create segment")}>
                <uui-icon name="icon-add"></uui-icon>
                ${localizeTerm(this, "merchelloCustomers_createSegment", "Create segment")}
              </uui-button>
            `
          : nothing}
      </merchello-empty-state>
    `;
  }

  private _renderSegmentRow(segment: CustomerSegmentListItemDto): unknown {
    const isDeleting = this._deletingId === segment.id;
    const isExporting = this._exportingId === segment.id;
    const canWrite = this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite);

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, segment)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, segment)}>
        <uui-table-cell>
          <div class="segment-name-cell">
            <div class="segment-name-row">
              <a href=${getSegmentDetailHref(segment.id)} class="segment-name">
                ${segment.name}
              </a>
              ${segment.isSystemSegment
                ? html`<uui-tag look="secondary" class="system-badge">${localizeTerm(this, "merchelloCustomers_systemBadge", "System")}</uui-tag>`
                : nothing}
            </div>
            ${segment.description
              ? html`<span class="segment-description">${segment.description}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <uui-tag color=${this._getSegmentTypeBadgeColor(segment.segmentType)}>
            ${this._getSegmentTypeLabel(segment.segmentType)}
          </uui-tag>
        </uui-table-cell>
        <uui-table-cell class="numeric-col">${formatNumber(segment.memberCount, 0)}</uui-table-cell>
        <uui-table-cell>
          <merchello-status-badge
            cssClass=${segment.isActive ? "positive" : "default"}
            label=${segment.isActive
              ? localizeTerm(this, "merchelloStatus_active", "Active")
              : localizeTerm(this, "merchelloStatus_inactive", "Inactive")}>
          </merchello-status-badge>
        </uui-table-cell>
        <uui-table-cell>${formatShortDate(segment.dateCreated)}</uui-table-cell>
        <uui-table-cell class="actions-col">
          <div class="actions-cell">
            ${this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport)
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloCustomers_exportNamedSegmentCsv", "Export %0% as CSV", segment.name)}
                    title=${localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                    ?disabled=${isExporting}
                    @click=${() => void this._handleExport(segment)}>
                    ${isExporting
                      ? html`<uui-loader-circle></uui-loader-circle>`
                      : html`<uui-icon name="icon-download-alt"></uui-icon>`}
                  </uui-button>
                `
              : nothing}
            <uui-button
              look="secondary"
              compact
              label=${canWrite
                ? localizeTerm(this, "merchelloCustomers_editNamedItem", "Edit %0%", segment.name)
                : localizeTerm(this, "merchelloCustomers_viewNamedItem", "View %0%", segment.name)}
              href=${getSegmentDetailHref(segment.id)}>
              <uui-icon name=${canWrite ? "icon-edit" : "icon-eye"}></uui-icon>
            </uui-button>
            ${!segment.isSystemSegment && canWrite
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    compact
                    label=${localizeTerm(this, "merchelloCustomers_deleteNamedItem", "Delete %0%", segment.name)}
                    ?disabled=${isDeleting}
                    @click=${() => this._handleDelete(segment)}>
                    ${isDeleting
                      ? html`<uui-loader-circle></uui-loader-circle>`
                      : html`<uui-icon name="icon-trash"></uui-icon>`}
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderSegmentsTable(segments: CustomerSegmentListItemDto[]): unknown {
    return html`
      <div class="table-container">
        <uui-table class="segments-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_members", "Members")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_created", "Created")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-col actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${segments.map((s) => this._renderSegmentRow(s))}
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
    const filtered = this._getFilteredSegments();
    if (filtered.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderSegmentsTable(filtered);
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="segments-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="search-controls">
                <div class="search-box">
                  <uui-input
                    type="search"
                    placeholder=${localizeTerm(this, "merchelloCustomers_searchSegmentsPlaceholder", "Search segments...")}
                    .value=${this._searchTerm}
                    label=${localizeTerm(this, "merchelloCustomers_searchSegments", "Search segments")}
                    @input=${(e: Event) => {
                      this._searchTerm = (e.target as HTMLInputElement).value;
                    }}>
                    <uui-icon name="icon-search" slot="prepend"></uui-icon>
                    ${this._searchTerm
                      ? html`
                          <uui-button
                            slot="append"
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                            @click=${() => {
                              this._searchTerm = "";
                            }}>
                            <uui-icon name="icon-wrong"></uui-icon>
                          </uui-button>
                        `
                      : nothing}
                  </uui-input>
                </div>
                <uui-select
                  class="type-filter"
                  label=${localizeTerm(this, "merchelloCustomers_segmentType", "Segment type")}
                  .options=${[
                    { name: localizeTerm(this, "merchelloCommon_allTypes", "All types"), value: "", selected: this._typeFilter === "" },
                    { name: localizeTerm(this, "merchelloCustomers_segmentTypeAutomated", "Automated"), value: "Automated", selected: this._typeFilter === "Automated" },
                    { name: localizeTerm(this, "merchelloCustomers_segmentTypeManual", "Manual"), value: "Manual", selected: this._typeFilter === "Manual" },
                  ]}
                  @change=${(e: Event) => {
                    this._typeFilter = ((e.target as HTMLSelectElement).value as "" | "Automated" | "Manual") ?? "";
                  }}>
                </uui-select>
              </div>
              <div class="header-actions">
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite)
                  ? html`
                      <uui-button
                        look="primary"
                        color="positive"
                        href=${getSegmentCreateHref()}
                        label=${localizeTerm(this, "merchelloCustomers_createSegment", "Create segment")}>
                        <uui-icon name="icon-add"></uui-icon>
                        ${localizeTerm(this, "merchelloCustomers_createSegment", "Create segment")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </div>
          </div>

          ${this._renderContent()}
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

      .search-controls {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        flex: 1;
      }

      .search-box uui-input {
        min-width: 240px;
        max-width: 360px;
      }

      .type-filter {
        min-width: 150px;
      }

      .segments-table {
        width: 100%;
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      .numeric-col {
        text-align: end;
        font-variant-numeric: tabular-nums;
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

      .segment-name:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .segment-name-cell {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .segment-name-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .segment-name {
        font-weight: 500;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .segment-name:hover {
        text-decoration: underline;
      }

      .segment-description {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .system-badge {
        font-size: 10px;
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

      .error-banner span {
        flex: 1;
      }
    `,
  ];
}

export default MerchelloSegmentsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-segments-list": MerchelloSegmentsListElement;
  }
}
