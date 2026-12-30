import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { LightDomElement } from "./light-dom-element.js";

/**
 * Configurable checkout section for customer order note, delivery instructions, and gift mode.
 * Only renders when at least one option is enabled in Backoffice Store Settings > Checkout.
 */
@customElement("merchello-order-notes-section")
export class MerchelloOrderNotesSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;

    const showNotes = Boolean(s.showOrderNotes);
    const showDeliveryInstructions = Boolean(
      s.showDeliveryInstructions && s.requiresShipping && !this.engine.isLocalPickup,
    );
    const showGiftOptions = Boolean(s.showGiftOptions);

    if (!showNotes && !showDeliveryInstructions && !showGiftOptions) {
      return nothing;
    }

    const sectionTitle =
      showGiftOptions && !showNotes && !showDeliveryInstructions
        ? this.engine.t("checkout.giftOptions", "Gift options")
        : showDeliveryInstructions && !showNotes && !showGiftOptions
          ? this.engine.t("checkout.deliveryInstructions", "Delivery instructions")
          : this.engine.t("checkout.orderNotesAndGiftOptions", "Order notes & gift options");

    const renderCounter = (currentLength: number, maxLength: number): TemplateResult | typeof nothing => {
      if (currentLength < Math.floor(maxLength * 0.75)) return nothing;
      return html`
        <p class="mt-1 text-end text-xs text-gray-500" aria-live="polite">
          ${currentLength} / ${maxLength}
        </p>
      `;
    };

    return html`
      <section class="checkout-section" aria-labelledby="checkout-order-notes-heading">
        <div class="checkout-section-header">
          <h2 id="checkout-order-notes-heading" class="checkout-section-title">${sectionTitle}</h2>
        </div>

        <div class="space-y-4">
          ${showDeliveryInstructions
            ? html`
                <div>
                  <label
                    for="checkout-delivery-instructions"
                    class="checkout-label-compact"
                  >
                    ${this.engine.t("checkout.deliveryInstructions", "Delivery instructions")}
                    <span class="font-normal text-gray-500">
                      (${this.engine.t("checkout.optional", "optional")})
                    </span>
                  </label>
                  <textarea
                    id="checkout-delivery-instructions"
                    name="deliveryInstructions"
                    rows="2"
                    maxlength="1000"
                    .value=${s.deliveryInstructions}
                    @input=${(e: Event) =>
                      this.engine.setDeliveryInstructions((e.target as HTMLTextAreaElement).value)}
                    @blur=${() => void this.engine.flushOrderNotes()}
                    placeholder=${this.engine.t(
                      "checkout.deliveryInstructionsPlaceholder",
                      "Gate code, safe place, or courier instructions...",
                    )}
                    class="checkout-input-compact w-full min-h-[4.5rem] py-2.5 resize-y"
                  ></textarea>
                  ${renderCounter(s.deliveryInstructions.length, 1000)}
                </div>
              `
            : nothing}

          ${showNotes
            ? html`
                <div>
                  <label
                    for="checkout-customer-note"
                    class="checkout-label-compact"
                  >
                    ${this.engine.t("checkout.orderNote", "Order note")}
                    <span class="font-normal text-gray-500">
                      (${this.engine.t("checkout.optional", "optional")})
                    </span>
                  </label>
                  <textarea
                    id="checkout-customer-note"
                    name="customerNote"
                    rows="2"
                    maxlength="2000"
                    .value=${s.customerNote}
                    @input=${(e: Event) =>
                      this.engine.setCustomerNote((e.target as HTMLTextAreaElement).value)}
                    @blur=${() => void this.engine.flushOrderNotes()}
                    placeholder=${this.engine.t(
                      "checkout.orderNotePlaceholder",
                      "Add a note for the store about your order...",
                    )}
                    class="checkout-input-compact w-full min-h-[4.5rem] py-2.5 resize-y"
                  ></textarea>
                  ${renderCounter(s.customerNote.length, 2000)}
                </div>
              `
            : nothing}

          ${showGiftOptions
            ? html`
                <div class="checkout-panel space-y-3">
                  <label for="checkout-is-gift" class="checkout-check">
                    <input
                      id="checkout-is-gift"
                      type="checkbox"
                      autocomplete="off"
                      .checked=${s.isGift}
                      aria-describedby=${s.isGift ? "checkout-is-gift-hint" : nothing}
                      @change=${(e: Event) =>
                        this.engine.setIsGift((e.target as HTMLInputElement).checked)}
                    />
                    <span>${this.engine.t("checkout.thisOrderIsAGift", "This order is a gift")}</span>
                  </label>

                  ${s.isGift
                    ? html`
                        <p id="checkout-is-gift-hint" class="checkout-field-hint ms-[1.875rem]">
                          ${this.engine.t(
                            "checkout.giftPricesHiddenNotice",
                            "Prices will be hidden on the packing slip.",
                          )}
                        </p>
                        <div class="pt-1">
                          <label
                            for="checkout-gift-message"
                            class="checkout-label-compact"
                          >
                            ${this.engine.t("checkout.giftMessage", "Gift message")}
                            <span class="font-normal text-gray-500">
                              (${this.engine.t("checkout.optional", "optional")})
                            </span>
                          </label>
                          <textarea
                            id="checkout-gift-message"
                            name="giftMessage"
                            rows="3"
                            maxlength="1000"
                            .value=${s.giftMessage}
                            @input=${(e: Event) =>
                              this.engine.setGiftMessage((e.target as HTMLTextAreaElement).value)}
                            @blur=${() => void this.engine.flushOrderNotes()}
                            placeholder=${this.engine.t(
                              "checkout.giftMessagePlaceholder",
                              "Write a personal message to include with your gift...",
                            )}
                            class="checkout-input-compact w-full min-h-[5rem] py-2.5 resize-y"
                          ></textarea>
                          ${renderCounter(s.giftMessage.length, 1000)}
                        </div>
                      `
                    : nothing}
                </div>
              `
            : nothing}

          ${s.orderNotesError
            ? html`<p role="alert" class="checkout-error">${s.orderNotesError}</p>`
            : nothing}
        </div>
      </section>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-order-notes-section": MerchelloOrderNotesSectionElement;
  }
}
