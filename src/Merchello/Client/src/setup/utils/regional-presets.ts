export interface RegionalStorePreset {
  currencyCode: string;
  displayPricesIncTax: boolean;
  taxGroupName: string;
  taxRate: number;
  isShippingTaxable: boolean;
  standardShippingCost: number;
  expressShippingCost: number;
  taxHint: string;
}

const REGIONAL_PRESETS: Record<string, RegionalStorePreset> = {
  GB: {
    currencyCode: "GBP",
    displayPricesIncTax: true,
    taxGroupName: "UK VAT",
    taxRate: 20,
    isShippingTaxable: true,
    standardShippingCost: 4.99,
    expressShippingCost: 9.99,
    taxHint: "Standard UK VAT is 20% and storefront prices are typically shown including VAT.",
  },
  US: {
    currencyCode: "USD",
    displayPricesIncTax: false,
    taxGroupName: "Standard Sales Tax",
    taxRate: 0,
    isShippingTaxable: false,
    standardShippingCost: 5.99,
    expressShippingCost: 14.99,
    taxHint: "US sales tax varies by state. Start at 0% and add state rates (or connect Avalara) under Providers > Tax.",
  },
  CA: {
    currencyCode: "CAD",
    displayPricesIncTax: false,
    taxGroupName: "GST / HST",
    taxRate: 5,
    isShippingTaxable: true,
    standardShippingCost: 7.99,
    expressShippingCost: 16.99,
    taxHint: "Federal GST is 5%. Add provincial HST/PST rates anytime under Providers > Tax.",
  },
  AU: {
    currencyCode: "AUD",
    displayPricesIncTax: true,
    taxGroupName: "Australian GST",
    taxRate: 10,
    isShippingTaxable: true,
    standardShippingCost: 9.95,
    expressShippingCost: 14.95,
    taxHint: "Australian GST is 10% and consumer prices are normally displayed tax-inclusive.",
  },
  NZ: {
    currencyCode: "NZD",
    displayPricesIncTax: true,
    taxGroupName: "NZ GST",
    taxRate: 15,
    isShippingTaxable: true,
    standardShippingCost: 7.5,
    expressShippingCost: 14.5,
    taxHint: "New Zealand GST is 15% and storefront prices are typically displayed tax-inclusive.",
  },
  IE: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "Standard VAT",
    taxRate: 23,
    isShippingTaxable: true,
    standardShippingCost: 5.99,
    expressShippingCost: 12.99,
    taxHint: "Standard Irish VAT is 23% with tax-inclusive pricing.",
  },
  DE: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "MwSt (Standard VAT)",
    taxRate: 19,
    isShippingTaxable: true,
    standardShippingCost: 4.99,
    expressShippingCost: 11.99,
    taxHint: "Standard German VAT (MwSt) is 19% with tax-inclusive pricing.",
  },
  FR: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "TVA (Standard VAT)",
    taxRate: 20,
    isShippingTaxable: true,
    standardShippingCost: 5.99,
    expressShippingCost: 12.99,
    taxHint: "Standard French VAT (TVA) is 20% with tax-inclusive pricing.",
  },
  NL: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "BTW (Standard VAT)",
    taxRate: 21,
    isShippingTaxable: true,
    standardShippingCost: 4.95,
    expressShippingCost: 11.95,
    taxHint: "Standard Dutch VAT (BTW) is 21% with tax-inclusive pricing.",
  },
  DK: {
    currencyCode: "DKK",
    displayPricesIncTax: true,
    taxGroupName: "Moms (Standard VAT)",
    taxRate: 25,
    isShippingTaxable: true,
    standardShippingCost: 39,
    expressShippingCost: 79,
    taxHint: "Standard Danish VAT (Moms) is 25% with tax-inclusive pricing.",
  },
  SE: {
    currencyCode: "SEK",
    displayPricesIncTax: true,
    taxGroupName: "Moms (Standard VAT)",
    taxRate: 25,
    isShippingTaxable: true,
    standardShippingCost: 49,
    expressShippingCost: 99,
    taxHint: "Standard Swedish VAT (Moms) is 25% with tax-inclusive pricing.",
  },
  NO: {
    currencyCode: "NOK",
    displayPricesIncTax: true,
    taxGroupName: "MVA (Standard VAT)",
    taxRate: 25,
    isShippingTaxable: true,
    standardShippingCost: 59,
    expressShippingCost: 119,
    taxHint: "Standard Norwegian VAT (MVA) is 25% with tax-inclusive pricing.",
  },
  ES: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "IVA (Standard VAT)",
    taxRate: 21,
    isShippingTaxable: true,
    standardShippingCost: 4.99,
    expressShippingCost: 11.99,
    taxHint: "Standard Spanish VAT (IVA) is 21% with tax-inclusive pricing.",
  },
  IT: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "IVA (Standard VAT)",
    taxRate: 22,
    isShippingTaxable: true,
    standardShippingCost: 5.99,
    expressShippingCost: 12.99,
    taxHint: "Standard Italian VAT (IVA) is 22% with tax-inclusive pricing.",
  },
  BE: {
    currencyCode: "EUR",
    displayPricesIncTax: true,
    taxGroupName: "Standard VAT",
    taxRate: 21,
    isShippingTaxable: true,
    standardShippingCost: 5.95,
    expressShippingCost: 12.95,
    taxHint: "Standard Belgian VAT is 21% with tax-inclusive pricing.",
  },
  CH: {
    currencyCode: "CHF",
    displayPricesIncTax: true,
    taxGroupName: "MWST (Standard VAT)",
    taxRate: 8.1,
    isShippingTaxable: true,
    standardShippingCost: 7,
    expressShippingCost: 15,
    taxHint: "Standard Swiss VAT (MWST) is 8.1% with tax-inclusive pricing.",
  },
  JP: {
    currencyCode: "JPY",
    displayPricesIncTax: true,
    taxGroupName: "Consumption Tax",
    taxRate: 10,
    isShippingTaxable: true,
    standardShippingCost: 600,
    expressShippingCost: 1200,
    taxHint: "Standard Japanese consumption tax is 10% with tax-inclusive pricing.",
  },
};

const FALLBACK_PRESET: RegionalStorePreset = {
  currencyCode: "USD",
  displayPricesIncTax: false,
  taxGroupName: "Standard Tax",
  taxRate: 0,
  isShippingTaxable: false,
  standardShippingCost: 5.99,
  expressShippingCost: 14.99,
  taxHint: "Set a default tax percentage now or configure country/state rates anytime under Providers > Tax.",
};

export function getRegionalStorePreset(countryCode: string | null | undefined): RegionalStorePreset {
  if (!countryCode) {
    return FALLBACK_PRESET;
  }

  const normalized = countryCode.trim().toUpperCase();
  return REGIONAL_PRESETS[normalized] ?? FALLBACK_PRESET;
}
