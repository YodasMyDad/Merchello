import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { CustomerSegmentListItemDto } from "@customers/types/segment.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatShortDate } from "@shared/utils/formatting.js";
import { getSegmentDetailHref, getSegmentCreateHref } from "@shared/utils/navigation.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/merchello-status-badge.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";

@customElement("merchello-segments-list")
export class MerchelloSegmentsListElement extends UmbElementMixin(LitElement) {
  @state() private _segments: CustomerSegmentListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _deletingId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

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
    this._loadSegments();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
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

  private async _handleDelete(segment: CustomerSegmentListItemDto): Promise<void> {
    if (segment.isSystemSegment) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Cannot delete", message: "System segments cannot be deleted." }
      });
      return;
    }

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Delete segment",
        content: `Deleting "${segment.name}" removes this segment and cannot be undone.`,
        confirmLabel: "Delete segment",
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
        data: { headline: "Delete failed", message: error.message }
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Segment deleted", message: `"${segment.name}" has been deleted.` }
    });
    this._loadSegments();
  }

  private _getSegmentTypeBadgeColor(type: string): string {
    return type === "Automated" ? "positive" : "default";
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button look="secondary" label="Retry loading segments" @click=${() => this._loadSegments()}>
          Retry
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-users"
        headline="No segments yet"
        message="Create segments to group customers for targeted marketing and pricing.">
      </merchello-empty-state>
    `;
  }

  private _renderSegmentRow(segment: CustomerSegmentListItemDto): unknown {
    const isDeleting = this._deletingId === segment.id;

    return html`
      <uui-table-row>
        <uui-table-cell>
          <div class="segment-name-cell">
            <div class="segment-name-row">
              <a href=${getSegmentDetailHref(segment.id)} class="segment-name">
                ${segment.name}
              </a>
              ${segment.isSystemSegment
                ? html`<uui-tag look="secondary" class="system-badge">System</uui-tag>`
                : nothing}
            </div>
            ${segment.description
              ? html`<span class="segment-description">${segment.description}</span>`
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <uui-tag color=${this._getSegmentTypeBadgeColor(segment.segmentType)}>
            ${segment.segmentType}
          </uui-tag>
        </uui-table-cell>
        <uui-table-cell class="center">${segment.memberCount}</uui-table-cell>
        <uui-table-cell>
          <merchello-status-badge
            cssClass=${segment.isActive ? "positive" : "default"}
            label=${segment.isActive ? "Active" : "Inactive"}>
          </merchello-status-badge>
        </uui-table-cell>
        <uui-table-cell>${formatShortDate(segment.dateCreated)}</uui-table-cell>
        <uui-table-cell>
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              label=${`Edit ${segment.name}`}
              href=${getSegmentDetailHref(segment.id)}>
              <uui-icon name="icon-edit"></uui-icon>
            </uui-button>
            ${!segment.isSystemSegment && this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite)
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    compact
                    label=${`Delete ${segment.name}`}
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

  private _renderSegmentsTable(): unknown {
    return html`
      <div class="table-container">
        <uui-table class="segments-table">
          <uui-table-head>
            <uui-table-head-cell>Name</uui-table-head-cell>
            <uui-table-head-cell>Type</uui-table-head-cell>
            <uui-table-head-cell class="center">Members</uui-table-head-cell>
            <uui-table-head-cell>Status</uui-table-head-cell>
            <uui-table-head-cell>Created</uui-table-head-cell>
            <uui-table-head-cell class="actions-header">Actions</uui-table-head-cell>
          </uui-table-head>
          ${this._segments.map((s) => this._renderSegmentRow(s))}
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
    if (this._segments.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderSegmentsTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="segments-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="header-actions">
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite)
                  ? html`
                      <uui-button
                        look="primary"
                        color="positive"
                        href=${getSegmentCreateHref()}
                        label="Create Segment">
                        Create Segment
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
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .segments-table {
        width: 100%;
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      uui-table-head-cell.center,
      uui-table-cell.center {
        text-align: center;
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
        text-align: right;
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
