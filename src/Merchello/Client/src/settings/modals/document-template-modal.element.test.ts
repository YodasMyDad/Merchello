import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DocumentEntityType,
  DocumentOutputFormat,
  DocumentTemplateType,
  PdfPageSize,
  type DocumentTemplateDto,
} from "@orders/types/order.types.js";

const CANONICAL_CSV_COLUMNS = [
  "InvoiceNumber",
  "DateCreatedUtc",
  "CustomerName",
  "CustomerEmail",
  "CurrencyCode",
  "SubTotal",
  "Discount",
  "Shipping",
  "PaymentFee",
  "Tax",
  "Total",
  "PaymentStatus",
  "OrderStatus",
  "CustomOrderStatus",
  "ItemCount",
  "TrackingNumbers",
  "BillingCountry",
  "ShippingCountry",
  "PricesIncludeTax",
  "AdjustmentsAfterTax",
];

const apiMocks = vi.hoisted(() => ({
  getDocumentTemplateTokens: vi.fn(),
  getDocumentTemplateCsvColumns: vi.fn(),
  createDocumentTemplate: vi.fn(),
  updateDocumentTemplate: vi.fn(),
  resetDocumentTemplate: vi.fn(),
  previewDocumentTemplate: vi.fn(),
}));

const modalManagerMock = vi.hoisted(() => ({
  open: vi.fn(),
}));

const UMB_MODAL_MANAGER_SYM = vi.hoisted(() => Symbol("UMB_MODAL_MANAGER_CONTEXT"));
const UMB_CONFIRM_MODAL_SYM = vi.hoisted(() => Symbol("UMB_CONFIRM_MODAL"));

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  class FakeModalBaseElement extends LitElement {
    data: unknown;
    value: unknown;
    modalContext = { submit: vi.fn(), reject: vi.fn() };
    consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
      if (token === UMB_MODAL_MANAGER_SYM) {
        callback(modalManagerMock);
      }
    }
    observe(): void {}
  }
  return {
    UmbModalBaseElement: FakeModalBaseElement,
    UMB_CONFIRM_MODAL: UMB_CONFIRM_MODAL_SYM,
    UMB_MODAL_MANAGER_CONTEXT: UMB_MODAL_MANAGER_SYM,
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

vi.mock("@shared/components/load-error.element.js", () => ({}));
vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@umbraco-cms/backoffice/external/lit", async () => {
  const lit = await vi.importActual<typeof import("@umbraco-cms/backoffice/external/lit")>(
    "@umbraco-cms/backoffice/external/lit",
  );
  return lit;
});

