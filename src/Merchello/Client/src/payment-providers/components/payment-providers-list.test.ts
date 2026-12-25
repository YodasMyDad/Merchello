import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

type Row = { id: string; providerAlias: string; displayName: string; isEnabled: boolean; inheritsGlobal: boolean };

const { api, sorter } = vi.hoisted(() => ({
  api: {
    getAvailablePaymentProviders: vi.fn(),
    getPaymentProviders: vi.fn(),
    reorderPaymentProviders: vi.fn(),
  },
  sorter: { drop: undefined as ((model: unknown[]) => void) | undefined },
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/sorter", () => ({
  UmbSorterController: class {
    constructor(_host: unknown, config: { onChange: (args: { model: unknown[] }) => void }) {
      sorter.drop = (model) => config.onChange({ model });
    }
    setModel(): void {}
  },
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));

import "./payment-providers-list.element.js";

const createRow = (id: string, providerAlias: string, inheritsGlobal: boolean): Row => ({
  id,
  providerAlias,
  displayName: providerAlias,
  isEnabled: true,
  inheritsGlobal,
});

describe("payment providers list in a store", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    api.getAvailablePaymentProviders.mockReset().mockResolvedValue({ data: [] });
    api.getPaymentProviders.mockReset();
    api.reorderPaymentProviders.mockReset().mockResolvedValue({});
  });

  afterEach(() => {
    document.body.replaceChildren();
    vi.useRealTimers();
  });

  const openAndReorder = async (rows: Row[]): Promise<void> => {
    api.getPaymentProviders.mockResolvedValue({ data: rows });
    document.body.append(document.createElement("merchello-payment-providers-list"));
    await vi.advanceTimersByTimeAsync(0);
    sorter.drop?.([...rows].reverse());
    await vi.advanceTimersByTimeAsync(250);
  };

  it("loads the store's own rows after the order of shared providers was changed", async () => {
    await openAndReorder([createRow("g1", "stripe", true), createRow("g2", "paypal", true)]);

    expect(api.reorderPaymentProviders).toHaveBeenCalledExactlyOnceWith(["g2", "g1"]);
    expect(api.getPaymentProviders).toHaveBeenCalledTimes(2);
  });

  it("does not load again when the rows keep their ids", async () => {
    await openAndReorder([createRow("s1", "stripe", false), createRow("s2", "paypal", false)]);

    expect(api.reorderPaymentProviders).toHaveBeenCalledOnce();
    expect(api.getPaymentProviders).toHaveBeenCalledOnce();
  });
});
