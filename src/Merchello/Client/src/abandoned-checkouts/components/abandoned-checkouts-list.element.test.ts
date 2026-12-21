import { beforeEach, describe, expect, it, vi } from "vitest";

const {
  getAbandonedCheckouts,
  getAbandonedCheckoutStats,
  getRecoveryLink,
  regenerateRecoveryLink,
  resendRecoveryEmail,
} = vi.hoisted(() => ({
  getAbandonedCheckouts: vi.fn(),
  getAbandonedCheckoutStats: vi.fn(),
  getRecoveryLink: vi.fn(),
  regenerateRecoveryLink: vi.fn(),
  resendRecoveryEmail: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@abandoned-checkouts/modals/abandoned-checkout-detail-modal.token.js", () => ({
  MERCHELLO_ABANDONED_CHECKOUT_DETAIL_MODAL: Symbol("modal"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getAbandonedCheckouts,
    getAbandonedCheckoutStats,
    getRecoveryLink,
    regenerateRecoveryLink,
    resendRecoveryEmail,
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({ defaultPaginationPageSize: 25 }),
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getEmailsListHref: () => "section/merchello/workspace/merchello-emails/edit/emails",
  getStoreSettingsHref: () => "section/merchello/workspace/merchello-root/edit/root",
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  MERCHELLO_STORE_CHANGED_EVENT: "merchello:store-changed",
}));

vi.mock("@shared/components/pagination.element.js", () => ({}));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));

import { MerchelloAbandonedCheckoutsListElement } from "@abandoned-checkouts/components/abandoned-checkouts-list.element.js";
import type { AbandonedCheckoutListItemDto } from "@abandoned-checkouts/types/abandoned-checkout.types.js";

function createCheckout(overrides: Partial<AbandonedCheckoutListItemDto> = {}): AbandonedCheckoutListItemDto {
  return {
    id: "chk-1",
    customerEmail: "buyer@example.com",
    customerName: "Alex Buyer",
    basketTotal: 75,
    formattedTotal: "$75.00",
    itemCount: 2,
    status: "Abandoned",
    statusDisplay: "Abandoned",
    statusCssClass: "badge-warning",
    lastActivityUtc: "2026-12-08T10:00:00Z",
    dateAbandoned: "2026-12-08T11:00:00Z",
    recoveryEmailsSent: 1,
    maxRecoveryEmails: 2,
    currencyCode: "USD",
    acceptsMarketing: true,
    isUnsubscribed: false,
    dateUnsubscribedUtc: null,
    ...overrides,
  };
}

describe("abandoned checkouts list element", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getAbandonedCheckouts.mockResolvedValue({ data: { items: [], totalItems: 0, totalPages: 0 } });
    getAbandonedCheckoutStats.mockResolvedValue({
      data: {
        totalAbandoned: 5,
        totalRecovered: 2,
        totalConverted: 1,
        recoveryRate: 40,
        conversionRate: 20,
        totalValueAbandoned: 500,
        totalValueRecovered: 100,
        formattedValueAbandoned: "$500.00",
        formattedValueRecovered: "$100.00",
        maxRecoveryEmails: 2,
        isEnabled: true,
        hasEnabledRecoveryEmails: true,
      },
    });
  });

  it("copies existing recovery link via read-only GET without rotating token", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, "clipboard", {
      value: { writeText },
      configurable: true,
    });

    getRecoveryLink.mockResolvedValueOnce({ data: { recoveryLink: "https://store.test/checkout/recover/tok-123" } });

    const element = new MerchelloAbandonedCheckoutsListElement();
    element.connectedCallback();
    await (element as unknown as { _handleCopyLink: (c: AbandonedCheckoutListItemDto) => Promise<void> })._handleCopyLink(
      createCheckout(),
    );

    expect(getRecoveryLink).toHaveBeenCalledWith("chk-1");
    expect(regenerateRecoveryLink).not.toHaveBeenCalled();
    expect(writeText).toHaveBeenCalledWith("https://store.test/checkout/recover/tok-123");
  });

  it("respects live maxRecoveryEmails and unsubscribed flag when evaluating resend eligibility", () => {
    const element = new MerchelloAbandonedCheckoutsListElement();
    const canResend = (c: AbandonedCheckoutListItemDto) =>
      (element as unknown as { _canResend: (x: AbandonedCheckoutListItemDto) => boolean })._canResend(c);

    expect(canResend(createCheckout({ recoveryEmailsSent: 1, maxRecoveryEmails: 2 }))).toBe(true);
    expect(canResend(createCheckout({ recoveryEmailsSent: 2, maxRecoveryEmails: 2 }))).toBe(false);
    expect(canResend(createCheckout({ recoveryEmailsSent: 0, maxRecoveryEmails: 3, isUnsubscribed: true }))).toBe(false);
    expect(canResend(createCheckout({ status: "Expired" }))).toBe(false);
  });

  it("allows copying recovery links for both Abandoned and Recovered checkouts", () => {
    const element = new MerchelloAbandonedCheckoutsListElement();
    const canCopyLink = (c: AbandonedCheckoutListItemDto) =>
      (element as unknown as { _canCopyLink: (x: AbandonedCheckoutListItemDto) => boolean })._canCopyLink(c);

    expect(canCopyLink(createCheckout({ status: "Abandoned" }))).toBe(true);
    expect(canCopyLink(createCheckout({ status: "Recovered" }))).toBe(true);
    expect(canCopyLink(createCheckout({ status: "Converted" }))).toBe(false);
    expect(canCopyLink(createCheckout({ status: "Expired" }))).toBe(false);
  });
});
