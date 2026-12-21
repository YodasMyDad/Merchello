import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { formatDateTime } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { ReturnDetailDto } from "@returns/types/return.types.js";

interface TimelineMilestone {
  label: string;
  timestamp: string;
  detail?: string;
  tone: "default" | "positive" | "danger" | "warning";
}

@customElement("merchello-return-timeline")
export class MerchelloReturnTimelineElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  returnData: ReturnDetailDto | null = null;

  private _buildMilestones(): TimelineMilestone[] {
    const ret = this.returnData;
    if (!ret) return [];

    const events: TimelineMilestone[] = [
      {
        label: localizeTerm(this, "merchelloReturns_timelineRequested", "Return requested"),
        timestamp: ret.dateRequested,
        detail: ret.customerNotes || undefined,
        tone: "default",
      },
    ];

    if (ret.dateApproved) {
      events.push({
        label: localizeTerm(this, "merchelloReturns_timelineApproved", "Return approved"),
        timestamp: ret.dateApproved,
        detail: ret.approvedBy
          ? localizeTerm(this, "merchelloReturns_approvedByActor", "Approved by %0%", ret.approvedBy)
          : undefined,
        tone: "positive",
      });
    }

    if (ret.dateRejected) {
      events.push({
        label: localizeTerm(this, "merchelloReturns_timelineRejected", "Return rejected"),
        timestamp: ret.dateRejected,
        detail: ret.rejectionReason || undefined,
        tone: "danger",
      });
    }

    if (ret.dateInTransit) {
      events.push({
        label: localizeTerm(this, "merchelloReturns_timelineInTransit", "Return shipped / in transit"),
        timestamp: ret.dateInTransit,
        detail:
          ret.carrier || ret.trackingNumber
            ? [ret.carrier, ret.trackingNumber].filter(Boolean).join(" — ")
            : undefined,
        tone: "default",
      });
    }

    if (ret.dateReceived) {
      events.push({
        label: localizeTerm(this, "merchelloReturns_timelineReceived", "Items received & inspected"),
        timestamp: ret.dateReceived,
        detail:
          ret.carrier || ret.trackingNumber
            ? [ret.carrier, ret.trackingNumber].filter(Boolean).join(" — ")
            : undefined,
        tone: "warning",
      });
    }

    if (ret.dateCompleted) {
      events.push({
        label: localizeTerm(this, "merchelloReturns_timelineCompleted", "Return settled & completed"),
        timestamp: ret.dateCompleted,
        detail: ret.formattedRefundAmount,
        tone: "positive",
      });
    }

    if (ret.dateCancelled) {
      events.push({
        label: localizeTerm(this, "merchelloReturns_timelineCancelled", "Return cancelled"),
        timestamp: ret.dateCancelled,
        detail: ret.cancellationReason || undefined,
        tone: "danger",
      });
    }

    return events;
  }

  override render() {
    const events = this._buildMilestones();
    if (events.length === 0) return nothing;

    return html`
      <ol class="timeline">
        ${events.map(
          (ev) => html`
            <li class="timeline-item tone-${ev.tone}">
              <span class="dot" aria-hidden="true"></span>
              <div class="body">
                <div class="row">
                  <strong>${ev.label}</strong>
                  <span class="time">${formatDateTime(ev.timestamp)}</span>
                </div>
                ${ev.detail ? html`<p class="detail">${ev.detail}</p>` : nothing}
              </div>
            </li>
          `,
        )}
      </ol>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .timeline {
      list-style: none;
      margin: 0;
      padding: 0;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .timeline-item {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
    }

    .dot {
      width: 10px;
      height: 10px;
      border-radius: 50%;
      margin-top: 6px;
      flex-shrink: 0;
      background: var(--uui-color-interactive);
    }

    .tone-positive .dot {
      background: var(--uui-color-positive-standalone);
    }

    .tone-danger .dot {
      background: var(--uui-color-danger-standalone);
    }

    .tone-warning .dot {
      background: var(--merchello-color-warning-status-background, #8a6500);
    }

    .body {
      flex: 1;
      min-width: 0;
    }

    .row {
      display: flex;
      justify-content: space-between;
      align-items: baseline;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .time {
      font-size: 0.78rem;
      color: var(--uui-color-text-alt);
    }

    .detail {
      margin: 4px 0 0;
      font-size: 0.85rem;
      color: var(--uui-color-text-alt);
      white-space: pre-wrap;
    }
  `;
}

export default MerchelloReturnTimelineElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-timeline": MerchelloReturnTimelineElement;
  }
}
