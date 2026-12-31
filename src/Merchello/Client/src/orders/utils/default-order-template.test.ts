import { describe, expect, it } from "vitest";
import { DocumentEntityType, type DocumentTemplateDto } from "@orders/types/order.types.js";
import { findDefaultForOrders } from "@orders/utils/default-order-template.js";

function template(alias: string, entityType: DocumentEntityType, isDefault: boolean): DocumentTemplateDto {
  return { alias, entityType, isDefault } as DocumentTemplateDto;
}

describe("findDefaultForOrders", () => {
  const invoice = template("invoice-pdf", DocumentEntityType.Invoice, true);

  it("takes the default invoice while no other kind has a default", () => {
    const templates = [template("packing-slip-pdf", DocumentEntityType.Order, false), invoice];
    expect(findDefaultForOrders(templates)?.alias).toBe("invoice-pdf");
  });

  it("takes the default packing slip although an invoice template is a default too", () => {
    const templates = [invoice, template("my-packing-slip", DocumentEntityType.Order, true)];
    expect(findDefaultForOrders(templates)?.alias).toBe("my-packing-slip");
  });

  it("takes the first template when none is a default", () => {
    const templates = [
      template("first", DocumentEntityType.Invoice, false),
      template("second", DocumentEntityType.Order, false),
    ];
    expect(findDefaultForOrders(templates)?.alias).toBe("first");
    expect(findDefaultForOrders([])).toBeUndefined();
  });
});