import { MerchelloDocumentTemplateModalElement } from "@settings/modals/document-template-modal.element.js";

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
        { token: "{{block:orderMeta}}", label: "Order Metadata", category: "Blocks", description: "Order details", isBlock: true },
      ],
    });
    apiMocks.getDocumentTemplateCsvColumns.mockResolvedValue({
      data: [...CANONICAL_CSV_COLUMNS],
    });
    apiMocks.updateDocumentTemplate.mockResolvedValue({ data: sampleBuiltIn });
    apiMocks.createDocumentTemplate.mockResolvedValue({ data: sampleBuiltIn });
    apiMocks.previewDocumentTemplate.mockResolvedValue({
      data: {
        blob: new Blob(["%PDF-1.4 sample"], { type: "application/pdf" }),
        filename: "Invoice-Preview.pdf",
      },
    });
    modalManagerMock.open.mockReturnValue({
      onSubmit: () => Promise.resolve(),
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

  it("stores sanitized HTML preview text when preview endpoint returns text/html and sends pdfSettings for HTML print", async () => {
    apiMocks.previewDocumentTemplate.mockResolvedValue({
      data: {
        blob: new Blob(["<html><body><h1>Custom HTML</h1></body></html>"], { type: "text/html; charset=utf-8" }),
        filename: "Custom-Preview.html",
      },
    });

    const el = new MerchelloDocumentTemplateModalElement();
    el.data = {
      template: { ...sampleBuiltIn, isBuiltIn: false, outputFormat: DocumentOutputFormat.Html },
      readOnly: false,
      initialTab: "preview",
    };
    el.connectedCallback();

    await vi.waitFor(() => {
      expect((el as unknown as { _previewHtml: string | null })._previewHtml).toContain("Custom HTML");
    });
    expect((el as unknown as { _previewObjectUrl: string | null })._previewObjectUrl).toBeNull();
    const [previewRequest] = apiMocks.previewDocumentTemplate.mock.calls[0];
    expect(previewRequest.pdfSettings).not.toBeNull();
  });

  it("loads canonical CSV columns from API and emits only valid backend columns in CSV presets", async () => {
    const el = new MerchelloDocumentTemplateModalElement();
    el.data = {
      template: {
        ...sampleBuiltIn,
        id: "22222222-2222-2222-2222-222222222222",
        alias: "custom-csv",
        name: "Custom CSV",
        isBuiltIn: false,
        templateType: DocumentTemplateType.Export,
        entityType: DocumentEntityType.Order,
        outputFormat: DocumentOutputFormat.Csv,
        templateContent: "",
      },
      readOnly: false,
      initialTab: "content",
    };
    document.body.appendChild(el);
    await vi.waitFor(() => {
      expect(apiMocks.getDocumentTemplateCsvColumns).toHaveBeenCalledTimes(1);
    });
    await el.updateComplete;

    const chipTexts = Array.from(el.shadowRoot?.querySelectorAll(".token-chip") ?? []).map((b) =>
      b.textContent?.trim(),
    );
    expect(chipTexts).toEqual(CANONICAL_CSV_COLUMNS);
    expect(chipTexts).not.toContain("InvoiceDateUtc");
    expect(chipTexts).not.toContain("DiscountTotal");
    expect(chipTexts).not.toContain("ShippingCost");
    expect(chipTexts).not.toContain("TaxTotal");
    expect(chipTexts).not.toContain("LineItemCount");

    // Click Accounting Summary preset and verify every column is canonical
    const buttons = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []);
    const accountingBtn = buttons.find((b) => b.textContent?.includes("Accounting Summary"));
    expect(accountingBtn).toBeTruthy();
    accountingBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));
    await el.updateComplete;

    const content = (el as unknown as { _templateContent: string })._templateContent;
    const cols = content.split(",").map((c) => c.trim()).filter(Boolean);
    expect(cols.length).toBeGreaterThan(5);
    for (const col of cols) {
      expect(CANONICAL_CSV_COLUMNS).toContain(col);
    }
  });

  it("confirms via UMB_CONFIRM_MODAL before overwriting non-empty content and before discarding dirty close", async () => {
    const el = new MerchelloDocumentTemplateModalElement();
    el.data = {
      template: { ...sampleBuiltIn, isBuiltIn: false, templateContent: "<p>Existing HTML</p>" },
      readOnly: false,
      initialTab: "content",
    };
    document.body.appendChild(el);
    await el.updateComplete;

    // Reject overwrite confirmation -> existing HTML stays intact
    modalManagerMock.open.mockReturnValueOnce({
      onSubmit: () => Promise.reject(new Error("cancelled")),
    });
    await (
      el as unknown as {
        _applyTemplatePreset: (v: string, h: string, c: string, l: string) => Promise<void>;
      }
    )._applyTemplatePreset("<p>New</p>", "Replace", "Overwrite?", "Apply");
    expect(modalManagerMock.open).toHaveBeenCalledWith(
      el,
      UMB_CONFIRM_MODAL_SYM,
      expect.objectContaining({ data: expect.objectContaining({ color: "danger" }) }),
    );
    expect((el as unknown as { _templateContent: string })._templateContent).toBe("<p>Existing HTML</p>");

    // Dirty close opens discard changes confirmation
    (el as unknown as { _isDirty: boolean })._isDirty = true;
    modalManagerMock.open.mockReturnValueOnce({
      onSubmit: () => Promise.reject(new Error("stay")),
    });
    await (el as unknown as { _handleClose: () => Promise<void> })._handleClose();
    expect(el.modalContext?.reject).not.toHaveBeenCalled();

    modalManagerMock.open.mockReturnValueOnce({
      onSubmit: () => Promise.resolve(),
    });
    await (el as unknown as { _handleClose: () => Promise<void> })._handleClose();
    expect(el.modalContext?.reject).toHaveBeenCalledTimes(1);
  });

  it("reconciles incompatible formats/tabs on templateType change, previews CSV, clears stale preview on error, and guards partial hex", async () => {
    const el = new MerchelloDocumentTemplateModalElement();
    el.data = { readOnly: false };
    document.body.appendChild(el);
    await el.updateComplete;

    const internals = el as unknown as {
      _templateType: DocumentTemplateType;
      _outputFormat: DocumentOutputFormat;
      _activeTab: string;
      _previewCsv: string | null;
      _previewError: string | null;
      _handleTemplateTypeChange: (t: DocumentTemplateType) => void;
      _handleOutputFormatChange: (f: DocumentOutputFormat) => void;
      _loadPreview: () => Promise<void>;
      _getSafeColorInputValue: (hex: string | null | undefined, fallback: string) => string;
    };

    // Partial hex falls back cleanly, 3-digit expands to 6-digit
    expect(internals._getSafeColorInputValue("#1d", "#1d4ed8")).toBe("#1d4ed8");
    expect(internals._getSafeColorInputValue("#abc", "#1d4ed8")).toBe("#aabbcc");
    expect(internals._getSafeColorInputValue("#ff00aa", "#1d4ed8")).toBe("#ff00aa");

    // Switching Print -> Export resets format from Pdf to Csv
    internals._handleTemplateTypeChange(DocumentTemplateType.Export);
    expect(internals._outputFormat).toBe(DocumentOutputFormat.Csv);

    // CSV export supports live preview
    apiMocks.previewDocumentTemplate.mockResolvedValueOnce({
      data: {
        blob: new Blob(["InvoiceNumber,Total\nINV-1,100.00"], { type: "text/csv; charset=utf-8" }),
        filename: "Export-Preview.csv",
      },
    });
    await internals._loadPreview();
    expect(internals._previewCsv).toContain("InvoiceNumber,Total");

    // Preview failure clears stale CSV output
    apiMocks.previewDocumentTemplate.mockResolvedValueOnce({
      error: { message: "Unknown CSV column" },
    });
    await internals._loadPreview();
    expect(internals._previewCsv).toBeNull();
    expect(internals._previewError).toBe("Unknown CSV column");

    // Switching Export format from Csv -> Xml resets active content/preview tab back to settings
    internals._activeTab = "content";
    internals._handleOutputFormatChange(DocumentOutputFormat.Xml);
    expect(internals._activeTab).toBe("settings");
  });
});
