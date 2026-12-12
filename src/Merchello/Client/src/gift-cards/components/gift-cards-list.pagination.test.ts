import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// The bulk-action extension slot loads its own manifests; it is irrelevant to list paging.
vi.mock("@extensions/components/merchello-extension-slots.element.js", () => ({}));

import { MerchelloApi } from "@api/merchello-api.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import type { GiftCardListItemDto, GiftCardPageDto } from "@gift-cards/types/gift-card.types.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";
import "@gift-cards/components/gift-cards-list.element.js";
import type { MerchelloGiftCardsListElement } from "@gift-cards/components/gift-cards-list.element.js";

type GiftCardsQuery = Parameters<typeof MerchelloApi.getGiftCards>[0];

function createGiftCard(index: number): GiftCardListItemDto {
  return {
    id: `gc-${index}`,
    code: `GC-${index}`,
    maskedCode: `****-${index}`,
    cardType: "Digital",
    status: "Active",
    statusLabel: "Active",
    statusCssClass: "positive",
    initialBalance: 50,
    currentBalance: 50,
    currencyCode: "USD",
    isReloadable: false,
    hasPin: false,
    dateCreated: "2026-01-01T00:00:00Z",
  };
}

function createGiftCards(count: number): GiftCardListItemDto[] {
  return Array.from({ length: count }, (_, i) => createGiftCard(i + 1));
}

function page(items: GiftCardListItemDto[], pageIndex: number, totalItems: number, totalPages: number): { data: GiftCardPageDto } {
  return { data: { items, pageIndex, totalItems, totalPages } };
}

async function settle(el: MerchelloGiftCardsListElement): Promise<void> {
  for (let i = 0; i < 5; i++) {
    await new Promise((resolve) => setTimeout(resolve, 0));
    await el.updateComplete;
  }
}

async function mount(): Promise<MerchelloGiftCardsListElement> {
  const el = document.createElement("merchello-gift-cards-list") as MerchelloGiftCardsListElement;
  document.body.appendChild(el);
  await settle(el);
  return el;
}

function getPager(el: MerchelloGiftCardsListElement): (HTMLElement & { state: PaginationState }) | null {
  return el.shadowRoot!.querySelector("merchello-pagination");
}

function goToPage(el: MerchelloGiftCardsListElement, pageNumber: number): void {
  const detail: PageChangeEventDetail = { page: pageNumber };
  getPager(el)!.dispatchEvent(new CustomEvent("page-change", { detail, bubbles: true, composed: true }));
}

describe("F3: gift cards list steps back when the current page is emptied", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    // jsdom's ElementInternals lacks the form-association API the real uui-checkbox rows use.
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: vi.fn(),
        setValidity: vi.fn(),
        checkValidity: () => true,
        reportValidity: () => true,
        validity: {},
        validationMessage: "",
      }) as unknown as ElementInternals;
    // jsdom has no ResizeObserver; the real uui-table cells create one.
    vi.stubGlobal(
      "ResizeObserver",
      class {
        observe(): void {}
        unobserve(): void {}
        disconnect(): void {}
      },
    );
    applyCurrentUserPermissions({ hasSectionAccess: true, isAdmin: true });
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    document.body.innerHTML = "";
  });

  it("reloads the last populated page instead of showing the empty state without a pager", async () => {
    const getGiftCards = vi
      .spyOn(MerchelloApi, "getGiftCards")
      .mockResolvedValueOnce(page(createGiftCards(25), 1, 26, 2)) // initial page 1 of 2
      .mockResolvedValueOnce(page([], 2, 25, 1)) // page 2 after its only card left the filter
      .mockResolvedValueOnce(page(createGiftCards(25), 1, 25, 1));

    const el = await mount();
    expect(el.shadowRoot!.querySelectorAll("uui-table-row").length).toBe(25);

    goToPage(el, 2);
    await settle(el);

    expect(getGiftCards.mock.calls.map(([params]: [GiftCardsQuery?]) => params?.page)).toEqual([1, 2, 1]);
    expect(el.shadowRoot!.querySelector(".empty")).toBeNull();
    expect(el.shadowRoot!.querySelectorAll("uui-table-row").length).toBe(25);
    expect(getPager(el)?.state).toMatchObject({ page: 1, totalItems: 25, totalPages: 1 });
  });

  it("steps back only once when the server keeps reporting cards it does not return", async () => {
    const getGiftCards = vi
      .spyOn(MerchelloApi, "getGiftCards")
      .mockResolvedValueOnce(page(createGiftCards(25), 1, 60, 3))
      .mockResolvedValue(page([], 3, 30, 2));

    const el = await mount();
    goToPage(el, 3);
    await settle(el);

    expect(getGiftCards.mock.calls.map(([params]: [GiftCardsQuery?]) => params?.page)).toEqual([1, 3, 2]);
    expect(el.shadowRoot!.querySelector("uui-loader-bar")).toBeNull();
    expect(el.shadowRoot!.querySelector(".empty")).not.toBeNull();
  });

  it("keeps the genuine empty state when no cards exist at all", async () => {
    const getGiftCards = vi.spyOn(MerchelloApi, "getGiftCards").mockResolvedValue(page([], 1, 0, 0));

    const el = await mount();

    expect(getGiftCards).toHaveBeenCalledTimes(1);
    expect(el.shadowRoot!.querySelector(".empty")).not.toBeNull();
  });
});
