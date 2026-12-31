import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getCustomerPrivacySummaryMock = vi.fn();
const eraseCustomerMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
    },
  };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getCustomerPrivacySummary: (...args: unknown[]) => getCustomerPrivacySummaryMock(...args),
    eraseCustomer: (...args: unknown[]) => eraseCustomerMock(...args),
  },
}));

import type { CustomerPrivacySummaryDto } from "@customers/types/customer.types.js";
import { MerchelloCustomerEraseModalElement } from "@customers/modals/customer-erase-modal.element.js";

function createSummary(overrides: Partial<CustomerPrivacySummaryDto> = {}): CustomerPrivacySummaryDto {
  return {
    customerId: "cust-1",
    email: "alice@example.com",
    fullName: "Alice Smith",
    isAnonymized: false,
    dateAnonymizedUtc: null,
    anonymizedBy: null,
    invoiceCount: 2,
    openOrderCount: 0,
    openOrderInvoiceNumbers: [],
    addressCount: 1,
    savedPaymentMethodCount: 1,
    segmentMembershipCount: 1,
    basketCount: 0,
    abandonedCheckoutCount: 0,
    downloadLinkCount: 0,
    returnCount: 0,
    subscriptionCount: 0,
    activeSubscriptionCount: 0,
    giftCardCount: 0,
    activeBalanceGiftCardCount: 0,
    discountUsageCount: 0,
    outboundCommunicationCount: 1,
    hasLinkedMember: false,
    linkedMemberKey: null,
    linkedMember: null,
    canHardDelete: false,
    hardDeleteBlockers: ["Customer has 2 existing invoice(s)."],
    canErase: true,
    erasureBlockers: [],
    ...overrides,
  };
}

describe("customer erase modal", () => {
  beforeEach(() => {
    getCustomerPrivacySummaryMock.mockReset();
    eraseCustomerMock.mockReset();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("blocks erase button until reason and exact customer email are entered", async () => {
    getCustomerPrivacySummaryMock.mockResolvedValue({ data: createSummary() });

    const el = new MerchelloCustomerEraseModalElement();
    el.data = {
      customer: {
        id: "cust-1",
        email: "alice@example.com",
        firstName: "Alice",
        lastName: "Smith",
        phone: null,
        notes: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 2,
        tags: [],
        isFlagged: false,
        acceptsMarketing: false,
        hasAccountTerms: false,
        paymentTermsDays: null,
        creditLimit: null,
      },
    };
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const getEraseBtn = () =>
      el.shadowRoot?.querySelector<HTMLButtonElement>('uui-button[color="danger"]');

    expect(getEraseBtn()).not.toBeNull();
    expect(getEraseBtn()?.hasAttribute("disabled")).toBe(true);

    const reasonEl = el.shadowRoot?.querySelector<HTMLTextAreaElement>("#erase-reason");
    const emailEl = el.shadowRoot?.querySelector<HTMLInputElement>("#erase-confirm-email");
    expect(reasonEl).not.toBeNull();
    expect(emailEl).not.toBeNull();

    reasonEl!.value = "GDPR request #42";
    reasonEl!.dispatchEvent(new Event("input"));
    emailEl!.value = "wrong@example.com";
    emailEl!.dispatchEvent(new Event("input"));
    await el.updateComplete;
    expect(getEraseBtn()?.hasAttribute("disabled")).toBe(true);

    emailEl!.value = "ALICE@example.com";
    emailEl!.dispatchEvent(new Event("input"));
    await el.updateComplete;
    expect(getEraseBtn()?.hasAttribute("disabled")).toBe(false);
  });

  it("asks for the override when a payment has no answer yet, also without an open order", async () => {
    getCustomerPrivacySummaryMock.mockResolvedValue({
      data: createSummary({ openOrderCount: 0, openOrderInvoiceNumbers: [], unansweredPaymentInvoiceNumbers: ["INV-7"] }),
    });
    const el = new MerchelloCustomerEraseModalElement();
    el.data = { customer: { id: "cust-1", email: "alice@example.com" } } as never;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    const internals = el as unknown as { _reason: string; _confirmationEmail: string; _canExecuteErase: boolean };
    internals._reason = "GDPR request";
    internals._confirmationEmail = "alice@example.com";

    expect(el.shadowRoot?.textContent).toContain("INV-7");
    expect(internals._canExecuteErase).toBe(false);

    const checkbox = el.shadowRoot!.querySelector("#erase-allow-unanswered-payments") as unknown as HTMLInputElement;
    checkbox.checked = true;
    checkbox.dispatchEvent(new Event("change"));

    expect(internals._canExecuteErase).toBe(true);
  });

  it("blocks erasure when active subscriptions exist", async () => {
    getCustomerPrivacySummaryMock.mockResolvedValue({
      data: createSummary({
        activeSubscriptionCount: 1,
        canErase: false,
        erasureBlockers: ["Customer has 1 active subscription(s)."],
      }),
    });

    const el = new MerchelloCustomerEraseModalElement();
    el.data = {
      customer: {
        id: "cust-1",
        email: "alice@example.com",
        firstName: "Alice",
        lastName: "Smith",
        phone: null,
        notes: null,
        taxExempt: false,
        taxExemptionNumber: null,
        memberKey: null,
        dateCreated: "2026-01-01T00:00:00Z",
        orderCount: 1,
        tags: [],
        isFlagged: false,
        acceptsMarketing: false,
        hasAccountTerms: false,
        paymentTermsDays: null,
        creditLimit: null,
      },
    };
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("Erasure blocked");
    const eraseBtn = el.shadowRoot?.querySelector<HTMLButtonElement>('uui-button[color="danger"]');
    expect(eraseBtn).not.toBeNull();
    expect(eraseBtn?.hasAttribute("disabled")).toBe(true);
  });
});
