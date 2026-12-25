import { beforeEach, describe, expect, it, vi } from "vitest";

const mocks = vi.hoisted(() => ({
  downloadCustomerStatement: vi.fn(),
  triggerBlobDownload: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => ({
  html: (strings: TemplateStringsArray, ...values: unknown[]): unknown => ({ strings: [...strings], values }),
  css: (): string => "",
  nothing: null,
  customElement: (tagName: string) => (target: CustomElementConstructor): CustomElementConstructor => {
    if (!customElements.get(tagName)) {
      customElements.define(tagName, target);
    }
    return target;
  },
  state: () => (): void => {},
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UmbModalToken: class {},
  UmbModalBaseElement: class extends HTMLElement {
    data: unknown;
    value: unknown;
    modalContext = { submit: vi.fn(), reject: vi.fn() };
    override get isConnected(): boolean {
      return true;
    }
    connectedCallback(): void {}
  },
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: { downloadCustomerStatement: mocks.downloadCustomerStatement },
}));

vi.mock("@shared/utils/file-download.js", () => ({ triggerBlobDownload: mocks.triggerBlobDownload }));

import { MerchelloGenerateStatementModalElement } from "@orders/modals/generate-statement-modal.element.js";

interface ModalInternals {
  data: { customerId: string; customerName: string; currencyCode: string };
  value: { downloaded: boolean } | undefined;
  modalContext: { submit: ReturnType<typeof vi.fn>; reject: ReturnType<typeof vi.fn> };
  _handleGenerate: () => Promise<void>;
  _handleCancel: () => void;
}

const flatten = (part: unknown): string => {
  if (Array.isArray(part)) {
    return part.map(flatten).join("");
  }
  if (part && typeof part === "object" && "strings" in part && "values" in part) {
    const template = part as { strings: string[]; values: unknown[] };
    return template.strings.map((text, i) => text + flatten(template.values[i])).join("");
  }
  return typeof part === "string" || typeof part === "number" ? String(part) : "";
};

const createModal = (): { modal: ModalInternals; text: () => string } => {
  const element = new MerchelloGenerateStatementModalElement();
  const modal = element as unknown as ModalInternals;
  modal.data = { customerId: "cust-1", customerName: "Jo", currencyCode: "GBP" };
  return { modal, text: () => flatten(element.render()) };
};

describe("generate statement modal", () => {
  beforeEach(() => vi.clearAllMocks());

  it("closes after the download when every invoice is on the statement", async () => {
    mocks.downloadCustomerStatement.mockResolvedValue({ blob: new Blob(["%PDF"]), omittedInvoiceCount: 0 });
    const { modal, text } = createModal();

    await modal._handleGenerate();

    expect(modal.modalContext.submit).toHaveBeenCalledOnce();
    expect(text()).not.toContain("omitted-note");
  });

  it("stays open and tells staff how many invoices are not on the statement", async () => {
    mocks.downloadCustomerStatement.mockResolvedValue({ blob: new Blob(["%PDF"]), omittedInvoiceCount: 3 });
    const { modal, text } = createModal();
    expect(text()).not.toContain("omitted-note");

    await modal._handleGenerate();

    expect(mocks.triggerBlobDownload).toHaveBeenCalledOnce();
    expect(modal.modalContext.submit).not.toHaveBeenCalled();
    expect(text()).toContain("Invoices that are not on it: 3.");
    expect(text()).toContain("Close");

    modal._handleCancel();
    expect(modal.modalContext.submit).toHaveBeenCalledOnce();
    expect(modal.modalContext.reject).not.toHaveBeenCalled();
    expect(modal.value).toEqual({ downloaded: true });
  });
});
