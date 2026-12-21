import { describe, expect, it } from "vitest";
import { formatDisputeReason, formatDisputeStatus } from "@orders/utils/dispute-labels.utils.js";

describe("dispute-labels.utils (P2-06)", () => {
  it("formats gateway dispute statuses into merchant-friendly localized labels", () => {
    expect(formatDisputeStatus(undefined, null)).toBe("open");
    expect(formatDisputeStatus(undefined, "won")).toBe("Won");
    expect(formatDisputeStatus(undefined, "lost")).toBe("Lost");
    expect(formatDisputeStatus(undefined, "resolved_unknown")).toBe("Resolved (review required)");
    expect(formatDisputeStatus(undefined, "warning_needs_response")).toBe("Warning — needs response");
    expect(formatDisputeStatus(undefined, "under_review")).toBe("Under review");
    expect(formatDisputeStatus(undefined, "auto_accepted")).toBe("Accepted");
    expect(formatDisputeStatus(undefined, "custom_review_stage")).toBe("Custom review stage");
  });

  it("formats gateway dispute reasons across Stripe, PayPal, and Braintree codes", () => {
    expect(formatDisputeReason(undefined, "")).toBeNull();
    expect(formatDisputeReason(undefined, "fraudulent")).toBe("Fraudulent");
    expect(formatDisputeReason(undefined, "product_not_received")).toBe("Product not received");
    expect(formatDisputeReason(undefined, "MERCHANDISE_OR_SERVICE_NOT_RECEIVED")).toBe("Product not received");
    expect(formatDisputeReason(undefined, "MERCHANDISE_OR_SERVICE_NOT_AS_DESCRIBED")).toBe("Product unacceptable");
    expect(formatDisputeReason(undefined, "subscription_canceled")).toBe("Subscription cancelled");
    expect(formatDisputeReason(undefined, "credit_not_processed")).toBe("Credit not processed");
    expect(formatDisputeReason(undefined, "bank_cannot_process")).toBe("Bank cannot process");
  });
});
