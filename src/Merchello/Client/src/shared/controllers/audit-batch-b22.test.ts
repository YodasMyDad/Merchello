import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import type { ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";

const umbOpenModalMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: <T extends new (...args: any[]) => HTMLElement>(Base: T) =>
    class extends Base {
      consumeContext(_token: unknown, _cb: unknown): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  class MockUmbModalBaseElement extends LitElement {
    data?: unknown;
    value?: unknown;
    modalContext?: unknown;
    consumeContext(_token: unknown, _cb: unknown): void {}
  }
  return {
    UmbModalBaseElement: MockUmbModalBaseElement,
    UMB_DISCARD_CHANGES_MODAL: "UMB_DISCARD_CHANGES_MODAL",
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: "UMB_CONFIRM_MODAL",
    umbOpenModal: (...args: unknown[]) => umbOpenModalMock(...args),
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

const getHealthChecksMock = vi.fn();
const runHealthCheckMock = vi.fn();
const getCheckoutPaymentPreviewMock = vi.fn();

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getHealthChecks: (...args: unknown[]) => getHealthChecksMock(...args),
    runHealthCheck: (...args: unknown[]) => runHealthCheckMock(...args),
    getCheckoutPaymentPreview: (...args: unknown[]) => getCheckoutPaymentPreviewMock(...args),
  },
}));

vi.mock("@localization/utils/localize.js", () => ({
  localizeTerm: (_host: unknown, _key: string, fallback: string, ...args: unknown[]) => {
    let out = fallback;
    args.forEach((arg, idx) => {
      out = out.replace(`%${idx}%`, String(arg));
    });
    return out;
  },
  localizeStatusLabel: (_host: unknown, _key: string, fallback: string) => fallback,
  getActiveBackofficeLocale: () => "en-US",
}));

vi.mock("@health-checks/components/health-check-card.element.js", () => ({}));
vi.mock("@health-checks/modals/health-check-detail-modal.token.js", () => ({
  MERCHELLO_HEALTH_CHECK_DETAIL_MODAL: "MERCHELLO_HEALTH_CHECK_DETAIL_MODAL",
}));

import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MerchelloHealthChecksDashboardElement } from "@health-checks/components/health-checks-dashboard.element.js";
import { MerchelloCheckoutPaymentPreviewElement } from "@payment-providers/components/checkout-payment-preview.element.js";
import { MerchelloProcessReturnRefundModalElement } from "@returns/modals/process-return-refund-modal.element.js";

function createFakeHost(): ReactiveControllerHost {
  return {
    addController: vi.fn(),
    removeController: vi.fn(),
    requestUpdate: vi.fn(),
    updateComplete: Promise.resolve(true),
  };
}

