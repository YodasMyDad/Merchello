import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DocumentEntityType,
  DocumentOutputFormat,
  DocumentTemplateType,
  PdfPageSize,
  type DocumentTemplateDto,
} from "@orders/types/order.types.js";

const apiMocks = vi.hoisted(() => ({
  getDocumentTemplateTokens: vi.fn(),
  createDocumentTemplate: vi.fn(),
  updateDocumentTemplate: vi.fn(),
  resetDocumentTemplate: vi.fn(),
  previewDocumentTemplate: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  class FakeModalBaseElement extends LitElement {
    data: unknown;
    value: unknown;
    modalContext = { submit: vi.fn(), reject: vi.fn() };
    consumeContext(): void {}
    observe(): void {}
  }
  return {
    UmbModalBaseElement: FakeModalBaseElement,
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UmbModalToken: class {},
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/media", () => ({
  UMB_MEDIA_PICKER_MODAL: Symbol("UMB_MEDIA_PICKER_MODAL"),
}));

vi.mock("@umbraco-cms/backoffice/imaging", () => ({}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

// Use LitElement directly so shadowRoot renders cleanly in happy-dom
vi.mock("@umbraco-cms/backoffice/external/lit", async () => {
  const lit = await vi.importActual<typeof import("@umbraco-cms/backoffice/external/lit")>(
    "@umbraco-cms/backoffice/external/lit",
  );
  return lit;
});

import { MerchelloDocumentTemplateModalElement } from "@settings/modals/document-template-modal.element.js";

// Fix prototype chain so FakeModalBaseElement can render Lit templates in tests
describe("document template customizer modal", () => {
  const sampleBuiltIn: DocumentTemplateDto = {
    id: "11111111-1111-1111-1111-111111111111",
    alias: "invoice-pdf",
    name: "Invoice (PDF)",
    description: "Built-in PDF invoice",
    templateType: DocumentTemplateType.Print,
    entityType: DocumentEntityType.Invoice,
    outputFormat: DocumentOutputFormat.Pdf,
    viewPath: null,
    templateContent: null,
    pdfSettings: {
      paperSize: PdfPageSize.Letter,
      showLogo: true,
      logoMediaKey: null,
      documentTitle: "TAX INVOICE",
      customHeaderText: null,
      taxRegistrationNumber: "GB123456789",
      showTaxRegistrationNumber: true,
      showStatusStamp: true,
      bankDetails: "IBAN: GB00TEST",
      customFooterText: "Net 30",
      accentColorHex: "#1d4ed8",
      showSkuColumn: true,
      showQuantityColumn: true,
      showUnitPriceColumn: true,
      showLineTotalColumn: true,
      showTaxColumn: true,
      showAddresses: true,
      showOrderMeta: true,
      showTotals: true,
    },
    isBuiltIn: true,
    isCustomized: true,
    isDefault: true,
    isEnabled: true,
    sortOrder: 10,
    dateCreated: "2026-01-01T00:00:00Z",
    dateUpdated: "2026-01-01T00:00:00Z",
  };

  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.getDocumentTemplateTokens.mockResolvedValue({
      data: [
        { token: "{{invoice.invoiceNumber}}", label: "Invoice Number", category: "Invoice", description: "Number", isBlock: false },
        { token: "{{block:lineItems}}", label: "Line Items Table", category: "Blocks", description: "Items", isBlock: true },
      ],
    });
    apiMocks.updateDocumentTemplate.mockResolvedValue({ data: sampleBuiltIn });
    apiMocks.createDocumentTemplate.mockResolvedValue({ data: sampleBuiltIn });
    apiMocks.previewDocumentTemplate.mockResolvedValue({
      data: {
        blob: new Blob(["%PDF-1.4 sample"], { type: "application/pdf" }),
        filename: "Invoice-Preview.pdf",
      },
    });
  });

  afterEach(() => {
    document.body.innerHTML = "";
    vi.restoreAllMocks();
  });

  it("loads structured PDF settings and persists them on update", async () => {
    const el = new MerchelloDocumentTemplateModalElement();
    el.data = { template: sampleBuiltIn, readOnly: false };
    el.connectedCallback();
    await Promise.resolve();

    await (el as unknown as { _handleSave: () => Promise<void> })._handleSave();

    expect(apiMocks.updateDocumentTemplate).toHaveBeenCalledTimes(1);
    const [id, payload] = apiMocks.updateDocumentTemplate.mock.calls[0];
    expect(id).toBe(sampleBuiltIn.id);
    expect(payload.alias).toBe("invoice-pdf");
    expect(payload.pdfSettings).toMatchObject({
      paperSize: PdfPageSize.Letter,
      documentTitle: "TAX INVOICE",
      bankDetails: "IBAN: GB00TEST",
      showTaxColumn: true,
    });
  });

  it("revokes created preview blob object URLs on disconnect", async () => {
    const origCreate = URL.createObjectURL;
    const origRevoke = URL.revokeObjectURL;
    const createSpy = vi.fn().mockReturnValue("blob:preview-pdf-1");
    const revokeSpy = vi.fn();
    Object.defineProperty(URL, "createObjectURL", { value: createSpy, configurable: true, writable: true });
    Object.defineProperty(URL, "revokeObjectURL", { value: revokeSpy, configurable: true, writable: true });

    try {
      const el = new MerchelloDocumentTemplateModalElement();
      el.data = { template: sampleBuiltIn, readOnly: false, initialTab: "preview" };
      el.connectedCallback();
      await vi.waitFor(() => {
        expect(apiMocks.previewDocumentTemplate).toHaveBeenCalledTimes(1);
        expect(createSpy).toHaveBeenCalledTimes(1);
      });

      el.disconnectedCallback();
      expect(revokeSpy).toHaveBeenCalledWith("blob:preview-pdf-1");
    } finally {
      Object.defineProperty(URL, "createObjectURL", { value: origCreate, configurable: true, writable: true });
      Object.defineProperty(URL, "revokeObjectURL", { value: origRevoke, configurable: true, writable: true });
    }
  });

  it("stores sanitized HTML preview text when preview endpoint returns text/html", async () => {
    apiMocks.previewDocumentTemplate.mockResolvedValue({
      data: {
        blob: new Blob(["<html><body><h1>Custom HTML</h1></body></html>"], { type: "text/html; charset=utf-8" }),
        filename: "Custom-Preview.html",
      },
    });

    const el = new MerchelloDocumentTemplateModalElement();
    el.data = {
      template: { ...sampleBuiltIn, outputFormat: DocumentOutputFormat.Html },
      readOnly: false,
      initialTab: "preview",
    };
    el.connectedCallback();

    await vi.waitFor(() => {
      expect((el as unknown as { _previewHtml: string | null })._previewHtml).toContain("Custom HTML");
    });
    expect((el as unknown as { _previewObjectUrl: string | null })._previewObjectUrl).toBeNull();
  });
});
