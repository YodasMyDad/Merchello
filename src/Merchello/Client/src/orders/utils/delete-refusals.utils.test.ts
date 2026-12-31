import { describe, expect, it } from "vitest";
import { describeRefusals } from "@orders/utils/delete-refusals.utils.js";

const refuse = (invoiceNumber: string, reason: string) => ({ invoiceId: invoiceNumber, invoiceNumber, reason });

describe("describeRefusals", () => {
  it("names the orders with the same reason together", () => {
    expect(describeRefusals([refuse("INV-1", "Refund it."), refuse("INV-2", "Void it."), refuse("INV-3", "Refund it.")]))
      .toBe("INV-1, INV-3: Refund it.\nINV-2: Void it.");
  });

  it("keeps a long list short", () => {
    const refused = Array.from({ length: 8 }, (_, i) => refuse(`INV-${i + 1}`, "Refund it."));
    expect(describeRefusals(refused)).toBe("INV-1, INV-2, INV-3, INV-4, INV-5 +3: Refund it.");
  });

  it("is empty when nothing was refused", () => {
    expect(describeRefusals(undefined)).toBe("");
  });
});
