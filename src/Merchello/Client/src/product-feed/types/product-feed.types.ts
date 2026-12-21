export interface ProductFeedFilterValueGroupDto {
  filterGroupId: string;
  filterIds: string[];
}

export interface ProductFeedFilterConfigDto {
  productTypeIds: string[];
  collectionIds: string[];
  filterValueGroups: ProductFeedFilterValueGroupDto[];
  warehouseIds: string[];
  excludeOutOfStock: boolean;
  excludeDigitalProducts: boolean;
  excludeHiddenFromSearch: boolean;
  onlyOnSale: boolean;
  minPrice: number | null;
  maxPrice: number | null;
}

export interface ProductFeedCustomLabelDto {
  slot: number;
  key: string | null;
  sourceType: string;
  staticValue: string | null;
  resolverAlias: string | null;
  args: Record<string, string>;
}

export interface ProductFeedCustomFieldDto {
  attribute: string;
  sourceType: string;
  staticValue: string | null;
  resolverAlias: string | null;
  args: Record<string, string>;
}

export interface ProductFeedAutoDiscountConfigDto {
  isEnabled: boolean;
  minProfitMarginPercent: number;
  googleMerchantId: string | null;
}

export interface ProductFeedGoogleOptionsDto {
  includeProductType: boolean;
  identifierExistsMode: string;
  promotionDestinations: string[];
  returnPolicyLabel: string | null;
}

export interface ProductFeedOpenAiOptionsDto {
  sellerName: string | null;
  sellerUrl: string | null;
  sellerPrivacyPolicyUrl: string | null;
  sellerTosUrl: string | null;
  storeCountry: string | null;
  targetCountries: string[];
  isEligibleSearch: boolean;
  isEligibleCheckout: boolean;
  isAdsEligible: boolean | null;
  acceptsReturns: boolean | null;
  returnDeadlineInDays: number | null;
  returnPolicyUrl: string | null;
  shippingFormat: string;
  includeVariantDict: boolean;
  includeAdsMetadata: boolean;
  allowCustomAttributes: boolean;
}

export interface ProductFeedOptionsDto {
  productIdSource: string;
  mpnSource: string;
  titleFormat: string;
  titlePrefix: string | null;
  titleSuffix: string | null;
  stripHtmlFromDescription: boolean;
  truncateLongFields: boolean;
  defaultBrand: string | null;
  fallbackBrandToStoreName: boolean;
  defaultCondition: string;
  defaultProductCategory: string | null;
  includeAdditionalImages: boolean;
  maxAdditionalImages: number;
  utmSource: string | null;
  utmMedium: string | null;
  utmCampaign: string | null;
  includeSalePrice: boolean;
  includeInventoryQuantity: boolean;
  scopeStockToTargetCountry: boolean;
  includeShippingRates: boolean;
  includeTaxInShipping: boolean | null;
  includeShippingLabel: boolean;
  includeShippingWeight: boolean;
  weightUnit: string;
  includeDimensions: boolean;
  dimensionUnit: string;
  defaultMinHandlingDays: number | null;
  defaultMaxHandlingDays: number | null;
  handlingCutoffTime: string | null;
  google: ProductFeedGoogleOptionsDto;
  openAi: ProductFeedOpenAiOptionsDto;
}

export interface ProductFeedManualPromotionDto {
  promotionId: string;
  name: string;
  requiresCouponCode: boolean;
  couponCode: string | null;
  description: string | null;
  startsAtUtc: string | null;
  endsAtUtc: string | null;
  priority: number;
  percentOff: number | null;
  amountOff: number | null;
  filterConfig: ProductFeedFilterConfigDto;
}

export interface ProductFeedListItemDto {
  id: string;
  name: string;
  slug: string;
  isEnabled: boolean;
  channel: string;
  channelLabel: string;
  format: string;
  formatLabel: string;
  supportsPromotions: boolean;
  endpointPath: string;
  countryCode: string;
  currencyCode: string;
  languageCode: string;
  includeTaxInPrice: boolean;
  lastGeneratedUtc: string | null;
  hasProductSnapshot: boolean;
  hasPromotionsSnapshot: boolean;
  lastGenerationError: string | null;
}

export interface ProductFeedDetailDto {
  id: string;
  name: string;
  slug: string;
  isEnabled: boolean;
  channel: string;
  channelLabel: string;
  format: string;
  formatLabel: string;
  supportsPromotions: boolean;
  endpointPath: string;
  gzipEndpointPath: string | null;
  promotionsEndpointPath: string | null;
  countryCode: string;
  currencyCode: string;
  languageCode: string;
  includeTaxInPrice: boolean;
  filterConfig: ProductFeedFilterConfigDto;
  customLabels: ProductFeedCustomLabelDto[];
  customFields: ProductFeedCustomFieldDto[];
  manualPromotions: ProductFeedManualPromotionDto[];
  autoDiscountConfig: ProductFeedAutoDiscountConfigDto;
  options: ProductFeedOptionsDto;
  lastGeneratedUtc: string | null;
  lastGenerationError: string | null;
  hasProductSnapshot: boolean;
  hasPromotionsSnapshot: boolean;
}

export interface CreateProductFeedDto {
  name: string;
  slug: string | null;
  isEnabled: boolean;
  channel: string;
  format: string | null;
  countryCode: string;
  currencyCode: string;
  languageCode: string;
  includeTaxInPrice: boolean | null;
  filterConfig: ProductFeedFilterConfigDto;
  customLabels: ProductFeedCustomLabelDto[];
  customFields: ProductFeedCustomFieldDto[];
  manualPromotions: ProductFeedManualPromotionDto[];
  autoDiscountConfig: ProductFeedAutoDiscountConfigDto;
  options: ProductFeedOptionsDto;
}

