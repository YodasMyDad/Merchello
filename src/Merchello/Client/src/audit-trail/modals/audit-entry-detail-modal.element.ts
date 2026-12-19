import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  AuditEntryDetailModalData,
  AuditEntryDetailModalValue,
  AuditTrailEntryDto,
} from "@audit-trail/types/audit-trail.types.js";
import {
  localizeAuditAction,
  localizeAuditEntityType,
  localizeAuditSource,
} from "@audit-trail/utils/audit-trail-localization.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import { getAuditEntityHref } from "@shared/utils/navigation.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const REDACTED_MARKER = "[REDACTED]";
const EMPTY_GUID = "00000000-0000-0000-0000-000000000000";

@customElement("merchello-audit-entry-detail-modal")
export class MerchelloAuditEntryDetailModalElement extends UmbModalBaseElement<
  AuditEntryDetailModalData,
  AuditEntryDetailModalValue
> {
  @state() private _entry: AuditTrailEntryDto | null = null;
  @state() private _entityHistory: AuditTrailEntryDto[] = [];
  @state() private _isLoading = true;
  @state() private _isLoadingHistory = false;
  @state() private _errorMessage: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadEntryById(this.data?.entryId);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadEntryById(entryId: string | undefined): Promise<void> {
    const requestId = ++this.#loadRequestId;
    if (!entryId) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloAuditTrail_couldNotLoadDetail",
        "Could not load audit entry details.",
      );
      this._isLoading = false;
      this._isLoadingHistory = false;
      return;
    }

    this._isLoading = true;
    this._isLoadingHistory = false;
    this._entityHistory = [];
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getAuditTrailEntry(entryId);
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloAuditTrail_couldNotLoadDetail",
          "Could not load audit entry details.",
        );
      this._isLoading = false;
      return;
    }

    this._entry = data;
    this._isLoading = false;

    if (data.entityType && data.entityId && data.entityId !== EMPTY_GUID) {
      this._isLoadingHistory = true;
      const { data: history } = await MerchelloApi.getAuditEntityHistory(
        data.entityType,
        data.entityId,
      );
      if (!this.#isConnected || requestId !== this.#loadRequestId) return;
      if (history) {
        this._entityHistory = history.filter((item) => item.id !== data.id).slice(0, 15);
      }
      this._isLoadingHistory = false;
    }
  }

  private _handleClose(): void {
    this.modalContext?.reject();
  }

  private _handleFilterByCorrelation(): void {
    if (!this._entry?.correlationId) return;
    this.value = { filterCorrelationId: this._entry.correlationId };
    this.modalContext?.submit();
  }

  private async _copyText(value: string, label: string): Promise<void> {
    if (!value) return;
    try {
      await navigator.clipboard.writeText(value);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(
            this,
            "merchelloAuditTrail_copiedValueMessage",
            "%0% copied to clipboard.",
            label,
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloWebhooks_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(
            this,
            "merchelloWebhooks_clipboardUnavailableBrowser",
            "Clipboard access is unavailable in this browser context.",
          ),
        },
      });
    }
  }

  private _formatUtcIso(isoOrDate: string): string {
    const parsed = new Date(isoOrDate);
    return Number.isNaN(parsed.getTime()) ? isoOrDate : parsed.toISOString();
  }

  private _renderValue(value: string | null): unknown {
    if (value === null || value === undefined || value === "") {
      return html`<span class="muted">—</span>`;
    }
    if (value === REDACTED_MARKER) {
      return html`<span class="badge badge-warning">${REDACTED_MARKER}</span>`;
    }

    const trimmed = value.trim();
    if (
      (trimmed.startsWith("{") && trimmed.endsWith("}")) ||
      (trimmed.startsWith("[") && trimmed.endsWith("]"))
    ) {
      try {
        const parsed: unknown = JSON.parse(trimmed);
        return html`<pre class="diff-pre">${JSON.stringify(parsed, null, 2)}</pre>`;
      } catch {
        // Fall back to inline code if not valid JSON.
      }
    }

    return html`<code class="diff-code">${value}</code>`;
  }

  private _formatExtendedValue(val: unknown): string {
    if (val === null || val === undefined) return "—";
    if (typeof val === "string") return val;
    try {
      return JSON.stringify(val, null, 2);
    } catch {
      return String(val);
    }
  }

  override render() {
    const headline = localizeTerm(this, "merchelloAuditTrail_detailHeadline", "Audit Entry Detail");
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    const filterCorrelationLabel = localizeTerm(
      this,
      "merchelloAuditTrail_filterByCorrelation",
      "Filter by Correlation",
    );

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : this._errorMessage || !this._entry
              ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
              : this._renderDetails(this._entry)}
        </div>

        <div slot="actions">
          <uui-button look="secondary" label=${closeLabel} @click=${this._handleClose}>
            ${closeLabel}
          </uui-button>
          ${this._entry?.correlationId
            ? html`
                <uui-button
                  look="primary"
                  label=${filterCorrelationLabel}
                  @click=${this._handleFilterByCorrelation}>
                  <uui-icon name="icon-filter"></uui-icon>
                  ${filterCorrelationLabel}
                </uui-button>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderDetails(entry: AuditTrailEntryDto): unknown {
    const entityHref = getAuditEntityHref(
      entry.entityType,
      entry.entityId,
      entry.parentEntityType,
      entry.parentEntityId,
    );
    const extendedEntries = Object.entries(entry.extendedData ?? {});
    const actorDisplay =
      entry.userName && entry.userEmail && entry.userName !== entry.userEmail
        ? `${entry.userName} (${entry.userEmail})`
        : entry.userName ||
          entry.userEmail ||
          localizeTerm(this, "merchelloAuditTrail_systemActor", "System");
    const actionLabel = localizeAuditAction(this, entry.action, entry.actionLabel);
    const entityTypeLabel = localizeAuditEntityType(this, entry.entityType);
    const sourceLabel = entry.source ? localizeAuditSource(this, entry.source) : "—";
    const copyLabel = localizeTerm(this, "merchelloCommon_copy", "Copy");
    const ipLabel = localizeTerm(this, "merchelloAuditTrail_labelIpAddress", "IP Address");
    const correlationLabel = localizeTerm(
      this,
      "merchelloAuditTrail_labelCorrelationId",
      "Correlation ID",
    );

    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloAuditTrail_sectionOverview", "Event Metadata")}>
        <div class="meta-grid">
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_colTimestamp", "Timestamp")}</span>
            <span class="meta-value">${formatDateTime(entry.dateCreated)}</span>
            <code class="utc-subtitle">${this._formatUtcIso(entry.dateCreated)}</code>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelAction", "Action")}</span>
            <span class="meta-value">
              <span class="badge ${entry.actionCssClass}">${actionLabel}</span>
            </span>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelEntityType", "Entity Type")}</span>
            <span class="meta-value">${entityTypeLabel}</span>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelEntityReference", "Reference")}</span>
            <span class="meta-value">
              ${entry.entityReference || "—"}
              ${entityHref
                ? html`
                    <a
                      class="entity-open-link"
                      href=${entityHref}
                      @click=${() => this.modalContext?.reject()}>
                      ${localizeTerm(this, "merchelloAuditTrail_openEntity", "Open Entity")}
                    </a>
                  `
                : nothing}
            </span>
          </div>
          <div class="meta-item full-span">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelDescription", "Description")}</span>
            <span class="meta-value">${entry.actionDescription || "—"}</span>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelActor", "Actor")}</span>
            <span class="meta-value">${actorDisplay}</span>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelSource", "Source")}</span>
            <span class="meta-value">${sourceLabel}</span>
          </div>
          ${entry.ipAddress
            ? html`
                <div class="meta-item">
                  <span class="meta-label">${ipLabel}</span>
                  <div class="copyable-value">
                    <code>${entry.ipAddress}</code>
                    <uui-button
                      compact
                      look="secondary"
                      label=${copyLabel}
                      title=${copyLabel}
                      @click=${() => this._copyText(entry.ipAddress!, ipLabel)}>
                      <uui-icon name="icon-documents"></uui-icon>
                    </uui-button>
                  </div>
                </div>
              `
            : nothing}
          ${entry.correlationId
            ? html`
                <div class="meta-item">
                  <span class="meta-label">${correlationLabel}</span>
                  <div class="copyable-value">
                    <code class="small-code">${entry.correlationId}</code>
                    <uui-button
                      compact
                      look="secondary"
                      label=${copyLabel}
                      title=${copyLabel}
                      @click=${() => this._copyText(entry.correlationId!, correlationLabel)}>
                      <uui-icon name="icon-documents"></uui-icon>
                    </uui-button>
                  </div>
                </div>
              `
            : nothing}
          ${entry.userAgent
            ? html`
                <div class="meta-item full-span">
                  <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelUserAgent", "User Agent")}</span>
                  <span class="meta-value small-text">${entry.userAgent}</span>
                </div>
              `
            : nothing}
        </div>
      </uui-box>

      <uui-box
        headline=${localizeTerm(this, "merchelloAuditTrail_sectionChanges", "Field Changes")}>
        ${entry.changes.length === 0
          ? html`<p class="muted">${localizeTerm(
              this,
              "merchelloAuditTrail_noFieldChanges",
              "No individual field-level diffs recorded for this event.",
            )}</p>`
          : html`
              <div class="table-container">
                <uui-table class="merchello-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colField", "Field")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colBefore", "Before")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colAfter", "After")}</uui-table-head-cell>
                  </uui-table-head>
                  ${entry.changes.map(
                    (change) => html`
                      <uui-table-row>
                        <uui-table-cell><strong>${change.fieldName}</strong></uui-table-cell>
                        <uui-table-cell>${this._renderValue(change.oldValue)}</uui-table-cell>
                        <uui-table-cell>${this._renderValue(change.newValue)}</uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>

      ${extendedEntries.length > 0
        ? html`
            <uui-box
              headline=${localizeTerm(
                this,
                "merchelloAuditTrail_sectionExtendedData",
                "Additional Context",
              )}>
              <div class="table-container">
                <uui-table class="merchello-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colKey", "Key")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAuditTrail_colValue", "Value")}</uui-table-head-cell>
                  </uui-table-head>
                  ${extendedEntries.map(
                    ([key, val]) => html`
                      <uui-table-row>
                        <uui-table-cell><code>${key}</code></uui-table-cell>
                        <uui-table-cell>${this._renderValue(this._formatExtendedValue(val))}</uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            </uui-box>
          `
        : nothing}

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloAuditTrail_sectionEntityHistory",
          "Related Entity History",
        )}>
        ${this._isLoadingHistory
          ? html`<div class="loading loading--compact"><uui-loader></uui-loader></div>`
          : this._entityHistory.length === 0
            ? html`<p class="muted">${localizeTerm(
                this,
                "merchelloAuditTrail_noEntityHistory",
                "No other audit entries found for this entity.",
              )}</p>`
            : html`
                <div class="history-list">
                  ${this._entityHistory.map((item) => {
                    const itemActionLabel = localizeAuditAction(this, item.action, item.actionLabel);
                    const itemSourceLabel = item.source ? localizeAuditSource(this, item.source) : null;
                    return html`
                      <button
                        type="button"
                        class="history-item-btn"
                        @click=${() => void this._loadEntryById(item.id)}>
                        <div class="history-top">
                          <span class="badge ${item.actionCssClass}">${itemActionLabel}</span>
                          <span class="history-time">${formatDateTime(item.dateCreated)}</span>
                        </div>
                        <div class="history-desc">${item.actionDescription || itemActionLabel}</div>
                        <div class="history-meta">
                          ${item.userName || item.userEmail || localizeTerm(this, "merchelloAuditTrail_systemActor", "System")}
                          ${itemSourceLabel ? ` · ${itemSourceLabel}` : ""}
                        </div>
                      </button>
                    `;
                  })}
                </div>
              `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        --merchello-modal-min-width: 0;
        min-width: 0;
        width: 100%;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .loading--compact {
        padding: var(--uui-size-space-4);
      }

      .error-banner {
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .meta-grid {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-3);
      }

      .meta-item {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .meta-item.full-span {
        grid-column: 1 / -1;
      }

      .meta-label {
        font-size: 0.75rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .meta-value {
        font-size: 0.88rem;
        word-break: break-word;
      }

      .utc-subtitle {
        font-family: monospace;
        font-size: 0.72rem;
        color: var(--uui-color-text-alt);
      }

      .copyable-value {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .entity-open-link {
        margin-inline-start: var(--uui-size-space-2);
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-size: var(--uui-type-small-size);
      }

      .entity-open-link:hover {
        text-decoration: underline;
      }

      .diff-code,
      .small-code {
        font-family: monospace;
        font-size: 0.8rem;
        word-break: break-all;
      }

      .diff-pre {
        margin: 0;
        padding: var(--uui-size-space-2);
        max-height: 200px;
        overflow: auto;
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        font-family: monospace;
        font-size: 0.76rem;
        line-height: 1.4;
        white-space: pre-wrap;
        word-break: break-word;
      }

      .small-text {
        font-size: 0.8rem;
        color: var(--uui-color-text-alt);
      }

      .muted {
        margin: 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .history-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .history-item-btn {
        display: block;
        width: 100%;
        text-align: start;
        font: inherit;
        color: inherit;
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        cursor: pointer;
        transition: background-color 0.12s ease, border-color 0.12s ease;
      }

      .history-item-btn:hover {
        background: var(--uui-color-surface-emphasis);
        border-color: var(--uui-color-border-emphasis);
      }

      .history-item-btn:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
      }

      .history-top {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        margin-bottom: 4px;
      }

      .history-time,
      .history-meta {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .history-desc {
        font-size: 0.85rem;
        margin-bottom: 2px;
        overflow-wrap: break-word;
      }
    `,
  ];
}

export default MerchelloAuditEntryDetailModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-audit-entry-detail-modal": MerchelloAuditEntryDetailModalElement;
  }
}
