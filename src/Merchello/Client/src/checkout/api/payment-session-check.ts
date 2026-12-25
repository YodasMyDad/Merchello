import type { OrderTotalShown } from "../engine/order-total.js";
import type { PaymentSessionResultDto } from "../types/checkout.types.js";
import { fetchWithTimeout } from "./checkout-api.js";

export interface CheckPaymentSessionResultDto {
  /** True when the session still matches the basket, addresses, delivery, discounts and total. */
  isCurrent: boolean;
  /** Set when nothing may be charged for this basket, for example because an earlier payment is still confirming. */
  errorMessage?: string | null;
  /** Translation key for errorMessage. */
  errorMessageKey?: string | null;
}

/**
 * Asks the server whether a payment session may still be charged. Rejects when there is no clear answer, and the
 * caller must then not charge.
 */
export async function checkPaymentSession(
  session: PaymentSessionResultDto,
  shown?: OrderTotalShown,
): Promise<CheckPaymentSessionResultDto> {
  const response = await fetchWithTimeout(
    "/api/merchello/checkout/payment-session/check",
    {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Requested-With": "fetch" },
      body: JSON.stringify({
        invoiceId: session.invoiceId,
        sessionId: session.sessionId ?? null,
        providerAlias: session.providerAlias ?? "",
        methodAlias: session.methodAlias ?? null,
        ...shown,
      }),
    },
    15000,
  );
  if (response.status === 404 && !session.supportsSessionCheck) {
    // The session comes from a server without this check, for example while an update is being rolled out: pay as before
    return { isCurrent: true };
  }
  const result = (await response.json()) as Partial<CheckPaymentSessionResultDto> | null;
  if (typeof result?.isCurrent !== "boolean" || (!response.ok && !result.errorMessage)) {
    throw new Error(`Payment session check failed with status ${response.status}`);
  }
  return {
    isCurrent: response.ok && result.isCurrent,
    errorMessage: result.errorMessage ?? null,
    errorMessageKey: result.errorMessageKey ?? null,
  };
}

export interface StartCheckoutPaymentResultDto {
  success: boolean;
  /** True when the buyer now has to pay another amount than the page showed. */
  isTotalChanged: boolean;
  errorMessage?: string | null;
  errorMessageKey?: string | null;
}

/** Tells the server that the buyer of an agent's checkout starts to pay it. Rejects when there is no clear answer. */
export async function startCheckoutPayment(): Promise<StartCheckoutPaymentResultDto> {
  const response = await fetchWithTimeout(
    "/api/merchello/checkout/payment-session/start",
    { method: "POST", headers: { "Content-Type": "application/json", "X-Requested-With": "fetch" }, body: "{}" },
    15000,
  );
  const result = (await response.json().catch(() => null)) as Partial<StartCheckoutPaymentResultDto> | null;
  if (!result || (!response.ok && !result.errorMessage)) {
    throw new Error(`Starting the payment failed with status ${response.status}`);
  }
  return { ...result, success: response.ok && result.success === true, isTotalChanged: result.isTotalChanged === true };
}

export interface PaymentHoldDto {
  /** True when an earlier payment stops this basket from being charged. */
  isHeld: boolean;
  message?: string | null;
  /** Translation key for message. */
  messageKey?: string | null;
  /** True when the shopper may choose to pay again, after a warning that both payments could go through. */
  canPayAnotherWay: boolean;
  /** Idempotency keys that paying again must use. Null when the server does not know the order. */
  openPaymentKeys?: string[] | null;
}

const NO_HOLD: PaymentHoldDto = { isHeld: false, canPayAnotherWay: false };

/** Asks whether an earlier, unconfirmed payment is why this basket cannot be paid. */
export async function getPaymentHold(): Promise<PaymentHoldDto> {
  const response = await fetchWithTimeout("/api/merchello/checkout/payment-session/hold", {}, 15000);
  return response.ok ? { ...NO_HOLD, ...((await response.json()) as Partial<PaymentHoldDto> | null) } : NO_HOLD;
}

/** Lets the shopper pay another way. Returns the hold that remains, and rejects when there is no clear answer. */
export async function releasePaymentHold(): Promise<PaymentHoldDto> {
  const response = await fetchWithTimeout(
    "/api/merchello/checkout/payment-session/hold/release",
    { method: "POST", headers: { "Content-Type": "application/json", "X-Requested-With": "fetch" }, body: "{}" },
    15000,
  );
  if (!response.ok) {
    throw new Error(`Releasing the payment hold failed with status ${response.status}`);
  }
  return { ...NO_HOLD, ...((await response.json()) as Partial<PaymentHoldDto> | null) };
}
