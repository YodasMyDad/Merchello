import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { GiftCardDetailDto } from "@gift-cards/types/gift-card.types.js";

const { revealGiftCardCode, permissions } = vi.hoisted(() => ({
  revealGiftCardCode: vi.fn(),
  permissions: new Set<string>(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    // The text of the template, which is enough to see what is shown.
    html: (strings: TemplateStringsArray, ...values: unknown[]) =>
      strings.reduce((text, part, i) => text + part + (["string", "number"].includes(typeof values[i]) ? values[i] : ""), ""),
    css: (..._args: unknown[]) => "",
    nothing: null,
    live: (v: unknown) => v,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
    property: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getGiftCards: vi.fn().mockResolvedValue({ data: { items: [], pageIndex: 1, totalItems: 0, totalPages: 1 } }),
    revealGiftCardCode,
  },
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: () => "$0.00",
  formatShortDate: () => "Jan 1, 2026",
  formatDateTime: () => "1 January 2026 at 00:00",
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(verb: string): boolean {
      return permissions.has(verb);
    }
  },
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  getActiveStoreId: () => undefined,
}));

vi.mock("@extensions/components/merchello-extension-slots.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));

import { MerchelloGiftCardsListElement } from "@gift-cards/components/gift-cards-list.element.js";

interface GiftCardsTestAccess {
  _selectedCard: GiftCardDetailDto | null;
  _handleRevealCode(): Promise<void>;
  _renderDetailPanel(card: GiftCardDetailDto): string;
}

const FULL_CODE = "GC-ABCDEFGH2345";

function createCard(id = "card-1"): GiftCardDetailDto {
  return {
    id,
    maskedCode: "GC-****-2345",
    cardType: "Digital",
    status: "Active",
    statusLabel: "Active",
    statusCssClass: "positive",
    initialBalance: 50,
    currentBalance: 50,
    currencyCode: "USD",
    isReloadable: true,
    hasPin: false,
    dateCreated: "2026-01-01T00:00:00Z",
    transactions: [],
  };
}

function createElement(...verbs: string[]): GiftCardsTestAccess {
  verbs.forEach((verb) => permissions.add(verb));
  const el = new MerchelloGiftCardsListElement();
  document.body.appendChild(el);
  const access = el as unknown as GiftCardsTestAccess;
  access._selectedCard = createCard();
  return access;
}

describe("MerchelloGiftCardsListElement full codes and permissions", () => {
  beforeEach(() => {
    revealGiftCardCode.mockReset();
    permissions.clear();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("offers neither reveal nor changes to somebody who may only look", () => {
    const panel = createElement()._renderDetailPanel(createCard());

    expect(panel).toContain("GC-****-2345");
    expect(panel).not.toContain("Reveal code");
    expect(panel).not.toContain("Reload");
  });

  it("offers reveal and changes separately", () => {
    const viewer = createElement("Merchello.GiftCards.ViewCodes")._renderDetailPanel(createCard());
    expect(viewer).toContain("Reveal code");
    expect(viewer).not.toContain("Reload");

    permissions.clear();
    const manager = createElement("Merchello.GiftCards.Manage")._renderDetailPanel(createCard());
    expect(manager).not.toContain("Reveal code");
    expect(manager).toContain("Reload");
  });

  it("shows the code after a reveal", async () => {
    revealGiftCardCode.mockResolvedValue({ data: { code: FULL_CODE } });
    const access = createElement("Merchello.GiftCards.ViewCodes");

    await access._handleRevealCode();

    expect(revealGiftCardCode).toHaveBeenCalledWith("card-1");
    expect(access._renderDetailPanel(access._selectedCard!)).toContain(FULL_CODE);
  });

  it("does not put the code on another card that was opened in the meantime", async () => {
    const access = createElement("Merchello.GiftCards.ViewCodes");
    revealGiftCardCode.mockImplementation(() => {
      access._selectedCard = createCard("card-2");
      return Promise.resolve({ data: { code: FULL_CODE } });
    });

    await access._handleRevealCode();

    expect(access._selectedCard).toEqual(createCard("card-2"));
  });

  it("keeps the masked code when the reveal fails", async () => {
    revealGiftCardCode.mockResolvedValue({ error: new Error("Forbidden") });
    const access = createElement("Merchello.GiftCards.ViewCodes");

    await access._handleRevealCode();

    expect(access._selectedCard).toEqual(createCard());
  });

  it("tells somebody who issues a card but may not reveal codes to copy it now", () => {
    const panel = createElement("Merchello.GiftCards.Manage")._renderDetailPanel({ ...createCard(), code: FULL_CODE });

    expect(panel).toContain(FULL_CODE);
    expect(panel).toContain("It is shown only once.");
  });
});
