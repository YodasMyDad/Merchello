import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import type { DraftOrderListItemDto, DraftOrderPageDto } from "@draft-orders/types/draft-order.types.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";
import "@draft-orders/components/draft-orders-list.element.js";
import type { MerchelloDraftOrdersListElement } from "@draft-orders/components/draft-orders-list.element.js";

type DraftOrdersQuery = Parameters<typeof MerchelloApi.getDraftOrders>[0];

function createDraft(index: number): DraftOrderListItemDto {
  return {
    id: `draft-${index}`,
    draftNumber: `DRAFT-${index}`,
    status: "Open",
    statusLabel: "Open",
    statusCssClass: "default",
    currencyCode: "USD",
    currencySymbol: "$",
    total: 100,
    formattedTotal: "$100.00",
    itemCount: 1,
    reserveInventory: false,
    dateCreated: "2026-01-01T00:00:00Z",
    dateUpdated: "2026-01-01T00:00:00Z",
  };
}

function createDrafts(count: number): DraftOrderListItemDto[] {
  return Array.from({ length: count }, (_, i) => createDraft(i + 1));
}

function page(items: DraftOrderListItemDto[], pageIndex: number, totalItems: number, totalPages: number): { data: DraftOrderPageDto } {
  return { data: { items, pageIndex, totalItems, totalPages } };
}

async function settle(el: MerchelloDraftOrdersListElement): Promise<void> {
  for (let i = 0; i < 5; i++) {
    await new Promise((resolve) => setTimeout(resolve, 0));
    await el.updateComplete;
  }
}

async function mount(): Promise<MerchelloDraftOrdersListElement> {
  const el = document.createElement("merchello-draft-orders-list") as MerchelloDraftOrdersListElement;
  document.body.appendChild(el);
  await settle(el);
  return el;
}

function getPager(el: MerchelloDraftOrdersListElement): (HTMLElement & { state: PaginationState }) | null {
  return el.shadowRoot!.querySelector("merchello-pagination");
}

function goToPage(el: MerchelloDraftOrdersListElement, pageNumber: number): void {
  const detail: PageChangeEventDetail = { page: pageNumber };
  getPager(el)!.dispatchEvent(new CustomEvent("page-change", { detail, bubbles: true, composed: true }));
}

describe("F3: draft orders list steps back when the current page is emptied", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    // jsdom's ElementInternals lacks the form-association API the real uui-input filters use.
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
    const getDraftOrders = vi
      .spyOn(MerchelloApi, "getDraftOrders")
      .mockResolvedValueOnce(page(createDrafts(25), 1, 26, 2)) // initial page 1 of 2
      .mockResolvedValueOnce(page([], 2, 25, 1)) // page 2 after its only row was deleted
      .mockResolvedValueOnce(page(createDrafts(25), 1, 25, 1));

    const el = await mount();
    expect(el.shadowRoot!.querySelectorAll("uui-table-row").length).toBe(25);

    goToPage(el, 2);
    await settle(el);

    expect(getDraftOrders.mock.calls.map(([params]: [DraftOrdersQuery?]) => params?.page)).toEqual([1, 2, 1]);
    expect(el.shadowRoot!.querySelector(".empty")).toBeNull();
    expect(el.shadowRoot!.querySelectorAll("uui-table-row").length).toBe(25);
    expect(getPager(el)?.state).toMatchObject({ page: 1, totalItems: 25, totalPages: 1 });
  });

  it("steps back only once when the server keeps reporting rows it does not return", async () => {
    const getDraftOrders = vi
      .spyOn(MerchelloApi, "getDraftOrders")
      .mockResolvedValueOnce(page(createDrafts(25), 1, 60, 3))
      .mockResolvedValue(page([], 3, 30, 2));

    const el = await mount();
    goToPage(el, 3);
    await settle(el);

    expect(getDraftOrders.mock.calls.map(([params]: [DraftOrdersQuery?]) => params?.page)).toEqual([1, 3, 2]);
    expect(el.shadowRoot!.querySelector("uui-loader-bar")).toBeNull();
    expect(el.shadowRoot!.querySelector(".empty")).not.toBeNull();
  });

  it("keeps the genuine empty state when no rows exist at all", async () => {
    const getDraftOrders = vi.spyOn(MerchelloApi, "getDraftOrders").mockResolvedValue(page([], 1, 0, 0));

    const el = await mount();

    expect(getDraftOrders).toHaveBeenCalledTimes(1);
    expect(el.shadowRoot!.querySelector(".empty")).not.toBeNull();
  });
});
