import { LitElement, css, customElement, html, nothing, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT, type UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import type { SubscriptionSetUpDto, SubscriptionSetUpLineDto } from "@subscriptions/types/subscription.types.js";
import "@shared/components/merchello-status-badge.element.js";

/**
 * Lists the subscriptions of an order that were paid but do not exist, and sets them up again.
 * @fires subscription-set-up - After an attempt, because it adds a note to the order.
 */
@customElement("merchello-subscription-set-up-panel")
export class MerchelloSubscriptionSetUpPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) invoiceId = "";
  @property({ type: Boolean }) canSetUp = false;
  @property({ type: Number }) refreshTrigger = 0;

  @state() private _lines: SubscriptionSetUpLineDto[] = [];
  @state() private _hasLoadError = false;
  @state() private _busyLineId?: string;
  @state() private _checkedLineIds: ReadonlySet<string> = new Set();

  #notificationContext?: UmbNotificationContext;
  #requestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override updated(changed: Map<string, unknown>): void {
    if (this.invoiceId && (changed.has("invoiceId") || changed.has("refreshTrigger"))) {
      void this._load();
    }
  }

  private async _load(): Promise<void> {
    const requestId = ++this.#requestId;
    const { data, error } = await MerchelloApi.getSubscriptionSetUp(this.invoiceId);
    if (requestId !== this.#requestId) return;

    this._hasLoadError = Boolean(error);
    this._show(data);
  }

  private _show(data?: SubscriptionSetUpDto): void {
    this._lines = data?.lines ?? [];
    this._checkedLineIds = new Set();
  }

  private _toggleChecked(lineItemId: string, isChecked: boolean): void {
    const next = new Set(this._checkedLineIds);
    if (isChecked) {
      next.add(lineItemId);
    } else {
      next.delete(lineItemId);
    }
    this._checkedLineIds = next;
  }

  private async _setUp(line: SubscriptionSetUpLineDto): Promise<void> {
    if (this._busyLineId) return;
    this._busyLineId = line.lineItemId;
    try {
      const { data, error } = await MerchelloApi.setUpSubscription(
        this.invoiceId,
        line.lineItemId,
        this._checkedLineIds.has(line.lineItemId),
      );
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloOrders_subscriptionSetUpFailed", "The subscription was not set up"),
            message: error?.message ?? "",
          },
        });
        await this._load();
      } else {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloOrders_subscriptionSetUpDone", "The subscription was set up"),
            message: line.name,
          },
        });
        this._show(data);
      }
    } finally {
      this._busyLineId = undefined;
    }
    this.dispatchEvent(new CustomEvent("subscription-set-up"));
  }

  private _renderLine(line: SubscriptionSetUpLineDto): unknown {
    const isChecked = this._checkedLineIds.has(line.lineItemId);
    const label = localizeTerm(this, "merchelloOrders_subscriptionSetUpAction", "Set up subscription");
    return html`
      <li>
        <div class="details">
          <strong>${line.name}</strong> × ${line.quantity}
          <merchello-status-badge .label=${line.statusLabel} .cssClass=${line.statusCssClass}></merchello-status-badge>
          ${line.message ? html`<p class="message">${line.message}</p>` : nothing}
          ${line.lastAttemptUtc
            ? html`<p>${localizeTerm(this, "merchelloOrders_subscriptionSetUpLastTry", "Last tried %0%", formatDateTime(line.lastAttemptUtc))}</p>`
            : nothing}
          ${this.canSetUp && line.canSetUp && line.requiresProviderCheck
            ? html`
                <uui-checkbox
                  label=${localizeTerm(
                    this,
                    "merchelloOrders_subscriptionSetUpChecked",
                    "I looked in the payment provider's dashboard and this subscription is not there",
                  )}
                  ?checked=${isChecked}
                  @change=${(e: Event) => this._toggleChecked(line.lineItemId, (e.target as HTMLInputElement).checked)}
                ></uui-checkbox>
              `
            : nothing}
        </div>
        ${this.canSetUp && line.canSetUp
          ? html`
              <uui-button
                look="primary"
                label=${label}
                ?disabled=${Boolean(this._busyLineId) || (line.requiresProviderCheck && !isChecked)}
                .state=${this._busyLineId === line.lineItemId ? "waiting" : undefined}
                @click=${() => void this._setUp(line)}
              >
                ${label}
              </uui-button>
            `
          : nothing}
      </li>
    `;
  }

  override render(): unknown {
    if (this._hasLoadError) {
      return html`
        <section role="alert">
          ${localizeTerm(
            this,
            "merchelloOrders_subscriptionSetUpLoadError",
            "The page could not check whether the subscriptions of this order were set up. Reload it.",
          )}
        </section>
      `;
    }
    if (this._lines.length === 0) return nothing;

    return html`
      <section aria-labelledby="title">
        <strong id="title">
          ${localizeTerm(this, "merchelloOrders_subscriptionSetUpTitle", "Paid subscriptions that were not set up")}
        </strong>
        <p>
          ${localizeTerm(
            this,
            "merchelloOrders_subscriptionSetUpHint",
            "The customer paid for the first period but will not be charged for renewals until the subscription is set up. Setting it up does not charge that period again.",
          )}
        </p>
        <ul>
          ${this._lines.map((line) => this._renderLine(line))}
        </ul>
      </section>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    section {
      margin-bottom: var(--uui-size-space-4);
      padding: var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      font-size: 0.875rem;
    }

    ul {
      margin: 0;
      padding: 0;
      list-style: none;
    }

    li {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-3);
    }

    .details {
      flex: 1 1 16rem;
      min-width: 0;
    }

    .message {
      overflow-wrap: anywhere;
    }

    uui-checkbox {
      display: block;
      margin-top: var(--uui-size-space-2);
    }

    p {
      margin: var(--uui-size-space-1) 0 0;
    }
  `;
}

export default MerchelloSubscriptionSetUpPanelElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-subscription-set-up-panel": MerchelloSubscriptionSetUpPanelElement;
  }
}
