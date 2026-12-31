import type { SubscriptionRenewalPriceChangeDto } from "@subscriptions/types/subscription.types.js";

/** A refused change that would make each renewal cost more. It is saved once the new total is confirmed. */
export class RenewalPriceChangeError extends Error {
  readonly priceChange: SubscriptionRenewalPriceChangeDto;

  constructor(priceChange: SubscriptionRenewalPriceChangeDto) {
    super(priceChange.error);
    this.name = "RenewalPriceChangeError";
    this.priceChange = priceChange;
  }
}
