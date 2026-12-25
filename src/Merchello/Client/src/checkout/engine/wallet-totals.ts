import { getCurrencyDecimalPlaces } from "../utils/formatting.js";
import type { ExpressCheckoutConfigDto, ExpressQuoteRequestDto, ExpressQuoteResponseDto } from "../types/checkout.types.js";
import type { ExpressRefusal } from "../types/payment-adapter.types.js";

interface KnownTotal {
  total: number;
  currency: string;
  /** What the page asked for at that time. Another amount means another order. */
  pageTotal: number;
}

/**
 * What an express wallet must show: the amount that the server charges. An order is converted per line and the page as a
 * whole, so in another currency they can differ by a few cents.
 */
export class WalletTotals {
  private _charged: KnownTotal | null = null;
  private _refused: (KnownTotal & { place: string | null }) | null = null;
  private _lastPlace: string | null = null;
  private _askedFor = "";

  /** Keeps the amount that the server works out for the order on the page. */
  public remember(config: ExpressCheckoutConfigDto, pageTotal: number): void {
    this._charged = { total: config.amount, currency: normalize(config.currency), pageTotal };
  }

  /** The amount for a wallet that opens now, or the total of the page while the server's amount is not known. */
  public get(pageTotal: number, currency: string): number {
    const charged = isFor(this._charged, pageTotal, currency) && this._charged.total > 0 ? this._charged.total : pageTotal;
    return isFor(this._refused, pageTotal, currency) ? Math.max(charged, this._refused.total) : charged;
  }

  /** Whether the server must still say what it charges for this order. True only once for each order. */
  public mustAsk(pageTotal: number, currency: string): boolean {
    const key = `${currency}:${pageTotal}`;
    if (this._askedFor === key || isFor(this._charged, pageTotal, currency)) {
      return false;
    }
    this._askedFor = key;
    return true;
  }

  /** Keeps the new total of an order that cost more than the wallet showed, so that the wallet shows it next time. */
  public refuse({ total, currency }: ExpressRefusal, pageTotal: number): void {
    this._refused = total && currency ? { total, currency: normalize(currency), pageTotal, place: this._lastPlace } : null;
  }

  /**
   * Apple Pay and others only give the street once the shopper approves, and the tax can depend on it. When the order
   * turned out to cost more there, the wallet shows that total for the same place.
   */
  public correct(request: ExpressQuoteRequestDto, quote: ExpressQuoteResponseDto, pageTotal: number): ExpressQuoteResponseDto {
    if (!quote.success || !quote.isShippable) {
      return quote;
    }
    this._lastPlace = [request.countryCode, request.regionCode, request.townCity, quote.selectedSelectionKey].map(normalize).join("|");
    const refused = this._refused;
    if (!isFor(refused, pageTotal, quote.currencyCode) || refused.total <= quote.total || (refused.place ?? this._lastPlace) !== this._lastPlace) {
      return quote;
    }
    const minorUnits = 10 ** getCurrencyDecimalPlaces(refused.currency, quote.decimalPlaces);
    return {
      ...quote,
      total: refused.total,
      totalMinorUnits: Math.round(refused.total * minorUnits),
      tax: Math.round((quote.tax + refused.total - quote.total) * minorUnits) / minorUnits,
    };
  }
}

function normalize(value?: string | null): string {
  return (value ?? "").trim().toUpperCase();
}

function isFor<T extends KnownTotal>(known: T | null, pageTotal: number, currency: string): known is T {
  return known !== null && known.pageTotal === pageTotal && known.currency === normalize(currency);
}
