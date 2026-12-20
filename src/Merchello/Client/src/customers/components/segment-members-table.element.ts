import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { SegmentMemberDto } from "@customers/types/segment.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import { formatShortDate } from "@shared/utils/formatting.js";
import { getCustomerDetailHref } from "@shared/utils/navigation.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-segment-members-table")
export class MerchelloSegmentMembersTableElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) segmentId: string = "";
  @property({ type: Boolean }) readonly = false;

  @state() private _members: SegmentMemberDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _removingIds: Set<string> = new Set();

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadedSegmentId?: string;
  #loadRequestId = 0;

  #handleStoreChanged = (): void => {
    if (!this.segmentId) return;
    this._page = 1;
    void this._loadMembers();
  };

  constructor() {
    super();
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
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.segmentId && this.#loadedSegmentId !== this.segmentId) {
      this.#loadedSegmentId = this.segmentId;
      void this._loadMembers();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this.#loadedSegmentId = undefined;
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (changedProperties.has("segmentId") && this.segmentId && this.#loadedSegmentId !== this.segmentId) {
      this.#loadedSegmentId = this.segmentId;
      this._page = 1;
      void this._loadMembers();
    }
  }

  private async _loadMembers(): Promise<void> {
    if (!this.segmentId) return;

    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getSegmentMembers(
      this.segmentId,
      this._page,
      this._pageSize
    );

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._members = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private async _handleAddMembers(): Promise<void> {
    const existingMemberIds = this._members.map((member) => member.customerId);

    const modal = this.#modalManager?.open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
      data: {
        excludeCustomerIds: existingMemberIds,
        multiSelect: true,
      },
    });

    const result = await modal?.onSubmit().catch(() => undefined);

    if (!this.#isConnected) return;

    if (result?.selectedCustomerIds?.length) {
      const { error } = await MerchelloApi.addSegmentMembers(this.segmentId, {
        customerIds: result.selectedCustomerIds,
      });

      if (!this.#isConnected) return;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_addFailedHeadline", "Add failed"),
            message: error.message,
          },
        });
        return;
      }

      const addedCount = result.selectedCustomerIds.length;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_membersAddedHeadline", "Members added"),
          message:
            addedCount === 1
              ? localizeTerm(this, "merchelloCustomers_memberAddedSingular", "%0% customer added to the segment.", addedCount)
              : localizeTerm(this, "merchelloCustomers_memberAddedPlural", "%0% customers added to the segment.", addedCount),
        },
      });

      this._loadMembers();
      this._dispatchMembersChanged();
    }
  }

  private async _handleRemoveMember(member: SegmentMemberDto): Promise<void> {
    const displayName = member.customerName || member.customerEmail;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_removeMember", "Remove member"),
        content: localizeTerm(
          this,
          "merchelloCustomers_removeMemberConfirmMessage",
          "Remove %0% from this segment. You can add them again later.",
          displayName,
        ),
        confirmLabel: localizeTerm(this, "merchelloCustomers_removeMember", "Remove member"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._removingIds = new Set([...this._removingIds, member.customerId]);

    const { error } = await MerchelloApi.removeSegmentMembers(this.segmentId, {
      customerIds: [member.customerId],
    });

    if (!this.#isConnected) return;

    this._removingIds = new Set([...this._removingIds].filter((id) => id !== member.customerId));

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_removeFailedHeadline", "Remove failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_memberRemovedHeadline", "Member removed"),
        message: localizeTerm(this, "merchelloCustomers_memberRemovedMessage", "Customer has been removed from the segment."),
      },
    });

    this._loadMembers();
    this._dispatchMembersChanged();
  }

  private _dispatchMembersChanged(): void {
    this.dispatchEvent(new CustomEvent("members-changed", { bubbles: true, composed: true }));
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._loadMembers();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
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
          compact
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          @click=${() => void this._loadMembers()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-users"
        headline=${localizeTerm(this, "merchelloCustomers_noMembersYet", "No members yet")}
        message=${localizeTerm(
          this,
          "merchelloCustomers_noMembersYetDescription",
          "Add customers to this segment to start grouping them.",
        )}>
        ${!this.readonly
          ? html`
              <uui-button
                slot="action"
                look="primary"
                label=${localizeTerm(this, "merchelloCustomers_addCustomers", "Add customers")}
                @click=${this._handleAddMembers}>
                ${localizeTerm(this, "merchelloCustomers_addCustomers", "Add customers")}
              </uui-button>
            `
          : nothing}
      </merchello-empty-state>
    `;
  }

  private _renderMemberRow(member: SegmentMemberDto): unknown {
    const isRemoving = this._removingIds.has(member.customerId);
    const displayName = member.customerName || member.customerEmail;
    const notAvailable = localizeTerm(this, "merchelloCustomers_notAvailable", "N/A");

    return html`
      <uui-table-row>
        <uui-table-cell>
          <a href=${getCustomerDetailHref(member.customerId)} class="member-name">
            ${member.customerName || notAvailable}
          </a>
        </uui-table-cell>
        <uui-table-cell>${member.customerEmail}</uui-table-cell>
        <uui-table-cell>${formatShortDate(member.dateAdded)}</uui-table-cell>
        <uui-table-cell>${member.notes || notAvailable}</uui-table-cell>
        ${!this.readonly
          ? html`
              <uui-table-cell class="actions-col">
                <uui-button
                  look="secondary"
                  color="danger"
                  compact
                  label=${localizeTerm(this, "merchelloCustomers_removeNamedItem", "Remove %0%", displayName)}
                  ?disabled=${isRemoving}
                  @click=${() => this._handleRemoveMember(member)}>
                  ${isRemoving
                    ? html`<uui-loader-circle></uui-loader-circle>`
                    : html`<uui-icon name="icon-delete"></uui-icon>`}
                </uui-button>
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderMembersTable(): unknown {
    return html`
      <div class="table-container">
        <uui-table class="members-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_added", "Added")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_notes", "Notes")}</uui-table-head-cell>
            ${!this.readonly
              ? html`<uui-table-head-cell class="actions-col actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
              : nothing}
          </uui-table-head>
          ${this._members.map((member) => this._renderMemberRow(member))}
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
    if (this._members.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderMembersTable();
  }

  override render() {
    return html`
      <div class="members-container">
        ${!this.readonly
          ? html`
              <div class="header-actions">
                <uui-button
                  look="primary"
                  label=${localizeTerm(this, "merchelloCustomers_addCustomers", "Add customers")}
                  @click=${this._handleAddMembers}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloCustomers_addCustomers", "Add customers")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._renderContent()}

        ${this._members.length > 0 && !this._isLoading
          ? html`
              <merchello-pagination
                .state=${this._getPaginationState()}
                .disabled=${this._isLoading}
                @page-change=${this._handlePageChange}>
              </merchello-pagination>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
      :host {
        display: block;
      }

      .members-container {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .header-actions {
        display: flex;
        justify-content: flex-end;
      }

      .table-container {
        overflow-x: auto;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .members-table {
        width: 100%;
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      .member-name {
        font-weight: 500;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .member-name:hover {
        text-decoration: underline;
      }

      .member-name:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .actions-header {
        width: 80px;
        text-align: end;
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
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .error-banner uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-segment-members-table": MerchelloSegmentMembersTableElement;
  }
}
