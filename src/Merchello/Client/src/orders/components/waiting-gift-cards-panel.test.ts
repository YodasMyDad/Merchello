import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getWaitingGiftCards: vi.fn(),
  issueWaitingGiftCard: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => ({
  LitElement: class extends HTMLElement {},
  html: (strings: TemplateStringsArray, ...values: unknown[]) => ({ strings: [...strings], values }),
  css: () => "",
  nothing: null,
  customElement: (tagName: string) => (target: CustomElementConstructor) => {
    if (!customElements.get(tagName)) customElements.define(tagName, target);
    return target;
  },
  property: () => () => {},
  state: () => () => {},
}));

const peek = vi.hoisted(() => vi.fn());
vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: CustomElementConstructor) =>
    class extends base {
      consumeContext(_token: unknown, use: (context: unknown) => void): void {
        use({ peek });
      }
    },
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: "notification" }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: apiMocks }));

import { MerchelloWaitingGiftCardsPanelElement } from "@orders/components/waiting-gift-cards-panel.element.js";
import type { WaitingGiftCardDto } from "@gift-cards/types/gift-card.types.js";

interface Internals {
  invoiceId: string;
  _load: () => Promise<void>;
  _handleIssue: (card: WaitingGiftCardDto) => Promise<void>;
  render: () => unknown;
}

/** Everything a template shows, as one text. */
function textOf(template: unknown): string {
  if (Array.isArray(template)) return template.map(textOf).join(" ");
  if (template && typeof template === "object" && "strings" in template) {
    const { strings, values } = template as { strings: string[]; values: unknown[] };
    return strings.map((part, i) => part + textOf(values[i])).join("");
  }
  return typeof template === "string" ? template : "";
}

const card = (values: Partial<WaitingGiftCardDto> = {}): WaitingGiftCardDto => ({
  lineItemId: "line-1",
  issuanceIndex: 1,
  name: "Voucher",
  amount: 50,
  currencyCode: "GBP",
  unclearRefundAmount: 50,
  ...values,
});

describe("waiting gift cards panel", () => {
  let element: MerchelloWaitingGiftCardsPanelElement;
  let panel: Internals;

  beforeEach(() => {
    vi.clearAllMocks();
    element = new MerchelloWaitingGiftCardsPanelElement();
    panel = element as unknown as Internals;
    panel.invoiceId = "invoice-1";
  });

  it("shows nothing when every card was issued", async () => {
    apiMocks.getWaitingGiftCards.mockResolvedValue({ data: [] });
    await panel._load();

    expect(apiMocks.getWaitingGiftCards).toHaveBeenCalledWith("invoice-1");
    expect(panel.render()).toBeNull();
  });

  it("says why each card waits and offers to issue it", async () => {
    apiMocks.getWaitingGiftCards.mockResolvedValue({ data: [card(), card({ issuanceIndex: 2, unclearRefundAmount: null })] });
    await panel._load();

    const text = textOf(panel.render());
    expect(text).toContain("It is not clear what the refund of £50.00 was for");
    expect(text).toContain("is paid for, but could not be issued");
    expect(text).toContain("Issue gift card: Voucher (£50.00)");
  });

  it("says so when the cards cannot be loaded", async () => {
    apiMocks.getWaitingGiftCards.mockResolvedValue({ error: new Error("Server error") });
    await panel._load();

    expect(textOf(panel.render())).toContain("could not be loaded");
  });

  it("issues a card once, also after a double click, and tells the page", async () => {
    let finish: (result: unknown) => void = () => {};
    apiMocks.issueWaitingGiftCard.mockReturnValue(new Promise((resolve) => (finish = resolve)));
    apiMocks.getWaitingGiftCards.mockResolvedValue({ data: [] });
    const issued = vi.fn();
    element.addEventListener("gift-card-issued", issued);

    const first = panel._handleIssue(card());
    const second = panel._handleIssue(card());
    finish({ data: {} });
    await Promise.all([first, second]);

    expect(apiMocks.issueWaitingGiftCard).toHaveBeenCalledTimes(1);
    expect(apiMocks.issueWaitingGiftCard).toHaveBeenCalledWith("invoice-1", { lineItemId: "line-1", issuanceIndex: 1 });
    expect(peek).toHaveBeenCalledWith("positive", expect.anything());
    expect(issued).toHaveBeenCalledTimes(1);
  });

  it("shows the answer of the server when somebody else was faster", async () => {
    apiMocks.issueWaitingGiftCard.mockResolvedValue({ error: new Error("This gift card was issued already.") });
    apiMocks.getWaitingGiftCards.mockResolvedValue({ data: [] });

    await panel._handleIssue(card());

    expect(peek).toHaveBeenCalledWith("danger", {
      data: { headline: "Gift card not issued", message: "This gift card was issued already." },
    });
    expect(panel.render()).toBeNull();
  });
});