describe("Audit Batch B22 Frontend Fixes", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  describe("S13-05: MerchelloSaveShortcutController", () => {
    it("allows both synchronous willchangestate events after allowNextNavigation()", async () => {
      const host = createFakeHost();
      const controller = new MerchelloSaveShortcutController(host, {
        onSave: vi.fn(),
        isDirty: () => true,
      });
      controller.hostConnected();

      try {
        controller.allowNextNavigation();

        const firstEvent = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/section/merchello/workspace/orders" },
        });
        const secondEvent = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/section/merchello/workspace/orders" },
        });

        window.dispatchEvent(firstEvent);
        window.dispatchEvent(secondEvent);

        expect(firstEvent.defaultPrevented).toBe(false);
        expect(secondEvent.defaultPrevented).toBe(false);
        expect(umbOpenModalMock).not.toHaveBeenCalled();

        // After microtask flush, a subsequent navigation must be guarded again
        await Promise.resolve();
        umbOpenModalMock.mockRejectedValueOnce(new Error("stay"));
        const laterEvent = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/section/merchello/workspace/products" },
        });
        window.dispatchEvent(laterEvent);
        expect(laterEvent.defaultPrevented).toBe(true);
        expect(umbOpenModalMock).toHaveBeenCalledTimes(1);
      } finally {
        controller.hostDisconnected();
      }
    });

    it("prevents concurrent navigation events while discard prompt is already open", () => {
      const host = createFakeHost();
      let resolveModal!: () => void;
      umbOpenModalMock.mockReturnValue(
        new Promise<void>((resolve) => {
          resolveModal = resolve;
        }),
      );

      const controller = new MerchelloSaveShortcutController(host, {
        onSave: vi.fn(),
        isDirty: () => true,
      });
      controller.hostConnected();

      try {
        const firstEvent = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/target-a" },
        });
        window.dispatchEvent(firstEvent);
        expect(firstEvent.defaultPrevented).toBe(true);
        expect(umbOpenModalMock).toHaveBeenCalledTimes(1);

        const secondEvent = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/target-b" },
        });
        window.dispatchEvent(secondEvent);
        expect(secondEvent.defaultPrevented).toBe(true);
        expect(umbOpenModalMock).toHaveBeenCalledTimes(1);
      } finally {
        resolveModal();
        controller.hostDisconnected();
      }
    });

    it("allows store switcher exit navigation on merchello:store-changed without a second prompt", () => {
      const host = createFakeHost();
      const controller = new MerchelloSaveShortcutController(host, {
        onSave: vi.fn(),
        isDirty: () => true,
      });
      controller.hostConnected();

      try {
        window.dispatchEvent(new CustomEvent(MERCHELLO_STORE_CHANGED_EVENT));

        const ev1 = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/section/merchello/workspace/merchello-customers/edit/customers" },
        });
        const ev2 = new CustomEvent("willchangestate", {
          cancelable: true,
          detail: { url: "/section/merchello/workspace/merchello-customers/edit/customers" },
        });
        window.dispatchEvent(ev1);
        window.dispatchEvent(ev2);

        expect(ev1.defaultPrevented).toBe(false);
        expect(ev2.defaultPrevented).toBe(false);
        expect(umbOpenModalMock).not.toHaveBeenCalled();
      } finally {
        controller.hostDisconnected();
      }
    });
  });

  describe("S13-06: MerchelloHealthChecksDashboardElement", () => {
    it("clears previous store results and discards in-flight Store A responses on store switch", async () => {
      const checksMeta = [
        {
          alias: "store-config",
          name: "Store Configuration",
          description: "Validates store configuration",
          icon: "icon-settings",
          sortOrder: 1,
        },
      ];
      getHealthChecksMock.mockResolvedValue({ data: checksMeta });

      let resolveStoreARun!: (value: unknown) => void;
      runHealthCheckMock.mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            resolveStoreARun = resolve;
          }),
      );

      const el = new MerchelloHealthChecksDashboardElement();
      document.body.appendChild(el);
      await el.updateComplete;
      await Promise.resolve();
      await el.updateComplete;

      // Start running check under Store A (remains in-flight)
      const runPromise = (el as unknown as { _runSingleCheck: (alias: string) => Promise<void> })._runSingleCheck("store-config");
      await el.updateComplete;

      // Switch to Store B before Store A finishes
      window.dispatchEvent(new CustomEvent(MERCHELLO_STORE_CHANGED_EVENT));
      await Promise.resolve();
      await el.updateComplete;

      // Now Store A's stale response arrives with 12 errors
      resolveStoreARun({
        data: {
          alias: "store-config",
          status: "error",
          summary: "Store A stale errors",
          affectedCount: 12,
        },
      });
      await runPromise;
      await Promise.resolve();
      await el.updateComplete;

      const checks = (el as unknown as { _checks: Array<{ result: unknown; isRunning: boolean }> })._checks;
      expect(checks.length).toBe(1);
      expect(checks[0].result).toBeNull();
      expect(checks[0].isRunning).toBe(false);
    });
  });

  describe("S13-08: MerchelloCheckoutPaymentPreviewElement", () => {
    it("renders non-SVG method.iconHtml safely via sanitizeIconHtml while stripping scripts/style", async () => {
      getCheckoutPaymentPreviewMock.mockResolvedValue({
        data: {
          expressMethods: [],
          standardMethods: [
            {
              providerAlias: "custom",
              methodAlias: "custom-img",
              displayName: "Custom Icon Pay",
              iconHtml: '<span class="custom-badge"><style>body{display:none}</style><img src="https://cdn.example/logo.png" onerror="alert(1)" /></span>',
              supportedRegions: [],
            },
          ],
          redirectMethods: [],
          hiddenMethods: [],
        },
      });

      const el = new MerchelloCheckoutPaymentPreviewElement();
      el.autoLoad = true;
      document.body.appendChild(el);
      await el.updateComplete;
      await Promise.resolve();
      await el.updateComplete;

      const iconContainer = el.shadowRoot?.querySelector(".method-icon-svg");
      expect(iconContainer).not.toBeNull();
      expect(iconContainer?.innerHTML).toContain("<img");
      expect(iconContainer?.innerHTML).toContain("https://cdn.example/logo.png");
      expect(iconContainer?.innerHTML).not.toContain("<style");
      expect(iconContainer?.innerHTML).not.toContain("onerror");
    });
  });

  describe("S13-01: MerchelloProcessReturnRefundModalElement FX estimate", () => {
    it("multiplies presentment netAmount by pricingExchangeRate for GBP->USD and JPY->USD", async () => {
      const el = new MerchelloProcessReturnRefundModalElement();
      el.data = {
        returnData: {
          id: "ret-1",
          rmaNumber: "RMA-001",
          invoiceId: "inv-1",
          invoiceNumber: "INV-001",
          currencyCode: "GBP",
          currencySymbol: "£",
          storeCurrencyCode: "USD",
          storeCurrencySymbol: "$",
          pricingExchangeRate: 1.25,
          refundablePayments: [],
          customerStoreCreditCards: [],
          lineItems: [{ id: "li-1", refundAmount: 100 }],
        },
      } as unknown as MerchelloProcessReturnRefundModalElement["data"];

      document.body.appendChild(el);
      await el.updateComplete;

      const gbpText = el.shadowRoot?.textContent ?? "";
      expect(gbpText).toContain("125.00");
      expect(gbpText).not.toContain("80.00");

      // Re-mount for JPY (1 JPY = 0.0067 USD -> ¥10,000 = $67.00, NOT $1,492,537.31)
      el.remove();
      const jpyEl = new MerchelloProcessReturnRefundModalElement();
      jpyEl.data = {
        returnData: {
          id: "ret-2",
          rmaNumber: "RMA-002",
          invoiceId: "inv-2",
          invoiceNumber: "INV-002",
          currencyCode: "JPY",
          currencySymbol: "¥",
          storeCurrencyCode: "USD",
          storeCurrencySymbol: "$",
          pricingExchangeRate: 0.0067,
          refundablePayments: [],
          customerStoreCreditCards: [],
          lineItems: [{ id: "li-2", refundAmount: 10000 }],
        },
      } as unknown as MerchelloProcessReturnRefundModalElement["data"];
      document.body.appendChild(jpyEl);
      await jpyEl.updateComplete;

      const jpyText = jpyEl.shadowRoot?.textContent ?? "";
      expect(jpyText).toContain("67.00");
      expect(jpyText).not.toContain("1,492,537");
    });
  });
});
