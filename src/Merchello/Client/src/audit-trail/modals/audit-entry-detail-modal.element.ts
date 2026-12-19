import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type {
  AuditEntryDetailModalData,
  AuditEntryDetailModalValue,
  AuditTrailEntryDto,
} from "@audit-trail/types/audit-trail.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import { getAuditEntityHref } from "@shared/utils/navigation.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const REDACTED_MARKER = "[REDACTED]";

@customElement("merchello-audit-entry-detail-modal")
export class MerchelloAuditEntryDetailModalElement extends UmbModalBaseElement<
  AuditEntryDetailModalData,
  AuditEntryDetailModalValue
> {
  @state() private _entry: AuditTrailEntryDto | null = null;
  @state() private _entityHistory: AuditTrailEntryDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadEntry();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadEntry(): Promise<void> {
    const entryId = this.data?.entryId;
    if (!entryId) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloAuditTrail_couldNotLoadDetail",
        "Could not load audit entry details.",
      );
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getAuditTrailEntry(entryId);
    if (!this.#isConnected) return;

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

    if (data.entityType && data.entityId && data.entityId !== "00000000-0000-0000-0000-000000000000") {
      const { data: history } = await MerchelloApi.getAuditEntityHistory(data.entityType, data.entityId);
      if (!this.#isConnected) return;
      if (history) {
        this._entityHistory = history.filter((item) => item.id !== data.id).slice(0, 15);
      }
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

  private _renderValue(value: string | null): unknown {
    if (value === null || value === undefined || value === "") {
      return html`<span class="muted">—</span>`;
    }
    if (value === REDACTED_MARKER) {
      return html`<span class="badge badge-warning">${REDACTED_MARKER}</span>`;
    }
    return html`<code class="diff-code">${value}</code>`;
  }

  private _formatExtendedValue(val: unknown): string {
    if (val === null || val === undefined) return "—";
    if (typeof val === "string") return val;
    try {
      return JSON.stringify(val);
    } catch {
      return String(val);
    }
  }

  override render() {
    const headline = localizeTerm(this, "merchelloAuditTrail_detailHeadline", "Audit Entry Detail");
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");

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
          ${this._entry?.correlationId
            ? html`
                <uui-button
                  look="secondary"
                  label=${localizeTerm(
                    this,
                    "merchelloAuditTrail_filterByCorrelation",
                    "Filter by Correlation",
                  )}
                  @click=${this._handleFilterByCorrelation}>
                  <uui-icon name="icon-filter"></uui-icon>
                  ${localizeTerm(
                    this,
                    "merchelloAuditTrail_filterByCorrelation",
                    "Filter by Correlation",
                  )}
                </uui-button>
              `
            : nothing}
          <uui-button look="primary" label=${closeLabel} @click=${this._handleClose}>
            ${closeLabel}
          </uui-button>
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

    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloAuditTrail_sectionOverview", "Event Metadata")}>
        <div class="meta-grid">
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelTimestamp", "Timestamp (UTC)")}</span>
            <span class="meta-value">${formatDateTime(entry.dateCreated)}</span>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelAction", "Action")}</span>
            <span class="meta-value">
              <span class="badge ${entry.actionCssClass}">${entry.actionLabel}</span>
            </span>
          </div>
          <div class="meta-item">
            <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelEntityType", "Entity Type")}</span>
            <span class="meta-value">${entry.entityType}</span>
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
            <span class="meta-value">${entry.source || "—"}</span>
          </div>
          ${entry.ipAddress
            ? html`
                <div class="meta-item">
                  <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelIpAddress", "IP Address")}</span>
                  <span class="meta-value"><code>${entry.ipAddress}</code></span>
                </div>
              `
            : nothing}
          ${entry.correlationId
            ? html`
                <div class="meta-item">
                  <span class="meta-label">${localizeTerm(this, "merchelloAuditTrail_labelCorrelationId", "Correlation ID")}</span>
                  <span class="meta-value"><code class="small-code">${entry.correlationId}</code></span>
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
        ${this._entityHistory.length === 0
          ? html`<p class="muted">${localizeTerm(
              this,
              "merchelloAuditTrail_noEntityHistory",
              "No other audit entries found for this entity.",
            )}</p>`
          : html`
              <div class="history-list">
                ${this._entityHistory.map(
                  (item) => html`
                    <div class="history-item">
                      <div class="history-top">
                        <span class="badge ${item.actionCssClass}">${item.actionLabel}</span>
                        <span class="history-time">${formatDateTime(item.dateCreated)}</span>
                      </div>
                      <div class="history-desc">${item.actionDescription || item.actionLabel}</div>
                      <div class="history-meta">
                        ${item.userName || item.userEmail || localizeTerm(this, "merchelloAuditTrail_systemActor", "System")}
                        ${item.source ? ` · ${item.source}` : ""}
                      </div>
                    </div>
                  `,
                )}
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

      .history-item {
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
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
