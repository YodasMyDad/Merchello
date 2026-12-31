/** The payment provider did not cancel a subscription. Staff who stopped it there themselves can cancel it in the shop. */
export class CancelRefusedError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "CancelRefusedError";
  }
}
