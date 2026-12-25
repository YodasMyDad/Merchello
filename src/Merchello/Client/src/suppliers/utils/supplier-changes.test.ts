import { describe, expect, it } from "vitest";
import type { SupplierDirectProfileDto } from "@suppliers/types/suppliers.types.js";
import { buildSupplierChanges, type SupplierFormValues } from "@suppliers/utils/supplier-changes.js";

const profile = (recipientEmail: string): SupplierDirectProfileDto =>
  ({ deliveryMethod: "Email", emailSettings: { recipientEmail } }) as SupplierDirectProfileDto;

const loaded: SupplierFormValues = {
  name: "Belts Co",
  code: "BELT",
  contactName: "Sam",
  contactEmail: "sam@belts.test",
  contactPhone: "123",
  fulfilmentProviderConfigurationId: "supplier-direct",
  supplierDirectProfile: profile("orders@belts.test"),
};

describe("buildSupplierChanges", () => {
  it("sends nothing when nothing was edited", () => {
    expect(
      buildSupplierChanges(loaded, { ...loaded, supplierDirectProfile: profile("orders@belts.test") }),
    ).toEqual({});
  });

  it("sends a cleared field as an empty text, and no other field", () => {
    expect(buildSupplierChanges(loaded, { ...loaded, contactPhone: "" })).toEqual({ contactPhone: "" });
  });

  it("sends an edited Supplier Direct profile alone", () => {
    const supplierDirectProfile = profile("new@belts.test");
    expect(buildSupplierChanges(loaded, { ...loaded, supplierDirectProfile })).toEqual({ supplierDirectProfile });
  });

  it("clears the provider and its profile with their flags", () => {
    expect(
      buildSupplierChanges(loaded, {
        ...loaded,
        fulfilmentProviderConfigurationId: "",
        supplierDirectProfile: undefined,
      }),
    ).toEqual({ shouldClearFulfilmentProviderId: true, shouldClearSupplierDirectProfile: true });
  });

  it("keeps the stored profile when the list of providers did not load", () => {
    expect(buildSupplierChanges(loaded, { ...loaded, supplierDirectProfile: undefined })).toEqual({});
  });
});
