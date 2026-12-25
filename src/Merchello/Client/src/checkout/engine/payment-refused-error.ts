/** Thrown when a payment must not go ahead. Nothing has been charged, and the message says why. */
export class PaymentRefusedError extends Error {
  /**
   * @param getMessage Builds the message, and again after the reload, because the total in it can still change.
   * @param needsNewSession True when the open payment session no longer matches the order and must be replaced.
   */
  constructor(
    public readonly getMessage: () => string,
    public readonly needsNewSession = false,
  ) {
    super(getMessage());
    this.name = "PaymentRefusedError";
  }
}
