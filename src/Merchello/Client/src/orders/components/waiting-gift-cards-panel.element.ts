import { LitElement, css, customElement, html, nothing, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { WaitingGiftCardDto } from "@gift-cards/types/gift-card.types.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { formatCurrency } from "@shared/utils/formatting.js";

/**
 * Bought gift cards of an order that were not issued by themselves, each with a button to issue it. Shows nothing when
 * there are none.
 * @fires gift-card-issued - When a card was issued, or was no longer waiting.
 */
@customElement("merchello-waiting-gift-cards-panel")
export class MerchelloWaitingGiftCardsPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) invoiceId = "";
  /** Another value loads the list again. */
  @property({ type: Number }) refreshTrigger = 0;

  @state() private _cards: WaitingGiftCardDto[] = [];
  @state() private _hasError = false;
  @state() private _isIssuing = false;

  #notificationContext?: UmbNotificationContext;
  #requestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  protected override updated(changed: Map<PropertyKey, unknown>): void {
    if (changed.has("invoiceId") || changed.has("refreshTrigger")) void this._load();
  }

  private async _load(): Promise<void> {
    const requestId = ++this.#requestId;
    if (!this.invoiceId) {
      this._cards = [];
      return;
    }

    const { data, error } = await MerchelloApi.getWaitingGiftCards(this.invoiceId);
    if (requestId !== this.#requestId) return;
    this._cards = data ?? [];
    this._hasError = Boolean(error);
  }

  private async _handleIssue(card: WaitingGiftCardDto): Promise<void> {
    if (this._isIssuing) return;

    this._isIssuing = true;
    const { error } = await MerchelloApi.issueWaitingGiftCard(this.invoiceId, {
      lineItemId: card.lineItemId,
      issuanceIndex: card.issuanceIndex,
    });
    this._isIssuing = false;
    this.#notificationContext?.peek(error ? "danger" : "positive", {
      data: {
        headline: error
          ? localizeTerm(this, "merchelloOrders_giftCardNotIssued", "Gift card not issued")
          : localizeTerm(this, "merchelloOrders_giftCardIssued", "Gift card issued"),
        message: error?.message ?? this._describe(card),
      },
    });
    await this._load();
    this.dispatchEvent(new CustomEvent("gift-card-issued"));
  }

  private _describe(card: WaitingGiftCardDto): string {
    return `${card.name ?? ""} (${formatCurrency(card.amount, card.currencyCode)})`.trim();
  }

  private _renderCard(card: WaitingGiftCardDto): unknown {
    const issueLabel = localizeTerm(this, "merchelloOrders_issueGiftCard", "Issue gift card");
    return html`
      <li>
        <div class="details">
          <strong>${this._describe(card)}</strong>
          <p>
            ${card.unclearRefundAmount != null
              ? localizeTerm(
                  this,
                  "merchelloOrders_waitingGiftCardUnclear",
                  "It is not clear what the refund of %0% was for: the gift card, or something else. Issue the card if the customer should still get it.",
                  formatCurrency(card.unclearRefundAmount, card.currencyCode),
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_waitingGiftCardFailed",
                  "This gift card is paid for, but could not be issued. Try again.",
                )}
          </p>
        </div>
        <uui-button
          look="primary"
          label="${issueLabel}: ${this._describe(card)}"
          ?disabled=${this._isIssuing}
          @click=${() => void this._handleIssue(card)}
        >
          ${issueLabel}
        </uui-button>
      </li>
    `;
  }

  override render(): unknown {
    if (this._hasError) {
      return html`<p class="panel" role="alert">
        ${localizeTerm(this, "merchelloOrders_waitingGiftCardsLoadFailed", "The gift cards of this order that wait for you could not be loaded.")}
      </p>`;
    }
    if (this._cards.length === 0) return nothing;

    return html`
      <section class="panel" aria-labelledby="waiting-title">
        <strong id="waiting-title">
          ${localizeTerm(this, "merchelloOrders_waitingGiftCardsTitle", "Gift cards that were not issued")}
        </strong>
        <ul>
          ${this._cards.map((card) => this._renderCard(card))}
        </ul>
      </section>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .panel {
      margin: 0 0 var(--uui-size-space-4);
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
      align-items: center;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-3);
    }

    .details {
      flex: 1 1 16rem;
      min-width: 0;
      overflow-wrap: anywhere;
    }

    .details p {
      margin: var(--uui-size-space-1) 0 0;
    }
  `;
}

export default MerchelloWaitingGiftCardsPanelElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-waiting-gift-cards-panel": MerchelloWaitingGiftCardsPanelElement;
  }
}