export interface UpdateProductFeedDto {
  name: string;
  slug: string | null;
  isEnabled: boolean;
  channel: string;
  format: string | null;
  countryCode: string;
  currencyCode: string;
  languageCode: string;
  includeTaxInPrice: boolean | null;
  filterConfig: ProductFeedFilterConfigDto;
  customLabels: ProductFeedCustomLabelDto[];
  customFields: ProductFeedCustomFieldDto[];
  manualPromotions: ProductFeedManualPromotionDto[];
  autoDiscountConfig: ProductFeedAutoDiscountConfigDto;
  options: ProductFeedOptionsDto;
}

export interface ProductFeedRebuildResultDto {
  success: boolean;
  generatedAtUtc: string;
  productItemCount: number;
  promotionCount: number;
  warningCount: number;
  warnings: string[];
  error: string | null;
}

export interface ProductFeedSampleProductDto {
  id: string;
  name: string;
  sku?: string | null;
  feedId: string;
}

export interface ProductFeedPreviewDto {
  productItemCount: number;
  promotionCount: number;
  warnings: string[];
  sampleProductIds: string[];
  sampleProducts?: ProductFeedSampleProductDto[];
  error: string | null;
}

export interface ValidateProductFeedDto {
  maxIssues: number | null;
  previewProductIds: string[];
}

export interface ProductFeedValidationIssueDto {
  severity: string;
  code: string;
  message: string;
  productId: string | null;
  productRootId: string | null;
  productName: string | null;
  field: string | null;
}

export interface ProductFeedValidationPreviewFieldDto {
  field: string;
  value: string;
}

export interface ProductFeedValidationProductPreviewDto {
  productId: string;
  productName: string | null;
  title: string | null;
  price: string | null;
  availability: string | null;
  link: string | null;
  imageLink: string | null;
  brand: string | null;
  gtin: string | null;
  mpn: string | null;
  identifierExists: string | null;
  shippingLabel: string | null;
  fields: ProductFeedValidationPreviewFieldDto[];
}

export interface ProductFeedValidationDto {
  channel: string;
  format: string;
  productItemCount: number;
  promotionCount: number;
  warningCount: number;
  errorCount: number;
  warnings: string[];
  issues: ProductFeedValidationIssueDto[];
  sampleProductIds: string[];
  productPreviews: ProductFeedValidationProductPreviewDto[];
  missingRequestedProductIds: string[];
}

export interface ProductFeedResolverDescriptorDto {
  alias: string;
  description: string;
  displayName: string;
  helpText: string | null;
  supportsArgs: boolean;
  argsHelpText: string | null;
  argsExampleJson: string | null;
}

export interface ProductFeedFormatDescriptorDto {
  alias: string;
  displayName: string;
  extension: string;
  contentType: string;
  supportsGzip: boolean;
  description: string | null;
}

export interface ProductFeedAttributeDescriptorDto {
  name: string;
  category: string;
  description: string | null;
  isRepeatable: boolean;
}

export interface ProductFeedChannelDescriptorDto {
  alias: string;
  displayName: string;
  description: string;
  defaultFormat: string;
  supportedFormats: ProductFeedFormatDescriptorDto[];
  supportsPromotions: boolean;
  supportsAutoDiscount: boolean;
  supportsCustomLabels: boolean;
  customLabelsTitle: string;
  customLabelsDescription: string | null;
  customLabelsSupportCustomKeys: boolean;
  allowsArbitraryCustomAttributes: boolean;
  allowedCustomAttributes: ProductFeedAttributeDescriptorDto[];
}

export interface ProductFeedMetadataDto {
  channels: ProductFeedChannelDescriptorDto[];
  resolvers: ProductFeedResolverDescriptorDto[];
}

export interface ProductFeedValidationModalData {
  feedId: string;
  feedName: string;
}

export interface ProductFeedValidationModalValue {
  refreshed: boolean;
}

export function createDefaultProductFeedOptions(channel = "google-shopping"): ProductFeedOptionsDto {
  return {
    productIdSource: "productId",
    mpnSource: "supplierSku",
    titleFormat: "rootAndVariant",
    titlePrefix: null,
    titleSuffix: null,
    stripHtmlFromDescription: true,
    truncateLongFields: true,
    defaultBrand: null,
    fallbackBrandToStoreName: true,
    defaultCondition: "new",
    defaultProductCategory: null,
    includeAdditionalImages: true,
    maxAdditionalImages: 10,
    utmSource: null,
    utmMedium: null,
    utmCampaign: null,
    includeSalePrice: true,
    includeInventoryQuantity: true,
    scopeStockToTargetCountry: true,
    includeShippingRates: channel === "openai",
    includeTaxInShipping: null,
    includeShippingLabel: true,
    includeShippingWeight: true,
    weightUnit: "kg",
    includeDimensions: true,
    dimensionUnit: "cm",
    defaultMinHandlingDays: null,
    defaultMaxHandlingDays: null,
    handlingCutoffTime: null,
    google: {
      includeProductType: true,
      identifierExistsMode: "auto",
      promotionDestinations: ["Shopping_ads", "Free_listings"],
      returnPolicyLabel: null,
    },
    openAi: {
      sellerName: null,
      sellerUrl: null,
      sellerPrivacyPolicyUrl: null,
      sellerTosUrl: null,
      storeCountry: null,
      targetCountries: [],
      isEligibleSearch: true,
      isEligibleCheckout: false,
      isAdsEligible: null,
      acceptsReturns: null,
      returnDeadlineInDays: null,
      returnPolicyUrl: null,
      shippingFormat: "both",
      includeVariantDict: true,
      includeAdsMetadata: true,
      allowCustomAttributes: true,
    },
  };
}
