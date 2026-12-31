import { beforeEach, describe, expect, it, vi } from "vitest";
import type { PriceListDto } from "@markets/types/market.types.js";

const { open, modalManagerToken } = vi.hoisted(() => ({ open: vi.fn(), modalManagerToken: Symbol("modal") }));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, callback: (context: unknown) => void): void {
        if (token === modalManagerToken) callback({ open });
      }
      observe(): void {}
    },
}));
vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("confirm"),
  UMB_MODAL_MANAGER_CONTEXT: modalManagerToken,
  UmbModalToken: class {},
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

import { MerchelloMarketsListElement } from "@markets/components/markets-list.element.js";

interface Access {
  _entryPrice: string;
  _entryCurrency: string;
  _entryProductName: string;
  _changeEntryCurrency(currencyCode: string): void;
  _clearSelectedEntryProduct(): void;
  _pickEntryProduct(priceList: PriceListDto): Promise<void>;
}

// The store of these tests sells in pounds (vitest.setup.ts).
describe("price offered for a product in a price list", () => {
  beforeEach(() => {
    open.mockReset();
    open.mockReturnValue({ onSubmit: async () => ({ selections: [{ productId: "p1", name: "Hoodie", price: 60 }] }) });
  });

  const pick = async (listCurrency: string, entryCurrency = ""): Promise<Access> => {
    const list = new MerchelloMarketsListElement() as unknown as Access;
    list._entryCurrency = entryCurrency;
    await list._pickEntryProduct({ id: "pl", currencyCode: listCurrency } as PriceListDto);
    expect(list._entryProductName).toBe("Hoodie");
    return list;
  };

  it("is the store price when the price list has the store currency", async () => {
    expect((await pick("GBP"))._entryPrice).toBe("60");
  });

  it("stays empty for another currency", async () => {
    expect((await pick("EUR"))._entryPrice).toBe("");
    expect((await pick("GBP", "EUR"))._entryPrice).toBe("");
  });

  it("goes when staff choose another currency, but a price they typed stays", async () => {
    const list = await pick("GBP");
    list._changeEntryCurrency("EUR");
    expect(list._entryPrice).toBe("");

    list._entryPrice = "69.95";
    list._changeEntryCurrency("USD");
    expect(list._entryPrice).toBe("69.95");
  });

  it("goes when staff open the entries of another list, but a price they typed stays", async () => {
    const list = await pick("GBP");
    list._clearSelectedEntryProduct();
    expect(list._entryPrice).toBe("");

    list._entryPrice = "69.95";
    list._clearSelectedEntryProduct();
    expect(list._entryPrice).toBe("69.95");
  });

  it("follows the product, but a price they typed stays", async () => {
    const list = await pick("GBP");
    const choose = async (price?: number): Promise<void> => {
      open.mockReturnValue({ onSubmit: async () => ({ selections: [{ productId: "p2", name: "Cap", price }] }) });
      await list._pickEntryProduct({ id: "pl", currencyCode: "GBP" } as PriceListDto);
    };
    await choose(25);
    expect(list._entryPrice).toBe("25");
    await choose();
    expect(list._entryPrice).toBe("");

    list._entryPrice = "19.95";
    await choose(25);
    expect(list._entryPrice).toBe("19.95");
  });

  it("shows the store prices in the product window as store currency", async () => {
    await pick("EUR");
    expect(open.mock.calls[0][2].data.config).toMatchObject({ currencyCode: "GBP", currencySymbol: "£" });
  });
});
