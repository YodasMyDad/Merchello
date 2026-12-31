import { html, nothing } from "lit";
import type { TemplateResult } from "lit";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { noticeIcons } from "./form-fields.js";

/** The way out when a wallet or bank page never reports back. Shown only after the payment has run for a while. */
export function renderStopWaitingNotice(engine: CheckoutEngine): TemplateResult | typeof nothing {
  if (!engine.canStopWaiting) {
    return nothing;
  }
  return html`
    <div role="status" data-stop-waiting class="checkout-notice checkout-notice--neutral mb-3">
      ${noticeIcons.info}
      <div class="space-y-1">
        <p>
          ${engine.t(
            "checkout.paymentTakingLong",
            "Your payment is taking longer than usual. If the payment window has closed or nothing is happening, you can go back to your order.",
          )}
        </p>
        <p>${engine.payAnotherWayWarning}</p>
        <button type="button" class="checkout-link text-sm" @click=${() => void engine.stopWaitingForPayment()}>
          ${engine.t("checkout.stopWaiting", "Go back to my order")}
        </button>
      </div>
    </div>
  `;
}
