import type { StockConflictDto } from "@products/types/product.types.js";

/** A refused save that names, by ID, the stock figures that moved since the page loaded them. */
export class StockConflictError extends Error {
  readonly stockConflicts: StockConflictDto[];

  constructor(message: string, stockConflicts: StockConflictDto[]) {
    super(message);
    this.name = "StockConflictError";
    this.stockConflicts = stockConflicts;
  }
}
