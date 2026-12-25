import { DocumentEntityType, type DocumentTemplateDto } from "@orders/types/order.types.js";

const ENTITY_ORDER = [DocumentEntityType.Order, DocumentEntityType.Shipment, DocumentEntityType.Invoice];

/**
 * The template that is chosen at first for printing or exporting orders. Each kind of document has its own default, so a
 * default for orders goes before one for shipments, and that before one for invoices. The renderers use the same rule
 * when no template is named (DocumentTemplateExtensions.cs).
 */
export function findDefaultForOrders(templates: DocumentTemplateDto[]): DocumentTemplateDto | undefined {
  const defaults = templates.filter((template) => template.isDefault);
  for (const entityType of ENTITY_ORDER) {
    const match = defaults.find((template) => template.entityType === entityType);
    if (match) return match;
  }

  return templates[0];
}
