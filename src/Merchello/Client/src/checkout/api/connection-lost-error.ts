/** Thrown when the shop gave no answer: the connection was lost, or it took too long. The page says so in its own words. */
export class ConnectionLostError extends Error {
  constructor(cause: unknown) {
    super(cause instanceof Error ? cause.message : "The connection was lost.");
    this.name = "ConnectionLostError";
  }
}
