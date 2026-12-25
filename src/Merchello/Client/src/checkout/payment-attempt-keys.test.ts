import { beforeEach, describe, expect, it } from "vitest";
import type { ChargeResult } from "./types/payment-adapter.types.js";
import { runCharge } from "./utils/charge-result.js";
import { PaymentAttempts } from "./utils/payment-attempts.js";

const ORDER = "card|order-1";

async function pay(answer: ChargeResult, returnUrl?: string): Promise<string> {
  const attempts = new PaymentAttempts(); // As after a reload
  const key = attempts.getKey(ORDER);
  await runCharge(() => Promise.resolve(answer), attempts.track(ORDER, key, returnUrl));
  return key;
}

describe("the key of a payment", () => {
  beforeEach(() => sessionStorage.clear());

  it("stays when the gateway throttled the retry of an unconfirmed payment", async () => {
    const first = await pay({ success: false, status: "unconfirmed" });
    expect(await pay({ success: false, errorMessage: "Try again later." })).toBe(first);
    expect(await pay({ success: false, errorMessage: "Try again later.", isPaymentAttemptOver: false })).toBe(first);

    expect(await pay({ success: true })).toBe(first);
  });

  it("does not stay for ever when the payment stays pending", async () => {
    const first = await pay({ success: true, status: "pending" });
    const keys = [];
    for (let i = 0; i < 4; i++) {
      new PaymentAttempts().onPayAnotherWay();
      keys.push(await pay({ success: true, status: "pending" }));
    }

    expect(keys.some((key) => key !== first)).toBe(true);
  });

  it("is dropped once the server says that the payment is over", async () => {
    const first = await pay({ success: false, status: "unconfirmed" });
    expect(await pay({ success: false, errorMessage: "Declined.", isPaymentAttemptOver: true })).toBe(first);

    expect(await pay({ success: true })).not.toBe(first);
  });

  it("is dropped in the same way when the server answers with status 400", async () => {
    const first = await pay({ success: false, status: "unconfirmed" });
    expect(await pay({ success: false, httpStatus: 400, isPaymentAttemptOver: false })).toBe(first);
    expect(await pay({ success: false, httpStatus: 400, isPaymentAttemptOver: true })).toBe(first);

    expect(await pay({ success: true })).not.toBe(first);
  });

  it("stays after a plain failure of the first request when the server does not say that the payment is over", async () => {
    const first = await pay({ success: false, errorMessage: "Something went wrong.", isPaymentAttemptOver: false });

    expect(await pay({ success: true })).toBe(first);
  });

  it("is dropped when the server no longer lists it, and kept when it does", async () => {
    const first = await pay({ success: true, status: "pending" });
    new PaymentAttempts().keepOnly([first]);
    expect(new PaymentAttempts().getKey(ORDER)).toBe(first);

    new PaymentAttempts().keepOnly([]);
    expect(new PaymentAttempts().getKey(ORDER)).not.toBe(first);
  });

  it("follows the server when the shopper pays another way", async () => {
    const first = await pay({ success: false, status: "unconfirmed" });
    new PaymentAttempts().onPayAnotherWay([first]);
    expect(new PaymentAttempts().getKey(ORDER)).toBe(first);

    new PaymentAttempts().onPayAnotherWay([]);
    expect(new PaymentAttempts().getKey(ORDER)).not.toBe(first);
  });

  it("leaves the way to the finished order when it is dropped", async () => {
    await pay({ success: false, status: "unconfirmed" }, "/checkout/return?invoiceId=1");
    new PaymentAttempts().keepOnly([]);

    expect(new PaymentAttempts().takeReturnUrl()).toBe("/checkout/return?invoiceId=1");
  });
});
