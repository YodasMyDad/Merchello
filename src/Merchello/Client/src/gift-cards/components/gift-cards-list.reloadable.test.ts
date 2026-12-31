import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { GiftCardDetailDto } from "@gift-cards/types/gift-card.types.js";

const api = vi.hoisted(() => ({
  getGiftCards: vi.fn(),
  createGiftCard: vi.fn(),
  bulkGenerateGiftCards: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));
vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("confirm"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("modal"),
  UmbModalToken: class {},
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));
vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));
vi.mock("@stores/services/active-store.store.js", () => ({ getActiveStoreId: () => undefined }));
vi.mock("@extensions/components/merchello-extension-slots.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));

import { MerchelloGiftCardsListElement } from "@gift-cards/components/gift-cards-list.element.js";

interface Access extends HTMLElement {
  updateComplete: Promise<boolean>;
  _showIssueForm: boolean;
  _showBulkForm: boolean;
  _selectedCard: GiftCardDetailDto | null;
  _handleIssueCard(): Promise<void>;
  _handleBulkGenerate(): Promise<void>;
}

const card = (isReloadable: boolean): GiftCardDetailDto =>
  ({
    id: "gc-1",
    maskedCode: "****1234",
    cardType: "Digital",
    status: "Active",
    currencyCode: "GBP",
    currentBalance: 50,
    initialBalance: 50,
    isReloadable,
    transactions: [],
  }) as unknown as GiftCardDetailDto;

async function open(patch: Partial<Access>): Promise<Access> {
  const list = new MerchelloGiftCardsListElement() as unknown as Access;
  document.body.append(list);
  await vi.waitFor(() => expect(api.getGiftCards).toHaveBeenCalled());
  Object.assign(list, patch);
  await list.updateComplete;
  return list;
}

function reloadBox(list: HTMLElement): HTMLElement & { checked: boolean } {
  return list.shadowRoot!.querySelector('uui-checkbox[label="Can be reloaded"]')!;
}

function tick(box: HTMLElement & { checked: boolean }): void {
  box.checked = true;
  box.dispatchEvent(new Event("change"));
}

describe("gift cards that can be reloaded", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.getGiftCards.mockResolvedValue({ data: { items: [], pageIndex: 1, totalItems: 0, totalPages: 1 } });
    api.createGiftCard.mockResolvedValue({ data: card(true) });
    api.bulkGenerateGiftCards.mockResolvedValue({ data: { batchNumber: "B1", generatedCount: 1, giftCards: [] } });
  });
  afterEach(() => document.body.replaceChildren());

  it("issues one card as chosen, not reloadable unless staff say so", async () => {
    const list = await open({ _showIssueForm: true });
    expect(reloadBox(list).checked).toBe(false);
    await list._handleIssueCard();
    expect(api.createGiftCard).toHaveBeenLastCalledWith(expect.objectContaining({ isReloadable: false }));

    list._showIssueForm = true;
    await list.updateComplete;
    tick(reloadBox(list));
    await list._handleIssueCard();
    expect(api.createGiftCard).toHaveBeenLastCalledWith(expect.objectContaining({ isReloadable: true }));

    list._showIssueForm = true;
    await list.updateComplete;
    expect(reloadBox(list).checked).toBe(false);
  });

  it("issues a batch as chosen", async () => {
    const list = await open({ _showBulkForm: true });
    await list._handleBulkGenerate();
    expect(api.bulkGenerateGiftCards).toHaveBeenLastCalledWith(expect.objectContaining({ isReloadable: false }));

    list._showBulkForm = true;
    await list.updateComplete;
    tick(reloadBox(list));
    await list._handleBulkGenerate();
    expect(api.bulkGenerateGiftCards).toHaveBeenLastCalledWith(expect.objectContaining({ isReloadable: true }));
  });

  it("offers Reload only for a card that can be reloaded, and Adjust for both", async () => {
    const list = await open({ _selectedCard: card(false) });
    const button = (label: string): Element | null => list.shadowRoot!.querySelector(`uui-button[label="${label}"]`);
    expect(button("Reload")).toBeNull();
    expect(button("Adjust")).not.toBeNull();
    expect(list.shadowRoot!.querySelector(".not-reloadable")).not.toBeNull();

    list._selectedCard = card(true);
    await list.updateComplete;
    expect(button("Reload")).not.toBeNull();
    expect(button("Adjust")).not.toBeNull();
    expect(list.shadowRoot!.querySelector(".not-reloadable")).toBeNull();
  });
});
