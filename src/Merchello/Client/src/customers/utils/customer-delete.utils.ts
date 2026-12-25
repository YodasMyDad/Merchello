import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MERCHELLO_CUSTOMER_DELETED_MODAL } from "@customers/modals/customer-deleted-modal.token.js";
import type { CustomerDeleteResultDto } from "@customers/types/customer.types.js";

function isCustomerDeleteResult(data: unknown): data is CustomerDeleteResultDto {
  return typeof data === "object" && data !== null && Array.isArray((data as Partial<CustomerDeleteResultDto>).warnings);
}

/** The server sends a body only when it deleted the customer but something is left for staff to do. */
export function getCustomerDeleteWarnings(data: unknown): string[] {
  return isCustomerDeleteResult(data) ? data.warnings : [];
}

/** Shows the warnings until staff close them, because a notification would disappear. */
export async function showCustomerDeleteWarnings(
  host: Parameters<UmbModalManagerContext["open"]>[0],
  modalManager: UmbModalManagerContext,
  warnings: string[],
): Promise<void> {
  const modal = modalManager.open(host, MERCHELLO_CUSTOMER_DELETED_MODAL, { data: { warnings } });
  await modal.onSubmit().catch(() => undefined);
}
