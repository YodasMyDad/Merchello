import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getFulfilmentProviderOptions: vi.fn(),
  getSupplier: vi.fn(),
  createSupplier: vi.fn(),
  updateSupplier: vi.fn(),
  testSupplierFtpConnection: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({
      strings: [...strings],
      values,
    }),
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
    LitElement: TestLitElement,
  };
});

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UmbModalBaseElement: class extends HTMLElement {
    data: unknown;
    value: unknown;
    modalContext = { submit: vi.fn(), reject: vi.fn() };
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  },
}));

vi.mock("@shared/components/load-error.element.js", () => ({}));
vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@shared/components/actions-dropdown.element.js", () => ({}));

import { MerchelloSupplierModalElement } from "@suppliers/modals/supplier-modal.element.js";

describe("supplier modal - Supplier Direct email CSV and formatting options", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.getFulfilmentProviderOptions.mockResolvedValue({
      data: [
        {
          configurationId: "cfg-sd-of-this-store",
          sharedConfigurationId: "cfg-sd", // The one that suppliers use, because all stores share them
          providerKey: "supplier-direct",
          displayName: "Supplier Direct",
          isEnabled: true,
        },
      ],
    });
    apiMocks.createSupplier.mockResolvedValue({ data: { id: "sup-1", name: "Belts Co" } });
    apiMocks.updateSupplier.mockResolvedValue({ data: { id: "sup-1", name: "Belts Co" } });
  });

  it("loads and round-trips email CSV attachment, empty body, and CSV formatting flags", async () => {
    apiMocks.getSupplier.mockResolvedValueOnce({
      data: {
        id: "sup-1",
        name: "Belts Co",
        contactEmail: "contact@belts.test",
        fulfilmentProviderConfigurationId: "cfg-sd",
        supplierDirectProfile: {
          submissionTrigger: "OnPaid",
          deliveryMethod: "Email",
          emailSettings: {
            recipientEmail: "easycsv@belts.test",
            subjectTemplate: "Belts Order {Date:yyyy-MM-dd}",
            attachCsv: true,
            useEmptyBody: true,
          },
          csvSettings: {
            fileNameTemplate: "Belts_{OrderNumber}.csv",
            quoteAllFields: true,
            includeUtf8Bom: false,
            sanitizeFormulas: false,
            columns: {
              OrderNumber: "Order Number",
              CountryName: "Country",
              CountyStateName: "County",
              OrderDate: "Order Date",
            },
          },
        },
      },
    });

    const element = new MerchelloSupplierModalElement();
    element.data = {
      supplier: {
        id: "sup-1",
        name: "Belts Co",
        warehouseCount: 1,
        fulfilmentProviderConfigurationId: "cfg-sd",
      },
    };

    element.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    const state = element as unknown as Record<string, unknown>;
    expect(state._emailSubjectTemplate).toBe("Belts Order {Date:yyyy-MM-dd}");
    expect(state._emailAttachCsv).toBe(true);
    expect(state._emailUseEmptyBody).toBe(true);
    expect(state._csvFileNameTemplate).toBe("Belts_{OrderNumber}.csv");
    expect(state._csvQuoteAllFields).toBe(true);
    expect(state._csvIncludeUtf8Bom).toBe(false);
    expect(state._csvSanitizeFormulas).toBe(false);
    expect(state._useCustomCsvSettings).toBe(true);

    // Reorder column down and verify order changes
    (element as unknown as { _moveCsvColumn: (index: number, direction: -1 | 1) => void })._moveCsvColumn(0, 1);
    const built = (element as unknown as { _buildSupplierDirectProfile: () => Record<string, unknown> })._buildSupplierDirectProfile();

    expect(built).toEqual({
      submissionTrigger: "OnPaid",
      deliveryMethod: "Email",
      emailSettings: {
        recipientEmail: "easycsv@belts.test",
        ccAddresses: undefined,
        subjectTemplate: "Belts Order {Date:yyyy-MM-dd}",
        attachCsv: true,
        useEmptyBody: true,
      },
      csvSettings: {
        fileNameTemplate: "Belts_{OrderNumber}.csv",
        quoteAllFields: true,
        includeUtf8Bom: false,
        sanitizeFormulas: false,
        columns: {
          CountryName: "Country",
          OrderNumber: "Order Number",
          CountyStateName: "County",
          OrderDate: "Order Date",
        },
        staticColumns: undefined,
      },
    });
  });

  it("does not save a supplier that could not be loaded, and loads it again on request", async () => {
    apiMocks.getSupplier.mockResolvedValueOnce({ error: new Error("Server down") });
    apiMocks.getSupplier.mockResolvedValueOnce({
      data: { id: "sup-1", name: "Belts Co", code: "BELT", contactEmail: "contact@belts.test" },
    });
    const element = new MerchelloSupplierModalElement();
    element.data = { supplier: { id: "sup-1", name: "Belts Co", warehouseCount: 1 } };
    const internals = element as unknown as {
      _supplierLoadError: string | null;
      _code: string;
      _handleSave(): Promise<void>;
      _loadSupplierDetailsIfEditing(): Promise<void>;
    };

    element.connectedCallback();
    await vi.waitFor(() => expect(internals._supplierLoadError).toBe("Server down"));
    await internals._handleSave();
    expect(apiMocks.updateSupplier).not.toHaveBeenCalled();

    await internals._loadSupplierDetailsIfEditing();
    expect(internals._supplierLoadError).toBeNull();
    internals._code = "";
    await internals._handleSave();
    expect(apiMocks.updateSupplier).toHaveBeenCalledWith("sup-1", { code: "" });
  });

  it("emits CSV formatting flags even when custom columns are disabled", () => {
    const element = new MerchelloSupplierModalElement();
    const state = element as unknown as Record<string, unknown>;
    state._deliveryMethod = "Email";
    state._emailAttachCsv = true;
    state._useCustomCsvSettings = false;
    state._csvFileNameTemplate = "Orders_{Date:yyyy-MM-dd}.csv";
    state._csvQuoteAllFields = true;
    state._csvIncludeUtf8Bom = false;
    state._csvSanitizeFormulas = false;

    const csv = (element as unknown as { _buildCsvSettings: () => Record<string, unknown> })._buildCsvSettings();
    expect(csv).toEqual({
      fileNameTemplate: "Orders_{Date:yyyy-MM-dd}.csv",
      quoteAllFields: true,
      includeUtf8Bom: false,
      sanitizeFormulas: false,
    });
  });

  it("validates custom CSV columns on Email delivery when attachCsv is enabled", async () => {
    const element = new MerchelloSupplierModalElement();
    element.connectedCallback();
    await Promise.resolve();

    const state = element as unknown as Record<string, unknown>;
    state._name = "Belts Co";
    state._contactEmail = "orders@belts.test";
    state._fulfilmentProviderConfigurationId = "cfg-sd";
    state._deliveryMethod = "Email";
    state._emailAttachCsv = true;
    state._useCustomCsvSettings = true;
    state._csvColumns = [{ field: "OrderNumber", header: "" }];

    const isValid = (element as unknown as { _validate: () => boolean })._validate();
    expect(isValid).toBe(false);
    expect((state._errors as Record<string, string>).csvColumns).toBeTruthy();
  });

  it("includes OrderDate, CountyStateName, and CountryName in built-in CSV fields", () => {
    const element = new MerchelloSupplierModalElement();
    const fields = (element as unknown as { _getBuiltInCsvFields: () => Array<{ key: string }> })._getBuiltInCsvFields();
    const keys = fields.map((f) => f.key);
    expect(keys).toContain("OrderDate");
    expect(keys).toContain("CountyStateName");
    expect(keys).toContain("CountryName");
  });
});
