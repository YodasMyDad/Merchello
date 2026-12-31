/** A refused save: somebody else changed the record after it was loaded for editing. */
export class ChangedSinceLoadedError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "ChangedSinceLoadedError";
  }
}
