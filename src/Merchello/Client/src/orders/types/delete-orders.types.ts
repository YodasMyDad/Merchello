/** Result of deleting orders */
export interface DeleteOrdersResultDto {
  /** The number of orders that were deleted */
  deletedCount: number;
  /** The orders that were kept, with the reason */
  refused?: DeleteOrderRefusalDto[];
}

/** An order that was not deleted */
export interface DeleteOrderRefusalDto {
  invoiceId: string;
  invoiceNumber: string;
  /** Why it was kept and what to do first */
  reason: string;
}
