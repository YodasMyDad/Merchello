import type { DeleteOrderRefusalDto } from "@orders/types/delete-orders.types.js";

const MAX_SHOWN = 5;

/** Names the orders that were not deleted, with the reason. Orders with the same reason are named together. */
export function describeRefusals(refused: DeleteOrderRefusalDto[] | undefined): string {
  const invoicesByReason = new Map<string, string[]>();
  for (const { invoiceNumber, reason } of refused ?? []) {
    invoicesByReason.set(reason, [...(invoicesByReason.get(reason) ?? []), invoiceNumber]);
  }

  return [...invoicesByReason]
    .map(([reason, invoices]) => {
      const more = invoices.length > MAX_SHOWN ? ` +${invoices.length - MAX_SHOWN}` : "";
      return `${invoices.slice(0, MAX_SHOWN).join(", ")}${more}: ${reason}`;
    })
    .join("\n");
}
