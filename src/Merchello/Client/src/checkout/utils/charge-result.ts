import type { ChargeResult, ChargeTracking } from "../types/payment-adapter.types.js";

/** Longer than the server waits for a gateway, so the server's own answer arrives first. */
export const CHARGE_TIMEOUT_MS = 90000;

export const UNCONFIRMED_CHARGE_MESSAGE =
  "We couldn't confirm your payment and you may have been charged. Please check your bank or email before trying again.";

/**
 * What an answer says about the money:
 * - `unconfirmed`: nobody knows, so it is never shown as a decline;
 * - `refused`: this request did not reach the gateway, which says nothing about an earlier one;
 * - `declined`: the gateway said no.
 */
export type ChargeOutcome = "completed" | "pending" | "needsAction" | "unconfirmed" | "busy" | "refused" | "declined";

export function createUnconfirmedChargeResult(httpStatus: number | undefined): ChargeResult {
  return {
    success: false,
    status: "unconfirmed",
    error: UNCONFIRMED_CHARGE_MESSAGE,
    errorMessage: UNCONFIRMED_CHARGE_MESSAGE,
    isAmbiguousFailure: true,
    ...(httpStatus === undefined ? {} : { httpStatus }),
  };
}

export function getChargeOutcome(result: ChargeResult): ChargeOutcome {
  // An error page of ASP.NET has a number here
  const status = typeof result.status === "string" ? result.status.toLowerCase() : undefined;
  const httpStatus = result.httpStatus ?? 200;
  if (status === "unconfirmed" && !result.success) {
    return "unconfirmed";
  }
  if (httpStatus === 429 || status === "notcharged") {
    return "busy";
  }
  if (httpStatus >= 500 || httpStatus === 408) {
    return "unconfirmed";
  }
  if (httpStatus >= 400) {
    return "refused";
  }
  if (status === "requiresaction") {
    return "needsAction";
  }
  if (result.success) {
    return status === "pending" ? "pending" : "completed";
  }
  return result.isAmbiguousFailure ? "unconfirmed" : "declined";
}

/**
 * Sends one charge request. A lost connection, a timeout, a server error or an unreadable answer comes back as
 * `unconfirmed`, never as an exception or a decline.
 */
export async function runCharge<T extends ChargeResult>(
  send: () => Promise<T>,
  tracking: ChargeTracking = {},
): Promise<ChargeResult & Partial<T>> {
  tracking.onChargeSent?.();
  let result: ChargeResult & Partial<T>;
  try {
    result = await send();
    if (getChargeOutcome(result) === "unconfirmed") {
      result = { ...result, ...createUnconfirmedChargeResult(result.httpStatus) };
    }
  } catch {
    result = createUnconfirmedChargeResult(0) as ChargeResult & Partial<T>;
  }
  tracking.onChargeAnswered?.(result);
  return result;
}
