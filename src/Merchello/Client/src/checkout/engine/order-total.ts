import type { CheckoutBasketDto } from "../types/checkout.types.js";

/** The total on the page. Goes to the server with every payment, which never charges another one. */
export interface OrderTotalShown {
  orderTotalShown: number;
  orderCurrencyShown: string;
}

export interface OrderTotalRefusal {
  orderTotal?: number | null;
  orderCurrency?: string | null;
  formattedTotal?: string | null;
}

export interface OrderTotalCorrection {
  basketTotal: number;
  basketCurrency: string;
  total: number;
  currency: string;
  formattedTotal: string;
}

export function getOrderTotalShown(basket: CheckoutBasketDto): OrderTotalShown {
  return { orderTotalShown: basket.displayTotal, orderCurrencyShown: getCurrency(basket) };
}

/**
 * The server refused a payment and named the total of the order. The basket normally has that total once it is loaded
 * again. When it does not, the page shows the order's total for this basket, or paying again would be refused forever.
 */
export function getOrderTotalCorrection(
  basket: CheckoutBasketDto,
  refusal: OrderTotalRefusal,
): OrderTotalCorrection | null {
  const { orderTotal: total, formattedTotal } = refusal;
  const basketCurrency = getCurrency(basket);
  const currency = refusal.orderCurrency || basketCurrency;
  if (typeof total !== "number" || !formattedTotal || (total === basket.displayTotal && currency === basketCurrency)) {
    return null;
  }
  return { basketTotal: basket.displayTotal, basketCurrency, total, currency, formattedTotal };
}

/** The basket as the page must show it. Another total means that the basket changed, and then nothing is corrected. */
export function correctOrderTotal(basket: CheckoutBasketDto, correction: OrderTotalCorrection | null): CheckoutBasketDto {
  return correction && basket.displayTotal === correction.basketTotal && getCurrency(basket) === correction.basketCurrency
    ? {
        ...basket,
        displayTotal: correction.total,
        formattedDisplayTotal: correction.formattedTotal,
        displayCurrencyCode: correction.currency,
      }
    : basket;
}

/** Gift cards pay a fixed part, so what is left to pay changes with the order's total. */
export function correctAmountLeft(left: number, basket: CheckoutBasketDto, correction: OrderTotalCorrection | null): number {
  return correction && left > 0 && basket.displayTotal === correction.total && correction.currency === correction.basketCurrency
    ? Math.max(0, Math.round((left + correction.total - correction.basketTotal) * 10_000) / 10_000)
    : left;
}

function getCurrency(basket: CheckoutBasketDto): string {
  return basket.displayCurrencyCode || basket.currency;
}
