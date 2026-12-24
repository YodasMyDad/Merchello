/** Thrown when nobody can say yet whether the shopper was charged. The message never reads as a decline. */
export class UnconfirmedPaymentError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "UnconfirmedPaymentError";
  }
}
