import { describe, expect, it } from "vitest";
import { MarketingOptInLevel } from "@customers/types/customer.types.js";
import {
  formatMarketingConsentSource,
  getMarketingStatusMeta,
  isConfirmedMarketingOptIn,
  isPendingMarketingConfirmation,
} from "@customers/utils/marketing-consent.utils.js";

describe("marketing-consent.utils", () => {
  it("formats all known snake_case backend marketing consent sources into localized labels", () => {
    expect(formatMarketingConsentSource(undefined, "checkout")).toBe("Checkout");
    expect(formatMarketingConsentSource(undefined, "checkout_express")).toBe("Express checkout");
    expect(formatMarketingConsentSource(undefined, "express_checkout")).toBe("Express checkout");
    expect(formatMarketingConsentSource(undefined, "account_portal")).toBe("Account portal");
    expect(formatMarketingConsentSource(undefined, "double_opt_in_confirmation")).toBe("Double opt-in confirmation");
    expect(formatMarketingConsentSource(undefined, "abandoned_checkout_unsubscribe")).toBe("Abandoned basket unsubscribe");
    expect(formatMarketingConsentSource(undefined, "backoffice")).toBe("Backoffice");
    expect(formatMarketingConsentSource(undefined, "backoffice_create")).toBe("Backoffice (created)");
    expect(formatMarketingConsentSource(undefined, "data_sync")).toBe("Data import");
    expect(formatMarketingConsentSource(undefined, "ucp")).toBe("UCP protocol");
    expect(formatMarketingConsentSource(undefined, "customer_merge")).toBe("Customer merge");
    expect(formatMarketingConsentSource(undefined, "gdpr_erasure")).toBe("GDPR erasure");
    expect(formatMarketingConsentSource(undefined, "api")).toBe("API");
  });

  it("gracefully humanizes unknown custom sources and returns null for empty input", () => {
    expect(formatMarketingConsentSource(undefined, null)).toBeNull();
    expect(formatMarketingConsentSource(undefined, "   ")).toBeNull();
    expect(formatMarketingConsentSource(undefined, "pos_kiosk_signup")).toBe("Pos kiosk signup");
  });

  it("maps customer marketing status to semantic badge variants", () => {
    expect(
      getMarketingStatusMeta(undefined, {
        acceptsMarketing: true,
        marketingOptInLevel: MarketingOptInLevel.ConfirmedOptIn,
      }),
    ).toEqual({ variant: "confirmed", label: "Confirmed opt-in" });

    expect(
      getMarketingStatusMeta(undefined, {
        acceptsMarketing: true,
        marketingOptInLevel: MarketingOptInLevel.SingleOptIn,
      }),
    ).toEqual({ variant: "single", label: "Single opt-in" });

    expect(
      getMarketingStatusMeta(undefined, {
        acceptsMarketing: false,
        marketingOptInLevel: MarketingOptInLevel.PendingConfirmation,
      }),
    ).toEqual({ variant: "pending", label: "Pending confirmation" });

    expect(
      getMarketingStatusMeta(undefined, {
        acceptsMarketing: false,
        marketingOptInLevel: MarketingOptInLevel.Unknown,
      }),
    ).toEqual({ variant: "unsubscribed", label: "Not subscribed" });
  });

  it("handles both numeric and string enum values for opt-in helpers", () => {
    expect(isPendingMarketingConfirmation(30)).toBe(true);
    expect(isPendingMarketingConfirmation("PendingConfirmation")).toBe(true);
    expect(isPendingMarketingConfirmation(20)).toBe(false);

    expect(isConfirmedMarketingOptIn(20)).toBe(true);
    expect(isConfirmedMarketingOptIn("ConfirmedOptIn")).toBe(true);
    expect(isConfirmedMarketingOptIn(10)).toBe(false);
  });
});
