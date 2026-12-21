import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DocumentEntityType,
  DocumentOutputFormat,
  DocumentTemplateType,
  PdfPageSize,
  type DocumentTemplateDto,
} from "@orders/types/order.types.js";

const apiMocks = vi.hoisted(() => ({
  getDocumentTemplates: vi.fn(),
  resetDocumentTemplate: vi.fn(),
  deleteDocumentTemplate: vi.fn(),
}));

const modalManagerMock = vi.hoisted(() => ({
  open: vi.fn(),
}));

const notificationMock = vi.hoisted(() => ({
  peek: vi.fn(),
}));

const UMB_MODAL_MANAGER_SYM = vi.hoisted(() => Symbol("UMB_MODAL_MANAGER_CONTEXT"));
const UMB_NOTIFICATION_SYM = vi.hoisted(() => Symbol("UMB_NOTIFICATION_CONTEXT"));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
        if (token === UMB_MODAL_MANAGER_SYM) {
          callback(modalManagerMock);
        } else if (token === UMB_NOTIFICATION_SYM) {
          callback(notificationMock);
        }
      }
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: UMB_MODAL_MANAGER_SYM,
  UmbModalToken: class {},
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: UMB_NOTIFICATION_SYM,
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn(),
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));

import { MerchelloDocumentTemplatesTabElement } from "@settings/components/document-templates-tab.element.js";

describe("merchello-document-templates-tab", () => {
  const builtInCustomized: DocumentTemplateDto = {
    id: "11111111-1111-1111-1111-111111111111",
    alias: "invoice-pdf",
    name: "Invoice (PDF)",
    description: "Built-in invoice",
    templateType: DocumentTemplateType.Print,
    entityType: DocumentEntityType.Invoice,
    outputFormat: DocumentOutputFormat.Pdf,
    viewPath: null,
    templateContent: null,
    pdfSettings: {
      paperSize: PdfPageSize.A4,
      showLogo: true,
      logoMediaKey: null,
      documentTitle: null,
      customHeaderText: null,
      taxRegistrationNumber: null,
      showTaxRegistrationNumber: true,
      showStatusStamp: true,
      bankDetails: null,
      customFooterText: null,
      accentColorHex: null,
      showSkuColumn: true,
      showQuantityColumn: true,
      showUnitPriceColumn: true,
      showLineTotalColumn: true,
      showTaxColumn: false,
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

  const customCsvExport: DocumentTemplateDto = {
    ...builtInCustomized,
    id: "22222222-2222-2222-2222-222222222222",
    alias: "orders-csv",
    name: "Orders CSV",
    templateType: DocumentTemplateType.Export,
    entityType: DocumentEntityType.Order,
    outputFormat: DocumentOutputFormat.Csv,
    pdfSettings: null,
    isBuiltIn: false,
    isCustomized: false,
    isDefault: false,
  };

  beforeEach(() => {
    vi.clearAllMocks();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("renders inline error banner with Retry action on load failure and recovers on retry", async () => {
    apiMocks.getDocumentTemplates
      .mockResolvedValueOnce({ error: { message: "Database temporarily unavailable" } })
      .mockResolvedValueOnce({ data: [builtInCustomized] });

    const el = new MerchelloDocumentTemplatesTabElement();
    document.body.appendChild(el);
    await vi.waitFor(() => {
      expect(el.shadowRoot?.querySelector(".error-banner")).not.toBeNull();
    });

    const banner = el.shadowRoot?.querySelector(".error-banner");
    expect(banner?.getAttribute("role")).toBe("alert");
    expect(banner?.textContent).toContain("Database temporarily unavailable");

    const retryBtn = banner?.querySelector("uui-button");
    expect(retryBtn?.textContent).toContain("Retry");
    retryBtn?.dispatchEvent(new MouseEvent("click", { bubbles: true }));

    await vi.waitFor(() => {
      expect(el.shadowRoot?.querySelector(".error-banner")).toBeNull();
      expect(el.shadowRoot?.querySelector("uui-table")).not.toBeNull();
    });
  });

  it("renders an explicit empty state when no templates exist", async () => {
    apiMocks.getDocumentTemplates.mockResolvedValueOnce({ data: [] });

    const el = new MerchelloDocumentTemplatesTabElement();
    document.body.appendChild(el);
    await vi.waitFor(() => {
      expect(el.shadowRoot?.querySelector(".empty-state")).not.toBeNull();
    });

    expect(el.shadowRoot?.querySelector(".empty-state")?.textContent).toContain(
      "No document templates are configured for this store yet.",
    );
  });

  it("renders visible text labels on destructive Reset/Delete buttons and enables Preview for CSV exports", async () => {
    apiMocks.getDocumentTemplates.mockResolvedValueOnce({
      data: [builtInCustomized, customCsvExport],
    });

    const el = new MerchelloDocumentTemplatesTabElement();
    document.body.appendChild(el);
    await vi.waitFor(() => {
      expect(el.shadowRoot?.querySelectorAll("uui-table-row").length).toBe(2);
    });

    const rows = Array.from(el.shadowRoot?.querySelectorAll("uui-table-row") ?? []);
    const builtInDangerButtons = Array.from(rows[0].querySelectorAll('uui-button[color="danger"]'));
    expect(builtInDangerButtons.length).toBe(1);
    expect(builtInDangerButtons[0].textContent).toContain("Reset to Default");

    const csvDangerButtons = Array.from(rows[1].querySelectorAll('uui-button[color="danger"]'));
    expect(csvDangerButtons.length).toBe(1);
    expect(csvDangerButtons[0].textContent).toContain("Delete");

    // Both Print and CSV Export rows render Preview action with item identity
    const csvPreviewButton = Array.from(rows[1].querySelectorAll("uui-button")).find(
      (b) => b.getAttribute("label") === "Preview Orders CSV",
    );
    expect(csvPreviewButton).toBeTruthy();
  });
});
