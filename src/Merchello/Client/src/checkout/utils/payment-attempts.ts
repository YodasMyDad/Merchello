import type { ChargeResult, ChargeTracking } from "../types/payment-adapter.types.js";
import { getChargeOutcome } from "./charge-result.js";
import { createIdempotencyKey } from "./security.js";

interface PaymentAttempt {
  /** The payment method and the order it pays for. */
  fingerprint: string;
  key: string;
  /** An earlier request with this key got no clear answer, or none at all because the page was reloaded. */
  mayBeCharged: boolean;
  /** The page that looks this payment up. Only there while the answer is missing. */
  returnUrl?: string;
  /** The gateway accepted the payment and confirms it later. */
  isPending?: boolean;
  /** The server knows how this payment ended. Only its returnUrl is still of use. */
  isOver?: boolean;
  /** How often a working server asked the gateway about this payment and still got no clear answer. */
  unconfirmedAnswers: number;
}

const STORAGE_KEY = "merchello_payment_attempts";
const MAX_ATTEMPTS = 10;
const MAX_UNCONFIRMED_ANSWERS = 2;

/**
 * The idempotency keys of payments that were sent and may have been charged. Paying again for the same order with the
 * same method reuses the key, also after a reload, so the server and the gateway see one payment and not two.
 */
export class PaymentAttempts {
  private _attempts: PaymentAttempt[] = PaymentAttempts._load();

  /** The key to send. It is only remembered once a request with it goes out. */
  public getKey(fingerprint: string): string {
    return this._find(fingerprint)?.key ?? createIdempotencyKey("pay");
  }

  /** Follows the requests of one payment and decides whether its key may be used again. */
  public track(fingerprint: string, key: string, returnUrl?: string): Required<ChargeTracking> {
    return {
      onChargeSent: () => {
        const known = this._find(fingerprint);
        this._replace(fingerprint, {
          fingerprint,
          key,
          returnUrl,
          mayBeCharged: known?.key === key,
          unconfirmedAnswers: known?.key === key ? known.unconfirmedAnswers : 0,
        });
      },
      onChargeAnswered: (result) => this._onAnswered(fingerprint, result),
    };
  }

  /**
   * The shopper chose to pay again. The first time the key of an unclear payment stays, so a payment that did go through
   * is found and not repeated. When that gave no answer either, a new payment is the only way left.
   * @param openKeys What the server says must be kept. Without it, this page decides.
   */
  public onPayAnotherWay(openKeys?: string[] | null): void {
    if (openKeys) {
      this.keepOnly(openKeys);
      return;
    }
    this._forget((a) => a.isPending === true || a.unconfirmedAnswers >= MAX_UNCONFIRMED_ANSWERS);
  }

  /** Forgets the keys of payments that can no longer be charged. The server knows which those are, this page does not. */
  public keepOnly(openKeys: string[]): void {
    this._forget((a) => !openKeys.includes(a.key));
  }

  /**
   * Where to look up a payment that never got a clear answer. Only once, so a shopper who comes back later with an empty
   * basket is not sent to an old order.
   */
  public takeReturnUrl(): string | null {
    const unclear = this._attempts.filter((a) => a.returnUrl);
    const url = unclear[unclear.length - 1]?.returnUrl ?? null;
    this._save(this._attempts.map((a) => ({ ...a, returnUrl: undefined })));
    return url;
  }

  private _onAnswered(fingerprint: string, result: ChargeResult): void {
    const attempt = this._find(fingerprint);
    if (!attempt) {
      return;
    }
    switch (getChargeOutcome(result)) {
      case "pending":
        this._replace(fingerprint, { ...attempt, isPending: true, returnUrl: undefined });
        return;
      case "busy":
        return;
      case "unconfirmed":
        this._replace(fingerprint, {
          ...attempt,
          isPending: false,
          mayBeCharged: true,
          // A failed request has an HTTP status. Without one, this is what the gateway itself told the server.
          unconfirmedAnswers: attempt.unconfirmedAnswers + (result.httpStatus === undefined ? 1 : 0),
        });
        return;
      case "refused":
      case "declined":
        // An error about this request says nothing about an earlier one, and only the server can tell them apart
        if (result.isPaymentAttemptOver ?? !attempt.mayBeCharged) {
          this._replace(fingerprint, null);
        }
        return;
      default:
        this._replace(fingerprint, null);
    }
  }

  private _forget(isOver: (attempt: PaymentAttempt) => boolean): void {
    this._save(
      this._attempts.filter((a) => a.returnUrl || !isOver(a)).map((a) => (isOver(a) ? { ...a, isOver: true } : a)),
    );
  }

  private _find(fingerprint: string): PaymentAttempt | undefined {
    return this._attempts.find((a) => a.fingerprint === fingerprint && !a.isOver);
  }

  private _replace(fingerprint: string, attempt: PaymentAttempt | null): void {
    const others = this._attempts.filter((a) => a.fingerprint !== fingerprint);
    this._save(attempt ? [...others, attempt] : others);
  }

  private _save(attempts: PaymentAttempt[]): void {
    this._attempts = attempts.slice(-MAX_ATTEMPTS);
    try {
      sessionStorage.setItem(STORAGE_KEY, JSON.stringify(this._attempts));
    } catch {
      // Storage is blocked: the keys last until the page is reloaded
    }
  }

  private static _load(): PaymentAttempt[] {
    try {
      const stored: unknown = JSON.parse(sessionStorage.getItem(STORAGE_KEY) ?? "[]");
      return Array.isArray(stored) ? stored.filter(isPaymentAttempt) : [];
    } catch {
      return [];
    }
  }
}

function isPaymentAttempt(value: unknown): value is PaymentAttempt {
  const attempt = value as Partial<PaymentAttempt> | null;
  return (
    typeof attempt?.fingerprint === "string" &&
    typeof attempt.key === "string" &&
    attempt.key.length > 0 &&
    typeof attempt.mayBeCharged === "boolean" &&
    (attempt.returnUrl === undefined || typeof attempt.returnUrl === "string") &&
    typeof attempt.unconfirmedAnswers === "number"
  );
}
