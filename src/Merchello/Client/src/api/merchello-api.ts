import type {
  BackofficeGlobalSearchQueryParams,
  BackofficeGlobalSearchResultDto,
} from "@search/types/global-search.types.js";
import type {
  CommerceApiKeyDto,
  CommerceApiKeyListDto,
  CommerceApiKeyPermissionOptionDto,
  CreateCommerceApiKeyDto,
  CreateCommerceApiKeyResultDto,
  UpdateCommerceApiKeyDto,
} from "@api-keys/types/api-keys.types.js";
import type {
  AuditTrailEntryDto,
  AuditTrailExportRequestDto,
  AuditTrailFilterOptionsDto,
  AuditTrailPageDto,
  AuditTrailQueryParams,
} from "@audit-trail/types/audit-trail.types.js";
import { ExportFormat } from "@audit-trail/types/audit-trail.types.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";
import type {
  ReviewAdminDto,
  ReviewAdminPageDto,
  ReviewProviderDto,
  ReviewProviderFieldDto,
  ReviewQueryParams,
  ReviewStatusValue,
  StoreConfigurationReviewsDto,
  StoreReviewSummaryDto,
  TestReviewProviderResultDto,
} from "@reviews/types/review.types.js";
import type {
  ActivateRedirectFromHistoryDto,
  CreateUrlRedirectDto,
  ProductSitemapSummaryDto,
  ProductUrlChangeResolution,
  ProductUrlHistoryItemDto,
  ProductUrlHistoryPageDto,
  ProductUrlHistoryQueryParams,
  UpdateUrlRedirectDto,
  UrlRedirectCsvImportResultDto,
  UrlRedirectDto,
  UrlRedirectPageDto,
  UrlRedirectQueryParams,
} from "@products/types/product-seo.types.js";
import type {
  ApproveReturnDto,
  CancelReturnDto,
  CreateReturnReasonDto,
  CreateReturnRequestDto,
  MarkReturnInTransitDto,
  ProcessReturnRefundDto,
  ReturnRefundPreviewDto,
  ReceiveReturnDto,
  RejectReturnDto,
  RestockReturnItemsDto,
  ReturnDetailDto,
  ReturnEligibilityDto,
  ReturnListItemDto,
  ReturnPageDto,
  ReturnQueryParams,
  ReturnReasonDto,
  ReturnStatsDto,
  UpdateReturnReasonDto,
  UnconfirmedRefundAction,
} from "@returns/types/return.types.js";

// Simple API service - no code generation needed

const API_BASE = '/umbraco/api/v1';

// Configuration that can be set from the entrypoint
let apiConfig = {
  token: undefined as (() => Promise<string | undefined>) | undefined,
  baseUrl: '',
  credentials: 'include' as RequestCredentials,
  storeId: undefined as (() => string | undefined) | undefined,
  isAuthorized: undefined as (() => boolean) | undefined,
  onActivity: undefined as (() => void) | undefined,
  onUnauthorized: undefined as (() => void) | undefined,
};

export function setApiConfig(config: {
  token?: () => Promise<string | undefined>;
  baseUrl?: string;
  credentials?: RequestCredentials;
  storeId?: () => string | undefined;
  isAuthorized?: () => boolean;
  onActivity?: () => void;
  onUnauthorized?: () => void;
}): void {
  apiConfig = { ...apiConfig, ...config };
}

async function apiFetch(input: string, init: RequestInit): Promise<Response> {
  const response = await fetch(input, init);
  if (response.status === 401) {
    apiConfig.onUnauthorized?.();
  } else if (response.ok) {
    apiConfig.onActivity?.();
  }
  return response;
}

/**
 * Returns true when Backoffice API authentication has been initialized and the user is authorized.
 * Used by extension conditions so they do not issue unauthenticated 401 requests during login/boot.
 */
export function isApiAuthReady(): boolean {
  return typeof apiConfig.isAuthorized === 'function' && apiConfig.isAuthorized();
}

async function getHeaders(storeIdOverride?: string): Promise<HeadersInit> {
  const headers: HeadersInit = {
    'Content-Type': 'application/json',
  };

  // Add auth token if available
  if (apiConfig.token) {
    const token = await apiConfig.token();
    if (token) {
      headers['Authorization'] = `Bearer ${token}`;
    }
  }

  // Propagate explicit store override or active Backoffice store context when operating in multi-store mode
  const explicitStore = storeIdOverride?.trim();
  if (explicitStore) {
    headers['X-Merchello-Store'] = explicitStore;
  } else if (apiConfig.storeId) {
    const storeId = apiConfig.storeId();
    if (storeId && storeId.trim()) {
      headers['X-Merchello-Store'] = storeId.trim();
    }
  }

  return headers;
}

async function readErrorBody(response: Response): Promise<string> {
  try {
    return (await response.text()).trim();
  } catch {
    return '';
  }
}

async function extractApiErrorMessage(response: Response): Promise<string> {
  return toApiErrorMessage(response, await readErrorBody(response));
}

/** Error for a refused save. Keeps the stock or setting conflicts of the response when there are any. */
async function toSaveError(response: Response): Promise<Error> {
  const rawText = await readErrorBody(response);
  const priceChange = response.status === 409 ? parseRenewalPriceChange(rawText) : null;
  if (priceChange) return new RenewalPriceChangeError(priceChange);
  const message = toApiErrorMessage(response, rawText);
  if (response.status === 409 && hasFlag(rawText, 'isChangedSinceLoaded')) return new ChangedSinceLoadedError(message);
  if (response.status === 409 && hasFlag(rawText, 'canCancelInShop')) return new CancelRefusedError(message);
  const stockConflicts = parseConflicts<StockConflictDto>(rawText, 'stockConflicts');
  if (stockConflicts.length > 0) return new StockConflictError(message, stockConflicts);
  const settingConflicts = parseConflicts<StoreSettingConflictDto>(rawText, 'settingConflicts');
  return settingConflicts.length > 0 ? new SettingConflictError(message, settingConflicts) : new Error(message);
}

function parseRenewalPriceChange(rawText: string): SubscriptionRenewalPriceChangeDto | null {
  try {
    const body = JSON.parse(rawText) as SubscriptionRenewalPriceChangeDto | null;
    return typeof body?.newRenewalTotal === 'number' ? body : null;
  } catch {
    return null;
  }
}

function hasFlag(rawText: string, name: 'isChangedSinceLoaded' | 'canCancelInShop'): boolean {
  try {
    return (JSON.parse(rawText) as Record<string, unknown> | null)?.[name] === true;
  } catch {
    return false;
  }
}

function parseConflicts<T>(rawText: string, name: 'stockConflicts' | 'settingConflicts'): T[] {
  try {
    const conflicts = (JSON.parse(rawText) as Record<string, unknown> | null)?.[name];
    return Array.isArray(conflicts) ? (conflicts as T[]) : [];
  } catch {
    return [];
  }
}

/** What to say about a refused request when the response has no text of its own. */
function describeStatus(response: Response): string {
  switch (response.status) {
    case 401:
      return lookupLocalizedTerm("merchelloCommon_signedOut") ?? "You are signed out. Sign in again and try once more.";
    case 403:
      return lookupLocalizedTerm("merchelloCommon_notPermitted") ?? "You do not have permission to do this.";
    case 413:
      return lookupLocalizedTerm("merchelloCommon_requestTooLarge") ?? "This is too large to upload.";
    default:
      return response.statusText ? `HTTP ${response.status}: ${response.statusText}` : `HTTP ${response.status}`;
  }
}

function toApiErrorMessage(response: Response, rawText: string): string {
  const fallback = describeStatus(response);

  if (!rawText) {
    return fallback;
  }

  try {
    const parsed: unknown = JSON.parse(rawText);
    if (typeof parsed === 'string') {
      return parsed.trim() || fallback;
    }

    if (parsed && typeof parsed === 'object') {
      const obj = parsed as Record<string, unknown>;

      if (typeof obj.errorMessage === 'string' && obj.errorMessage.trim()) {
        return obj.errorMessage.trim();
      }
      if (typeof obj.error === 'string' && obj.error.trim()) {
        return obj.error.trim();
      }
      if (typeof obj.message === 'string' && obj.message.trim()) {
        return obj.message.trim();
      }
      if (Array.isArray(obj.messages) && obj.messages.length > 0) {
        const extracted = obj.messages
          .map((item) => {
            if (typeof item === 'string') return item.trim();
            if (item && typeof item === 'object' && typeof (item as Record<string, unknown>).message === 'string') {
              return ((item as Record<string, unknown>).message as string).trim();
            }
            return '';
          })
          .filter(Boolean);
        if (extracted.length > 0) {
          return extracted.join('; ');
        }
      }
      if (obj.errors && typeof obj.errors === 'object' && !Array.isArray(obj.errors)) {
        const validationMessages: string[] = [];
        for (const value of Object.values(obj.errors as Record<string, unknown>)) {
          if (Array.isArray(value)) {
            for (const entry of value) {
              if (typeof entry === 'string' && entry.trim()) {
                validationMessages.push(entry.trim());
              }
            }
          } else if (typeof value === 'string' && value.trim()) {
            validationMessages.push(value.trim());
          }
        }
        if (validationMessages.length > 0) {
          return validationMessages.join(' ');
        }
      }
      if (Array.isArray(obj.errors) && obj.errors.length > 0) {
        const extracted = obj.errors
          .filter((entry): entry is string => typeof entry === 'string' && entry.trim().length > 0)
          .map((entry) => entry.trim());
        if (extracted.length > 0) {
          return extracted.join('; ');
        }
      }
      if (typeof obj.detail === 'string' && obj.detail.trim()) {
        return obj.detail.trim();
      }
      if (typeof obj.title === 'string' && obj.title.trim()) {
        return obj.title.trim();
      }
    }
  } catch {
    // Plain text or HTML response body (never surface raw HTML pages, stack traces, or request headers in UI toasts)
  }

  if (
    rawText.startsWith('<') ||
    rawText.includes('\nHEADERS\n') ||
    rawText.includes('\r\nHEADERS\r\n') ||
    rawText.includes('=======') ||
    /\r?\n\s+at\s+\S/.test(rawText)
  ) {
    return fallback;
  }

  return rawText.length > 300 ? `${rawText.slice(0, 297)}...` : rawText;
}

function extractFilenameFromContentDisposition(
  contentDisposition: string | null,
  fallback: string
): string {
  if (!contentDisposition) {
    return fallback;
  }

  const rfc5987Match = contentDisposition.match(/filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;\n]+)/i);
  if (rfc5987Match?.[1]) {
    try {
      const decoded = decodeURIComponent(rfc5987Match[1].trim().replace(/^["']|["']$/g, ''));
      if (decoded) {
        return decoded;
      }
    } catch {
      // Fall back to standard filename parameter
    }
  }

  const standardMatch = contentDisposition.match(/filename\s*=\s*(?:"([^"]+)"|'([^']+)'|([^;\n]+))/i);
  const candidate = (standardMatch?.[1] || standardMatch?.[2] || standardMatch?.[3] || '').trim();
  return candidate || fallback;
}

async function apiGet<T>(
  endpoint: string,
  options?: { signal?: AbortSignal },
): Promise<{ data?: T; error?: Error; statusCode?: number; aborted?: boolean }> {
  try {
    const headers = await getHeaders();
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'GET',
      credentials: apiConfig.credentials,
      headers,
      signal: options?.signal,
    });

    if (!response.ok) {
      const message = await extractApiErrorMessage(response);
      return { error: new Error(message), statusCode: response.status };
    }

    // Handle both JSON and plain text responses
    const contentType = response.headers.get('content-type') || '';
    let data: T;
    if (contentType.includes('application/json')) {
      data = await response.json();
    } else {
      data = await response.text() as T;
    }
    return { data };
  } catch (error) {
    if (
      (error instanceof DOMException && error.name === 'AbortError') ||
      (error instanceof Error && error.name === 'AbortError')
    ) {
      return { aborted: true };
    }
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiPost<T>(
  endpoint: string,
  body?: unknown,
  options?: { storeIdOverride?: string },
): Promise<{ data?: T; error?: Error; statusCode?: number }> {
  try {
    const headers = await getHeaders(options?.storeIdOverride);
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'POST',
      credentials: apiConfig.credentials,
      headers,
      body: body ? JSON.stringify(body) : undefined,
    });

    if (!response.ok) {
      return { error: await toSaveError(response), statusCode: response.status };
    }

    const contentType = response.headers.get('content-type') || '';
    if (contentType.includes('application/json')) {
      const data = await response.json();
      return { data };
    }
    return { data: undefined };
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiPostMultipart<T>(endpoint: string, formData: FormData): Promise<{ data?: T; error?: Error }> {
  try {
    const headers = await getHeaders();
    const requestHeaders = { ...(headers as Record<string, string>) };
    delete requestHeaders['Content-Type'];
    delete requestHeaders['content-type'];

    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'POST',
      credentials: apiConfig.credentials,
      headers: requestHeaders,
      body: formData,
    });

    if (!response.ok) {
      const message = await extractApiErrorMessage(response);
      return { error: new Error(message) };
    }

    const contentType = response.headers.get('content-type') || '';
    if (contentType.includes('application/json')) {
      const data = await response.json();
      return { data };
    }
    return { data: undefined };
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiPut<T>(endpoint: string, body?: unknown): Promise<{ data?: T; error?: Error }> {
  try {
    const headers = await getHeaders();
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'PUT',
      credentials: apiConfig.credentials,
      headers,
      body: body ? JSON.stringify(body) : undefined,
    });

    if (!response.ok) {
      return { error: await toSaveError(response) };
    }

    const contentType = response.headers.get('content-type') || '';
    if (contentType.includes('application/json')) {
      const data = await response.json();
      return { data };
    }
    return { data: undefined };
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiPatch<T>(endpoint: string, body?: unknown): Promise<{ data?: T; error?: Error }> {
  try {
    const headers = await getHeaders();
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'PATCH',
      credentials: apiConfig.credentials,
      headers,
      body: body ? JSON.stringify(body) : undefined,
    });

    if (!response.ok) {
      return { error: await toSaveError(response) };
    }

    const contentType = response.headers.get('content-type') || '';
    if (contentType.includes('application/json')) {
      const data = await response.json();
      return { data };
    }
    return { data: undefined };
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiDelete<T = void>(endpoint: string, body?: unknown): Promise<{ data?: T; error?: Error }> {
  try {
    const headers = await getHeaders();
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'DELETE',
      credentials: apiConfig.credentials,
      headers,
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });

    if (!response.ok) {
      const message = await extractApiErrorMessage(response);
      return { error: new Error(message) };
    }

    const contentType = response.headers.get('content-type') || '';
    if (contentType.includes('application/json')) {
      const data = await response.json();
      return { data };
    }

    return {};
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiPostProposal(
  endpoint: string,
  body?: unknown
): Promise<McpProposalMutationResult> {
  try {
    const headers = await getHeaders();
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method: 'POST',
      credentials: apiConfig.credentials,
      headers,
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });

    const contentType = response.headers.get('content-type') || '';
    const isJson = contentType.includes('application/json');

    if (!response.ok) {
      if (isJson) {
        try {
          const parsed = (await response.json()) as {
            errorCode?: string;
            error?: string;
            message?: string;
            proposal?: McpProposalDetailDto;
          };
          const message =
            parsed?.message?.trim() ||
            parsed?.error?.trim() ||
            describeStatus(response);
          return {
            error: new Error(message),
            errorCode: parsed?.errorCode || parsed?.error,
            statusCode: response.status,
            proposal: parsed?.proposal,
          };
        } catch {
          // Fall through to generic error
        }
      }
      return {
        error: new Error(describeStatus(response)),
        statusCode: response.status,
      };
    }

    if (isJson) {
      const data = (await response.json()) as McpProposalDetailDto;
      return { data, statusCode: response.status };
    }
    return { statusCode: response.status };
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

async function apiDownloadBlob(
  method: 'GET' | 'POST',
  endpoint: string,
  fallbackFilename: string,
  body?: unknown
): Promise<{ data?: { blob: Blob; filename: string }; error?: Error }> {
  try {
    const headers = await getHeaders();
    const baseUrl = apiConfig.baseUrl || '';
    const response = await apiFetch(`${baseUrl}${API_BASE}/${endpoint}`, {
      method,
      credentials: apiConfig.credentials,
      headers,
      body: method === 'POST' && body !== undefined ? JSON.stringify(body) : undefined,
    });

    if (!response.ok) {
      const message = await extractApiErrorMessage(response);
      return { error: new Error(message) };
    }

    const blob = await response.blob();
    const filename = extractFilenameFromContentDisposition(
      response.headers.get('content-disposition'),
      fallbackFilename
    );
    return { data: { blob, filename } };
  } catch (error) {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }
}

// Types (only what we actually use)
// Import action types
import type { ActionDto, ExecuteActionDto, ExecuteActionResultDto } from "@shared/types/action.types.js";
import type {
  ApproveMcpOAuthConsentDto,
  CompleteProviderHandoffDto,
  CreateMcpApiKeyDto,
  CreateMcpApiKeyResultDto,
  ExecuteMcpProposalDto,
  McpApiKeyListDto,
  McpOAuthConsentDecisionResultDto,
  McpOAuthConsentRequestDto,
  McpOAuthGrantListDto,
  McpOverviewDto,
  McpProposalDetailDto,
  McpProposalMutationResult,
  McpProposalPageDto,
  McpProposalQueryParams,
  McpSelfTestResultDto,
  StoreConfigurationMcpDto,
} from "@mcp/types/mcp.types.js";

export type { StoreConfigurationMcpDto };

// Import order types
import type {
  OrderPageDto,
  OrderDetailDto,
  OrderListItemDto,
  FulfillmentOrderLookupDto,
  OrderListParams,
  OrderStatsDto,
  DashboardStatsDto,
  FulfillmentSummaryDto,
  ReleaseFulfillmentResultDto,
  RetryFulfillmentResultDto,
  CreateShipmentDto,
  UpdateShipmentDto,
  UpdateShipmentStatusDto,
  ShipmentDetailDto,
  PaymentDto,
  PaymentStatusDto,
  RecordManualPaymentDto,
  ProcessRefundDto,
  CapturePaymentDto,
  VoidPaymentDto,
  ResolvePaymentDisputeDto,
  PreviewRefundRequestDto,
  RefundPreviewDto,
  InvoiceNoteDto,
  AddInvoiceNoteDto,
  AddressDto,
  ExportOrderDto,
  OrderExportItemDto,
  InvoiceForEditDto,
  EditInvoiceDto,
  EditInvoiceResultDto,
  PreviewEditResultDto,
  PreviewDiscountRequestDto,
  PreviewDiscountResultDto,
  TaxGroupDto,
  CreateManualOrderDto,
  CreateManualOrderResultDto,
  CustomerLookupResultDto,
  OrderProductAutocompleteDto,
  CustomOrderStatusDto,
  CreateCustomOrderStatusDto,
  UpdateCustomOrderStatusDto,
  AssignCustomOrderStatusDto,
  PlaceOrderHoldDto,
  ReleaseOrderHoldDto,
  OrderHoldResultDto,
  DocumentTemplateType,
  DocumentTemplateDto,
  CreateDocumentTemplateDto,
  UpdateDocumentTemplateDto,
  PreviewDocumentTemplateDto,
  DocumentTemplateTokenDto,
  BatchPrintOrdersDto,
  BatchExportOrdersDto,
  OrderEmailDeliveryDto,
  OrderFilterOptionsDto,
  ResendOrderEmailDto,
  ResendOrderEmailResultDto,
  DuplicateOrderResultDto,
  BulkOrderTagsDto,
  BulkOrderArchiveDto,
  BulkOrderFulfillDto,
  BulkOrderCaptureDto,
  BulkOrderCustomStatusDto,
  BulkOrderCancelDto,
  BulkOrderActionResultDto,
} from '@orders/types/order.types.js';
import type { DeleteOrdersResultDto } from '@orders/types/delete-orders.types.js';
import type { OutstandingBalanceDto } from '@outstanding/types/outstanding.types.js';

// Import payment provider types
import type {
  PaymentProviderDto,
  PaymentProviderSettingDto,
  PaymentProviderFieldDto,
  CreatePaymentProviderDto,
  UpdatePaymentProviderDto,
  TestPaymentProviderDto,
  TestPaymentProviderResultDto,
  CheckoutPaymentPreviewDto,
  PaymentMethodSettingDto,
  UpdatePaymentMethodSettingDto,
  ProcessTestPaymentDto,
  PaymentResultDto,
  ExpressCheckoutClientConfigDto,
  WebhookEventTemplateDto,
  SimulateWebhookDto,
  WebhookSimulationResultDto,
  CreatePaymentLinkDto,
  PaymentLinkInfoDto,
  PaymentLinkProviderDto,
  CheckoutFormFieldDto,
} from '@payment-providers/types/payment-providers.types.js';

// Import fulfilment provider types
import type {
  FulfilmentProviderDto,
  FulfilmentProviderListItemDto,
  FulfilmentProviderConfigurationDto,
  FulfilmentProviderFieldDto,
  CreateFulfilmentProviderDto,
  UpdateFulfilmentProviderDto,
  TestFulfilmentProviderResultDto,
  TestFulfilmentOrderSubmissionDto,
  TestFulfilmentOrderSubmissionResultDto,
  FulfilmentWebhookEventTemplateDto,
  SimulateFulfilmentWebhookDto,
  FulfilmentWebhookSimulationResultDto,
  FulfilmentSyncLogDto,
  FulfilmentSyncLogPageDto,
  FulfilmentSyncLogQueryParams,
  FulfilmentProviderOptionDto,
} from '@fulfilment-providers/types/fulfilment-providers.types.js';

// Import shipping provider types
import type {
  ShippingProviderDto,
  ShippingProviderConfigurationDto,
  ShippingProviderFieldDto,
  CreateShippingProviderDto,
  UpdateShippingProviderDto,
  WarehouseDto,
  ShippingOptionDto,
  ShippingOptionDetailDto,
  CreateShippingOptionDto,
  ShippingCostDto,
  CreateShippingCostDto,
  BatchShippingCostsDto,
  BatchShippingCostsResultDto,
  ShippingWeightTierDto,
  CreateShippingWeightTierDto,
  ShippingPriceTierDto,
  CreateShippingPriceTierDto,
  ShippingQuantityTierDto,
  CreateShippingQuantityTierDto,
  ShippingPostcodeRuleDto,
  CreateShippingPostcodeRuleDto,
  ProviderMethodConfigDto,
  AvailableProviderDto,
  TestShippingProviderDto,
  TestShippingProviderResultDto,
} from '@shipping/types/shipping.types.js';

// Import product types
import type {
  ProductPageDto,
  ProductListParams,
  ProductTypeDto,
  ProductCollectionDto,
  ProductCollectionDetailDto,
  CreateProductCollectionDto,
  UpdateProductCollectionDto,
  CollectionSortOrder,
  CollectionProductsPageDto,
  CollectionProductMutationResultDto,
  PreviewSmartCollectionRulesDto,
  SmartCollectionPreviewResultDto,
  SmartCollectionRefreshResultDto,
  ProductRootDetailDto,
  ProductOptionSettingsDto,
  DescriptionEditorSettingsDto,
  CreateProductRootDto,
  UpdateProductRootDto,
  ProductVariantDto,
  UpdateVariantDto,
  ProductOptionDto,
  SaveProductOptionDto,
  ProductViewDto,
  GoogleShoppingCategoryResultDto,
  ElementTypeListItemDto,
  ShippingOptionExclusionDto,
  UpdateShippingExclusionsDto,
  ChangeShippingExclusionsDto,
  VariantLookupDto,
  ProductTagDto,
  CloneProductDto,
  BulkEditProductsDto,
  BulkEditProductsResultDto,
  StockConflictDto,
} from '@products/types/product.types.js';
import { StockConflictError } from '@products/types/stock-conflict-error.js';

// Import product feed types
import type {
  ProductFeedListItemDto,
  ProductFeedDetailDto,
  CreateProductFeedDto,
  UpdateProductFeedDto,
  ProductFeedRebuildResultDto,
  ProductFeedPreviewDto,
  ProductFeedValidationDto,
  ValidateProductFeedDto,
  ProductFeedResolverDescriptorDto,
  ProductFeedMetadataDto,
} from '@product-feed/types/product-feed.types.js';

// Import product import/export types
import type {
  ProductImportValidationDto,
  ProductSyncIssuePageDto,
  ProductSyncIssueQueryParams,
  ProductSyncRunDto,
  ProductSyncRunPageDto,
  ProductSyncRunQueryParams,
  StartProductExportDto,
  StartProductImportDto,
  ValidateProductImportDto,
} from '@product-import-export/types/product-import-export.types.js';

// Import element type types
import type { ElementTypeDto } from '@products/types/element-type.types.js';

// Import warehouse types
import type {
  WarehouseListDto,
  WarehouseDetailDto,
  CreateWarehouseDto,
  UpdateWarehouseDto,
  ServiceRegionDto,
  CreateServiceRegionDto,
  CreateServiceRegionsBatchDto,
  ServiceRegionsBatchResultDto,
  CountryInfo,
  SubdivisionInfo,
  WarehouseShippingOptionsResultDto,
  ProductFulfillmentOptionsDto,
  WarehouseInventoryPageDto,
  InventoryMovementPageDto,
  SetWarehouseStockDto,
  AdjustWarehouseStockDto,
  TransferWarehouseStockDto,
  CrossLocationInventoryParams,
} from '@warehouses/types/warehouses.types.js';

// Import supplier types
import type {
  CreateSupplierDto,
  SupplierDetailDto,
  SupplierListItemDto,
  TestSupplierFtpConnectionDto,
  TestSupplierFtpConnectionResultDto,
  UpdateSupplierDto,
} from '@suppliers/types/suppliers.types.js';

// Import permissions types
import type { CurrentUserPermissionsDto } from '@permissions/types/permissions.types.js';

// Import customer types
import type {
  BulkCustomerActionResultDto,
  BulkCustomerSegmentDto,
  BulkCustomerTagsDto,
  CreateCustomerAddressDto,
  CreateCustomerDto,
  CustomerAddressDto,
  CustomerDetailDto,
  CustomerErasureResultDto,
  CustomerFilterOptionsDto,
  CustomerListItemDto,
  CustomerMergePreviewDto,
  AccountActivationInviteResultDto,
  AccountActivationSummaryDto,
  CustomerMergeResultDto,
  CustomerPageDto,
  CustomerListParams,
  CustomerPrivacySummaryDto,
  EraseCustomerDto,
  ExportCustomersRequestDto,
  MergeCustomersDto,
  MergeCustomersPreviewRequestDto,
  SendAccountActivationInvitesDto,
  UpdateCustomerAddressDto,
  UpdateCustomerDto,
} from '@customers/types/customer.types.js';

// Import DataSync (Migration Studio) types
import type {
  DataSyncEntityType,
  DataSyncDirection,
  DataSyncRunStatus,
  DataSyncIssueSeverity,
  DataSyncMigrationOverviewDto,
  DataSyncSourceAdapterDto,
  DataSyncSessionDto,
  DataSyncGridPageDto,
  CommitDataSyncSessionDto,
  DataSyncRunDto,
  DataSyncRunPageDto,
  DataSyncIssuePageDto,
  DataSyncMappingPresetDto,
  UpdateDataSyncSessionDto,
  PatchDataSyncCellsDto,
  SaveDataSyncMappingPresetDto,
  StartDataSyncExportDto,
  ShopifyGraphQlPullRequestDto,
} from '@product-import-export/types/data-sync.types.js';

// Import customer segment types
import type {
  CustomerSegmentListItemDto,
  CustomerSegmentDetailDto,
  CreateCustomerSegmentDto,
  UpdateCustomerSegmentDto,
  SegmentMembersResponseDto,
  AddSegmentMembersDto,
  RemoveSegmentMembersDto,
  CustomerPreviewResponseDto,
  SegmentStatisticsDto,
  CriteriaFieldMetadataDto,
  CriteriaValidationResultDto,
  SegmentCriteriaDto,
  CustomerSegmentBadgeDto,
  SegmentCriteriaOptionsDto,
  PreviewSegmentCriteriaRequestDto,
  SegmentCriteriaPreviewResponseDto,
} from '@customers/types/segment.types.js';

// Import health check types
import type {
  HealthCheckMetadataDto,
  HealthCheckResultDto,
  HealthCheckDetailPageDto,
} from '@health-checks/types/health-check.types.js';

// Import markets & price lists types (Milestone P4)
import type {
  MarketDto,
  CreateMarketDto,
  UpdateMarketDto,
  PriceListDto,
  CreatePriceListDto,
  UpdatePriceListDto,
  PriceListEntryDto,
  UpsertPriceListEntryDto,
} from '@markets/types/market.types.js';
import type {
  SubscriptionDetailDto,
  SubscriptionMetricsDto,
  SubscriptionPageDto,
  SubscriptionSetUpDto,
  SearchProviderInfoDto,
  SearchIndexStatsDto,
  ProductBundleConfigDto,
  SellingPlanGroupDto,
  CreateSellingPlanGroupDto,
  UpdateSellingPlanGroupDto,
  ChangeProductSellingPlansDto,
  ProductSellingPlansDto,
  SubscriptionAddressDto,
  SubscriptionRenewalPriceChangeDto,
} from '@subscriptions/types/subscription.types.js';
import type {
  StoreConfigSnapshotDto,
  ConfigSyncDiffResultDto,
  ConfigSyncImportRequestDto,
} from '@settings/types/config-sync.types.js';
import type { ChangeStoreConfigurationDto, StoreSettingConflictDto } from '@settings/types/setting-change.types.js';
import { SettingConflictError } from '@settings/types/setting-conflict-error.js';
import { ChangedSinceLoadedError } from '@shared/types/changed-since-loaded-error.js';
import { CancelRefusedError } from '@subscriptions/types/cancel-refused-error.js';
import { RenewalPriceChangeError } from '@subscriptions/types/renewal-price-change-error.js';

// Import localization types (Milestone P4)
import type {
  LanguagesOverviewDto,
  ProductRootTranslationDto,
  SimpleEntityTranslationDto,
  EmailConfigurationTranslationDto,
} from '@localization/types/localization.types.js';

// Import analytics types
import type {
  AnalyticsSummaryDto,
  TimeSeriesDataPointDto,
  TimeSeriesResultDto,
  TimeSeriesGranularity,
  SalesBreakdownDto,
  BestSellersReportDto,
  TaxLiabilityReportDto,
  ProductPerformanceGroupBy,
  ProductPerformanceReportDto,
  SalesDimension,
  DimensionalSalesReportDto,
  PaymentReconciliationReportDto,
  InventoryHealthFilter,
  InventoryValuationReportDto,
  CustomerCohortReportDto,
  ReportExportFormat,
  ReportExportType,
} from '@analytics/types/analytics.types.js';

// Import tax types
import type {
  CreateTaxGroupDto,
  UpdateTaxGroupDto,
  PreviewCustomItemTaxRequestDto,
  PreviewCustomItemTaxResultDto,
  TaxGroupRateDto,
  CreateTaxGroupRateDto,
  UpdateTaxGroupRateDto,
  TaxProviderDto,
  TaxProviderFieldDto,
  SaveTaxProviderSettingsDto,
  TestTaxProviderResultDto,
  ShippingTaxOverrideDto,
  CreateShippingTaxOverrideDto,
  UpdateShippingTaxOverrideDto,
} from '@tax/types/tax.types.js';

// Import exchange rate provider types
import type {
  ExchangeRateProviderDto,
  ExchangeRateProviderFieldDto,
  TestExchangeRateProviderResultDto,
  ExchangeRateSnapshotDto,
  SaveExchangeRateProviderSettingsDto,
} from '@exchange-rate-providers/types/exchange-rate-providers.types.js';

// Import address lookup provider types
import type {
  AddressLookupProviderDto,
  AddressLookupProviderFieldDto,
  SaveAddressLookupProviderSettingsDto,
  TestAddressLookupProviderResultDto,
  AddressLookupClientConfigDto,
  AddressLookupSuggestionsRequestDto,
  AddressLookupSuggestionsResponseDto,
  AddressLookupResolveRequestDto,
  AddressLookupResolveResponseDto,
} from '@address-lookup-providers/types/address-lookup-providers.types.js';

// Import filter types
import type {
  ProductFilterGroupDto,
  ProductFilterDto,
  CreateFilterGroupDto,
  UpdateFilterGroupDto,
  CreateFilterDto,
  UpdateFilterDto,
  ProductRootFiltersSummaryDto,
  BatchUpdateProductRootFiltersDto,
} from '@filters/types/filters.types.js';

// Import discount types
import type {
  DiscountDetailDto,
  DiscountPageDto,
  DiscountQueryParams,
  CreateDiscountDto,
  UpdateDiscountDto,
  DiscountPerformanceDto,
  DiscountRuleProviderDto,
  DiscountCouponCodeDto,
  DiscountCouponCodePageDto,
  GenerateBulkCouponCodesDto,
} from '@discounts/types/discount.types.js';

// Import gift card & draft order types
import type {
  GiftCardPageDto,
  GiftCardQueryDto,
  GiftCardDetailDto,
  GiftCardCodeDto,
  CreateGiftCardDto,
  BulkGenerateGiftCardsDto,
  BulkGenerateGiftCardsResultDto,
  ReloadGiftCardDto,
  AdjustGiftCardBalanceDto,
  IssueWaitingGiftCardDto,
  WaitingGiftCardDto,
} from '@gift-cards/types/gift-card.types.js';
import type {
  DraftOrderPageDto,
  DraftOrderDetailDto,
  CreateDraftOrderDto,
  ConvertDraftOrderPricesDto,
  ConvertDraftOrderPricesResultDto,
  GenerateDraftPaymentLinkDto,
  DraftPaymentLinkResultDto,
  ConvertDraftOrderDto,
  ConvertDraftOrderResultDto,
} from '@draft-orders/types/draft-order.types.js';
import type {
  ChangeProductStoresDto,
  ChangeStoreCatalogDto,
  ChangeStoreDomainsDto,
  ChangeStoreMetadataDto,
  ChangeStoreWarehousesDto,
  AccessibleStoresResponseDto,
  CreateStoreDto,
  StoreDetailDto,
  StoreDomainDto,
  StoreManagementOptionsDto,
  StoreOpenBusinessDto,
  StoreProviderOverrideSummaryDto,
  StoreSummaryDto,
} from '@stores/types/store.types.js';

// Import upsell types
import type {
  UpsellDetailDto,
  UpsellPageDto,
  UpsellQueryParams,
  CreateUpsellDto,
  UpdateUpsellDto,
  UpsellPerformanceDto,
  UpsellDashboardDto,
  UpsellSummaryDto,
} from '@upsells/types/upsell.types.js';

// Import email types
import type {
  EmailConfigurationDto,
  EmailConfigurationDetailDto,
  EmailConfigurationPageDto,
  EmailConfigurationListParams,
  CreateEmailConfigurationDto,
  UpdateEmailConfigurationDto,
  SendTestEmailDto,
  EmailTopicDto,
  EmailTopicCategoryDto,
  TokenInfoDto,
  EmailTemplateDto,
  EmailPreviewDto,
  PreviewEmailDraftDto,
  EmailStarterCopyDto,
  EmailSendTestResultDto,
  EmailAttachmentDto,
  EmailDeliveryDto,
  EmailDeliveryDetailDto,
  EmailDeliveryPageDto,
  EmailDeliveryQueryParams,
  EmailSmtpStatusDto,
  CreateStarterEmailsRequestDto,
  CreateStarterEmailsResultDto,
} from '@email/types/email.types.js';

// Import webhook types
import type {
  WebhookSubscriptionDto,
  WebhookSubscriptionDetailDto,
  WebhookSubscriptionPageDto,
  CreateWebhookSubscriptionDto,
  UpdateWebhookSubscriptionDto,
  WebhookSubscriptionQueryParams,
  WebhookTopicDto,
  WebhookTopicCategoryDto,
  OutboundDeliveryDetailDto,
  OutboundDeliveryPageDto,
  OutboundDeliveryQueryParams,
  WebhookStatsDto,
  OutboundDeliveryResultDto,
} from '@webhooks/types/webhooks.types.js';

// Import abandoned checkout types
import type {
  AbandonedCheckoutPageDto,
  AbandonedCheckoutDetailDto,
  AbandonedCheckoutStatsDto,
  AbandonedCheckoutQueryParams,
  RegenerateRecoveryLinkResultDto,
  ResendRecoveryEmailResultDto,
} from '@abandoned-checkouts/types/abandoned-checkout.types.js';
import type {
  InstallSeedDataResultDto,
  SeedDataStatusDto,
} from '@seed-data/types/seed-data.types.js';
import type {
  CompleteStoreSetupDto,
  CompleteStoreSetupResultDto,
  CurrencyDto,
  InstallStarterKitResultDto,
  StoreModeValue,
  StoreSetupStatusDto,
} from '@setup/types/setup.types.js';

// Import upgrade assistant types
import type {
  EncryptLegacySecretsResultDto,
  FixSupplierSftpHostKeyDto,
  FixWorldPayWebhookSecretDto,
  GenerateDownloadSecretResultDto,
  GrantUserGroupsAccessDto,
  GrantUserGroupsAccessResultDto,
  HandleLegacyUnpaidInvoicesDto,
  HandleLegacyUnpaidInvoicesResultDto,
  ImportAppSettingsDto,
  ImportAppSettingsResultDto,
  ProbeSftpFingerprintDto,
  ProbeSftpFingerprintResultDto,
  UpgradeAuditReportDto,
  UpgradeStatusDto,
  UpgradeUserGroupsResponseDto,
} from '@upgrade/types/upgrade.types.js';

// Import notifications discovery types (developer tools)
import type { NotificationDiscoveryResultDto } from '@notifications/types/notifications.types.js';

// Import apply discount result from order types (for invoices)
interface ApplyDiscountResultDto {
  success: boolean;
  errorMessage?: string | null;
  newTotal?: number | null;
}

// Addon price preview types (for product picker modal)
interface AddonPricePreviewRequestDto {
  selectedAddons: AddonSelectionDto[];
}

interface AddonSelectionDto {
  optionId: string;
  valueId: string;
}

interface AddonPricePreviewDto {
  basePrice: number;
  addonsTotal: number;
  totalPrice: number;
}

// Helper to build query string from params
function buildQueryString(params?: Record<string, unknown>): string {
  if (!params) return '';
  const searchParams = new URLSearchParams();
  for (const [key, value] of Object.entries(params)) {
    if (value === undefined || value === null || value === '') {
      continue;
    }

    if (Array.isArray(value)) {
      for (const item of value) {
        if (item !== undefined && item !== null && item !== '') {
          searchParams.append(key, String(item));
        }
      }
      continue;
    }

    searchParams.append(key, String(value));
  }
  return searchParams.toString();
}

// Store settings type
export interface StoreSettingsDto {
  currencyCode: string;
  currencySymbol: string;
  defaultShippingCountry?: string | null;
  storeMode: StoreModeValue;
  isSimpleMode: boolean;
  defaultWarehouseId?: string | null;
  setupCompleted: boolean;
  invoiceNumberPrefix: string;
  lowStockThreshold: number;
  /** Default length for auto-generated discount codes. */
  discountCodeLength: number;
  /** Default priority for newly created discounts. Lower numbers = higher priority. */
  defaultDiscountPriority: number;
  /** Default number of items per page in list views. */
  defaultPaginationPageSize: number;
  /** Quick-select refund amount percentages shown in the refund modal. */
  refundQuickAmountPercentages: number[];
  /** Optional dynamic invoice number template (e.g. INV-{Year}-{Seq:00000}). */
  invoiceNumberTemplate?: string | null;
  /** Order calculation rounding mode (0=Default, 1=Unit, 2=Line, 3=Total). */
  orderRoundingMode?: number;
  /** Tax calculation jurisdiction source (0=Destination, 1=Origin). */
  taxCalculationSource?: number;
  /** Preferred weight/dimension display system (0=Metric, 1=Imperial). */
  measurementSystem?: number;
  /** Whether basket product unit prices are frozen on add. */
  freezeBasketPrices?: boolean;
  /** Basket price freeze window in minutes. */
  priceFreezeDurationMinutes?: number;
  /** Whether catalog prices are entered inclusive of tax (gross pricing). */
  pricesIncludeTax?: boolean;
  /** Whether flat-rate shipping prices are entered inclusive of tax. */
  shippingPricesIncludeTax?: boolean;
  /** Whether cross-border dynamic VAT recalculation is enabled for gross catalogs. */
  enableCrossBorderDynamicVat?: boolean;
  /** Home country ISO-2 code used for embedded gross VAT rate lookup. */
  homeTaxCountryCode?: string | null;
  /** Discount conflict arbitration mode ("Priority" or "BestDiscountWins"). */
  discountSelectionMode?: "Priority" | "BestDiscountWins" | number;
}

export interface InvoiceNumberPreviewDto {
  preview: string;
  normalizedTemplate: string;
}

export interface StoreConfigurationStorePanelDto {
  invoiceNumberPrefix: string;
  invoiceNumberTemplate?: string | null;
  orderRoundingMode?: number;
  taxCalculationSource?: number;
  measurementSystem?: number;
  freezeBasketPrices?: boolean;
  priceFreezeDurationMinutes?: number;
  pricesIncludeTax?: boolean;
  shippingPricesIncludeTax?: boolean;
  enableCrossBorderDynamicVat?: boolean;
  homeTaxCountryCode?: string | null;
  name: string;
  email?: string | null;
  phone?: string | null;
  websiteUrl?: string | null;
  address: string;
  taxRegistrationNumber?: string | null;
  documentFooterNotes?: string | null;
  logoMediaKey?: string | null;
  logoUrl?: string | null;
  displayPricesIncTax: boolean;
  showStockLevels: boolean;
  lowStockThreshold: number;
  storeCurrencyCode: string;
  defaultShippingCountry?: string | null;
  isCurrencyLocked: boolean;
  storeMode: StoreModeValue;
  defaultWarehouseId?: string | null;
  setupCompleted: boolean;
  discountSelectionMode?: "Priority" | "BestDiscountWins" | number;
}

export interface StoreConfigurationInvoiceRemindersDto {
  reminderDaysBeforeDue: number;
  overdueReminderIntervalDays: number;
  maxOverdueReminders: number;
  checkIntervalHours: number;
}

export interface StoreConfigurationPoliciesDto {
  termsContent?: string | null;
  privacyContent?: string | null;
  refundPolicyContent?: string | null;
  shippingPolicyContent?: string | null;
  termsUrl?: string | null;
  privacyUrl?: string | null;
  refundPolicyUrl?: string | null;
  shippingPolicyUrl?: string | null;
}

export interface StoreConfigurationOrderTermsDto {
  showCheckbox: boolean;
  checkboxText: string;
  checkboxRequired: boolean;
}

export interface StoreConfigurationCheckoutDto {
  headerBackgroundImageMediaKey?: string | null;
  headerBackgroundImageUrl?: string | null;
  headerBackgroundColor?: string | null;
  logoPosition: string;
  logoMaxWidth: number;
  expressCheckoutLayout?: string;
  primaryColor: string;
  accentColor: string;
  backgroundColor: string;
  textColor: string;
  errorColor: string;
  headingFontFamily: string;
  bodyFontFamily: string;
  billingPhoneRequired: boolean;
  guestCheckoutPolicy?: string;
  companyFieldMode?: string;
  showAddressTwoField?: boolean;
  showMarketingOptIn?: boolean;
  defaultMarketingOptIn?: boolean;
  hideGiftCardInputWhenUnused?: boolean;
  showOrderNotes?: boolean;
  showDeliveryInstructions?: boolean;
  showGiftOptions?: boolean;
  requireMarketingDoubleOptIn?: boolean;
  confirmationRedirectUrl?: string | null;
  customScriptUrl?: string | null;
  orderTerms: StoreConfigurationOrderTermsDto;
}

export interface StoreConfigurationAbandonedCheckoutDto {
  enabled: boolean;
  requireMarketingConsent: boolean;
  abandonmentThresholdHours: number;
  recoveryExpiryDays: number;
  checkIntervalMinutes: number;
  firstEmailDelayHours: number;
  reminderEmailDelayHours: number;
  finalEmailDelayHours: number;
  maxRecoveryEmails: number;
  finishedRetentionDays: number;
}

export interface StoreConfigurationEmailThemeDto {
  primaryColor: string;
  textColor: string;
  backgroundColor: string;
  fontFamily: string;
  secondaryTextColor: string;
  contentBackgroundColor: string;
}

export interface StoreConfigurationEmailSocialLinkDto {
  platform: string;
  label?: string | null;
  url: string;
}

export interface StoreConfigurationEmailDto {
  defaultFromAddress?: string | null;
  defaultFromName?: string | null;
  defaultReplyToAddress?: string | null;
  headerLogoMediaKey?: string | null;
  headerBackgroundColor?: string | null;
  logoMaxWidth?: number;
  defaultFooterText?: string | null;
  socialLinks?: StoreConfigurationEmailSocialLinkDto[];
  theme: StoreConfigurationEmailThemeDto;
}

export interface StoreConfigurationUcpDto {
  termsUrl?: string | null;
  privacyUrl?: string | null;
  publicBaseUrl?: string | null;
  allowedAgents?: string[] | null;
  capabilityCheckout?: boolean | null;
  capabilityOrder?: boolean | null;
  capabilityIdentityLinking?: boolean | null;
  capabilityCart?: boolean | null;
  capabilityCatalogSearch?: boolean | null;
  capabilityCatalogLookup?: boolean | null;
  extensionDiscount?: boolean | null;
  extensionFulfillment?: boolean | null;
  extensionBuyerConsent?: boolean | null;
  extensionAp2Mandates?: boolean | null;
  webhookTimeoutSeconds?: number | null;
}

export interface StoreConfigurationReturnsDto {
  enableCustomerSelfServiceReturns: boolean;
  returnWindowDays: number;
  requireShippedForSelfService: boolean;
  defaultRestockingFeePercentage: number;
  allowRefundResolution: boolean;
  allowStoreCreditResolution: boolean;
  allowExchangeResolution: boolean;
  autoRestockResellableByDefault: boolean;
  returnAddressOverride?: string | null;
}

export interface StoreConfigurationBackInStockDto {
  enabled: boolean;
  minimumAvailableStock: number;
  notificationBatchSize: number;
  maxNotificationsPerRun: number;
  expireAfterDays: number;
  finishedRetentionDays: number;
}

export interface BackInStockSubscriptionDto {
  id: string;
  productId: string;
  productRootId: string;
  productName: string;
  variantName?: string | null;
  sku?: string | null;
  email: string;
  customerId?: string | null;
  culture?: string | null;
  status: "Active" | "Notified" | "Unsubscribed" | "Expired" | string;
  statusLabel: string;
  statusCssClass: string;
  dateCreatedUtc: string;
  notifiedAtUtc?: string | null;
  unsubscribedAtUtc?: string | null;
  expiredAtUtc?: string | null;
  notificationAttempts: number;
  lastError?: string | null;
}

export interface BackInStockSubscriptionPageDto {
  items: BackInStockSubscriptionDto[];
  pageIndex: number;
  totalItems: number;
  totalPages: number;
}

export interface BackInStockWaitingProductDto {
  productId: string;
  productRootId: string;
  productName: string;
  variantName?: string | null;
  sku?: string | null;
  activeSubscriberCount: number;
  oldestSubscriptionUtc: string;
}

export interface BackInStockSummaryDto {
  isEnabled: boolean;
  hasEnabledEmailTemplate?: boolean;
  activeCount: number;
  notifiedLast30DaysCount: number;
  uniqueProductsWaitingCount: number;
  topWaitingProducts: BackInStockWaitingProductDto[];
}

export interface StoreConfigurationDto {
  /** Changes when any setting changes. */
  version?: string | null;
  storeKey: string;
  store: StoreConfigurationStorePanelDto;
  invoiceReminders: StoreConfigurationInvoiceRemindersDto;
  policies: StoreConfigurationPoliciesDto;
  checkout: StoreConfigurationCheckoutDto;
  abandonedCheckout: StoreConfigurationAbandonedCheckoutDto;
  email: StoreConfigurationEmailDto;
  ucp: StoreConfigurationUcpDto;
  mcp?: StoreConfigurationMcpDto;
  reviews?: StoreConfigurationReviewsDto;
  returns?: StoreConfigurationReturnsDto;
  backInStock?: StoreConfigurationBackInStockDto;
}

export type { StoreConfigurationReviewsDto };

export interface UcpFlowDiagnosticsDto {
  protocolVersion: string;
  capabilities: string[];
  extensions: string[];
  requireHttps: boolean;
  minimumTlsVersion: string;
  publicBaseUrl?: string | null;
  effectiveBaseUrl?: string | null;
  strictModeAvailable: boolean;
  strictModeBlockReason?: string | null;
  strictFallbackMode: string;
  simulatedAgentId: string;
  simulatedAgentProfileUrl?: string | null;
  timestampUtc: string;
}

export interface UcpFlowRequestSnapshotDto {
  method: string;
  url: string;
  headers: Record<string, string>;
  body?: string | null;
  timestampUtc: string;
}

export interface UcpFlowResponseSnapshotDto {
  statusCode: number;
  headers: Record<string, string>;
  body?: string | null;
  timestampUtc: string;
}

export interface UcpFlowStepResultDto {
  step: string;
  success: boolean;
  modeRequested: string;
  modeExecuted: string;
  fallbackApplied: boolean;
  fallbackReason?: string | null;
  dryRun: boolean;
  dryRunSkippedExecution: boolean;
  timestampUtc: string;
  durationMs: number;
  request?: UcpFlowRequestSnapshotDto | null;
  response?: UcpFlowResponseSnapshotDto | null;
  sessionId?: string | null;
  status?: string | null;
  orderId?: string | null;
  responseData?: unknown;
  errorCode?: string | null;
  errorMessage?: string | null;
}

export interface UcpFlowTestAddressDto {
  givenName?: string | null;
  familyName?: string | null;
  organization?: string | null;
  addressLine1?: string | null;
  addressLine2?: string | null;
  locality?: string | null;
  administrativeArea?: string | null;
  postalCode?: string | null;
  countryCode?: string | null;
  phone?: string | null;
}

export interface UcpFlowTestBuyerInfoDto {
  email?: string | null;
  phone?: string | null;
  billingAddress?: UcpFlowTestAddressDto | null;
  shippingAddress?: UcpFlowTestAddressDto | null;
  shippingSameAsBilling?: boolean | null;
}

export interface UcpFlowTestDiscountsDto {
  codes?: string[] | null;
}

export interface UcpFlowTestFulfillmentDestinationDto {
  type?: string | null;
  address?: UcpFlowTestAddressDto | null;
}

export interface UcpFlowTestFulfillmentGroupSelectionDto {
  id?: string | null;
  selectedOptionId?: string | null;
}

export interface UcpFlowTestFulfillmentMethodDto {
  type?: string | null;
  destinations?: UcpFlowTestFulfillmentDestinationDto[] | null;
  groups?: UcpFlowTestFulfillmentGroupSelectionDto[] | null;
}

export interface UcpFlowTestFulfillmentDto {
  methods?: UcpFlowTestFulfillmentMethodDto[] | null;
  groups?: UcpFlowTestFulfillmentGroupSelectionDto[] | null;
}

export interface UcpFlowTestItemOptionDto {
  name?: string | null;
  value?: string | null;
}

export interface UcpFlowTestItemInfoDto {
  id?: string | null;
  title?: string | null;
  price: number;
  imageUrl?: string | null;
  url?: string | null;
  options?: UcpFlowTestItemOptionDto[] | null;
}

export interface UcpFlowTestLineItemDto {
  id?: string | null;
  item?: UcpFlowTestItemInfoDto | null;
  quantity: number;
}

export interface UcpFlowTestPaymentInstrumentDto {
  type?: string | null;
  token?: string | null;
  data?: Record<string, unknown> | null;
}

export interface UcpFlowTestCreateSessionPayloadDto {
  lineItems?: UcpFlowTestLineItemDto[] | null;
  currency?: string | null;
  buyer?: UcpFlowTestBuyerInfoDto | null;
  discounts?: UcpFlowTestDiscountsDto | null;
  fulfillment?: UcpFlowTestFulfillmentDto | null;
}

export interface UcpFlowTestUpdateSessionPayloadDto {
  lineItems?: UcpFlowTestLineItemDto[] | null;
  buyer?: UcpFlowTestBuyerInfoDto | null;
  discounts?: UcpFlowTestDiscountsDto | null;
  fulfillment?: UcpFlowTestFulfillmentDto | null;
}

export interface UcpFlowTestCompleteSessionPayloadDto {
  paymentHandlerId?: string | null;
  paymentInstrument?: UcpFlowTestPaymentInstrumentDto | null;
}

export interface UcpTestManifestRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
}

export interface UcpTestCreateSessionRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
  request?: UcpFlowTestCreateSessionPayloadDto | null;
}

export interface UcpTestGetSessionRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
  sessionId: string;
}

export interface UcpTestUpdateSessionRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
  sessionId: string;
  request?: UcpFlowTestUpdateSessionPayloadDto | null;
}

export interface UcpTestCompleteSessionRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
  sessionId: string;
  dryRun?: boolean;
  request?: UcpFlowTestCompleteSessionPayloadDto | null;
}

export interface UcpTestCancelSessionRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
  sessionId: string;
}

export interface UcpTestGetOrderRequestDto {
  modeRequested?: string | null;
  agentId?: string | null;
  orderId: string;
}

// Country type for dropdowns
export interface CountryDto {
  code: string;
  name: string;
}

function buildAnalyticsUrl(
  endpoint: string,
  startDate: string,
  endDate: string,
  compareMode?: string,
  comparisonStartDate?: string,
  comparisonEndDate?: string,
  granularity?: TimeSeriesGranularity,
): string {
  const params = new URLSearchParams({ startDate, endDate });
  if (compareMode) params.set('compareMode', compareMode);
  if (comparisonStartDate) params.set('comparisonStartDate', comparisonStartDate);
  if (comparisonEndDate) params.set('comparisonEndDate', comparisonEndDate);
  if (granularity) params.set('granularity', granularity);
  return `reporting/${endpoint}?${params.toString()}`;
}

// API methods
export const MerchelloApi = {
  ping: () => apiGet<string>('ping'),

  // Store Settings
  getSettings: () => apiGet<StoreSettingsDto>('settings'),
  getStoreConfiguration: () => apiGet<StoreConfigurationDto>('settings/store-configuration'),
  changeStoreConfiguration: (request: ChangeStoreConfigurationDto) =>
    apiPatch<StoreConfigurationDto>('settings/store-configuration', request),
  getInvoiceNumberPreview: (template?: string | null, prefix?: string | null) => {
    const query = new URLSearchParams();
    if (template) query.set('template', template);
    if (prefix) query.set('prefix', prefix);
    const qs = query.toString();
    return apiGet<InvoiceNumberPreviewDto>(`settings/invoice-number-preview${qs ? `?${qs}` : ''}`);
  },
  switchStoreMode: (storeMode: StoreModeValue) =>
    apiPut<StoreConfigurationDto>('settings/store-mode', { storeMode }),
  getCurrencies: () => apiGet<CurrencyDto[]>('currencies'),
  getCountries: () => apiGet<CountryDto[]>('countries'),
  getSetupStatus: () => apiGet<StoreSetupStatusDto>('setup/status'),
  completeSetup: (request: CompleteStoreSetupDto) =>
    apiPost<CompleteStoreSetupResultDto>('setup/complete', request),
  skipSetup: () => apiPost<StoreSettingsDto>('setup/skip'),
  setGettingStartedDismissed: (dismissed: boolean) =>
    apiPost<boolean>('setup/getting-started', { dismissed }),
  installStarterKit: () => apiPost<InstallStarterKitResultDto>('setup/install-starter-kit'),
  // Upgrade Assistant (v1 -> v2)
  getUpgradeStatus: () => apiGet<UpgradeStatusDto>('upgrade/status'),
  runUpgradeAudit: () => apiGet<UpgradeAuditReportDto>('upgrade/audit'),
  getUpgradeUserGroups: () => apiGet<UpgradeUserGroupsResponseDto>('upgrade/user-groups'),
  grantUpgradeUserGroupsAccess: (request: GrantUserGroupsAccessDto) =>
    apiPost<GrantUserGroupsAccessResultDto>('upgrade/user-groups/grant', request),
  importUpgradeAppSettings: (request: ImportAppSettingsDto) =>
    apiPost<ImportAppSettingsResultDto>('upgrade/settings/import', request),
  encryptUpgradeLegacySecrets: () =>
    apiPost<EncryptLegacySecretsResultDto>('upgrade/secrets/encrypt'),
  handleUpgradeLegacyUnpaidInvoices: (request: HandleLegacyUnpaidInvoicesDto) =>
    apiPost<HandleLegacyUnpaidInvoicesResultDto>('upgrade/unpaid-invoices/handle', request),
  fixUpgradeWorldPayWebhookSecret: (request: FixWorldPayWebhookSecretDto) =>
    apiPost<boolean>('upgrade/providers/worldpay-webhook-secret', request),
  probeUpgradeSupplierSftpFingerprint: (request: ProbeSftpFingerprintDto) =>
    apiPost<ProbeSftpFingerprintResultDto>('upgrade/providers/sftp-fingerprint/probe', request),
  fixUpgradeSupplierSftpHostFingerprint: (request: FixSupplierSftpHostKeyDto) =>
    apiPost<boolean>('upgrade/providers/sftp-fingerprint/save', request),
  generateUpgradeDownloadSecret: () =>
    apiPost<GenerateDownloadSecretResultDto>('upgrade/download-secret/generate'),
  completeUpgrade: () => apiPost<UpgradeStatusDto>('upgrade/complete'),
  setUpgradeDismissed: (dismissed: boolean) =>
    apiPost<UpgradeStatusDto>('upgrade/dismiss', { dismissed }),
  getUcpFlowDiagnostics: () => apiGet<UcpFlowDiagnosticsDto>('ucp-test/diagnostics'),
  ucpTestManifest: (request: UcpTestManifestRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/manifest', request),
  ucpTestCreateSession: (request: UcpTestCreateSessionRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/sessions/create', request),
  ucpTestGetSession: (request: UcpTestGetSessionRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/sessions/get', request),
  ucpTestUpdateSession: (request: UcpTestUpdateSessionRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/sessions/update', request),
  ucpTestCompleteSession: (request: UcpTestCompleteSessionRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/sessions/complete', request),
  ucpTestCancelSession: (request: UcpTestCancelSessionRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/sessions/cancel', request),
  ucpTestGetOrder: (request: UcpTestGetOrderRequestDto) =>
    apiPost<UcpFlowStepResultDto>('ucp-test/orders/get', request),

  // Seed Data
  getSeedDataStatus: () => apiGet<SeedDataStatusDto>('seed-data/status'),
  installSeedData: () => apiPost<InstallSeedDataResultDto>('seed-data/install'),

  // ============================================
  // Tax Groups API
  // ============================================

  /** Get all tax groups */
  getTaxGroups: () => apiGet<TaxGroupDto[]>('tax-groups'),

  /** Get a single tax group by ID */
  getTaxGroup: (id: string) => apiGet<TaxGroupDto>(`tax-groups/${id}`),

  /** Create a new tax group */
  createTaxGroup: (data: CreateTaxGroupDto) =>
    apiPost<TaxGroupDto>('tax-groups', data),

  /** Update an existing tax group */
  updateTaxGroup: (id: string, data: UpdateTaxGroupDto) =>
    apiPut<TaxGroupDto>(`tax-groups/${id}`, data),

  /** Delete a tax group */
  deleteTaxGroup: (id: string) => apiDelete(`tax-groups/${id}`),

  /**
   * Preview tax calculation for a custom item.
   * Used by add-custom-item modal to show tax preview.
   */
  previewCustomItemTax: (request: PreviewCustomItemTaxRequestDto) =>
    apiPost<PreviewCustomItemTaxResultDto>('tax-groups/preview-custom-item', request),

  // ============================================
  // Tax Group Rates API (Geographic Tax Rates)
  // ============================================

  /** Get all geographic rates for a tax group */
  getTaxGroupRates: (taxGroupId: string) =>
    apiGet<TaxGroupRateDto[]>(`tax-groups/${taxGroupId}/rates`),

  /** Create a new geographic tax rate for a tax group */
  createTaxGroupRate: (taxGroupId: string, data: CreateTaxGroupRateDto) =>
    apiPost<TaxGroupRateDto>(`tax-groups/${taxGroupId}/rates`, data),

  /** Update an existing geographic tax rate */
  updateTaxGroupRate: (rateId: string, data: UpdateTaxGroupRateDto) =>
    apiPut<TaxGroupRateDto>(`tax-groups/rates/${rateId}`, data),

  /** Delete a geographic tax rate */
  deleteTaxGroupRate: (rateId: string) =>
    apiDelete(`tax-groups/rates/${rateId}`),

  // ============================================
  // Tax Providers API
  // ============================================

  /** Get all available tax providers */
  getTaxProviders: () =>
    apiGet<TaxProviderDto[]>('tax-providers'),

  /** Get the currently active tax provider */
  getActiveTaxProvider: () =>
    apiGet<TaxProviderDto>('tax-providers/active'),

  /** Get configuration fields for a tax provider */
  getTaxProviderFields: (alias: string) =>
    apiGet<TaxProviderFieldDto[]>(`tax-providers/${alias}/fields`),

  /** Activate a tax provider (only one can be active at a time) */
  activateTaxProvider: (alias: string) =>
    apiPut<{ message: string }>(`tax-providers/${alias}/activate`),

  /** Save tax provider configuration settings */
  saveTaxProviderSettings: (alias: string, settings: SaveTaxProviderSettingsDto) =>
    apiPut<{ message: string }>(`tax-providers/${alias}/settings`, settings),

  /** Test/validate a tax provider's configuration */
  testTaxProvider: (alias: string) =>
    apiPost<TestTaxProviderResultDto>(`tax-providers/${alias}/test`),

  // ============================================
  // Reviews & Review Providers API
  // ============================================

  /** Query reviews for backoffice moderation */
  getReviews: (params?: ReviewQueryParams) => {
    const query = new URLSearchParams();
    if (params?.status !== undefined) query.set("status", String(params.status));
    if (params?.productRootId) query.set("productRootId", params.productRootId);
    if (params?.rating !== undefined) query.set("rating", String(params.rating));
    if (params?.verifiedOnly) query.set("verifiedOnly", "true");
    if (params?.withPhotosOnly) query.set("withPhotosOnly", "true");
    if (params?.search) query.set("search", params.search);
    if (params?.sortBy) query.set("sortBy", params.sortBy);
    if (params?.page !== undefined) query.set("page", String(params.page));
    if (params?.pageSize !== undefined) query.set("pageSize", String(params.pageSize));
    const qs = query.toString();
    return apiGet<ReviewAdminPageDto>(qs ? `reviews?${qs}` : "reviews");
  },

  /** Get store-wide review moderation KPI summary */
  getReviewsSummary: () =>
    apiGet<StoreReviewSummaryDto>("reviews/summary"),

  /** Get a single review by ID */
  getReview: (id: string) =>
    apiGet<ReviewAdminDto>(`reviews/${id}`),

  /** Update a single review's moderation status */
  moderateReview: (id: string, status: ReviewStatusValue) =>
    apiPut<ReviewAdminDto>(`reviews/${id}/status`, { status }),

  /** Bulk update moderation status */
  bulkModerateReviews: (reviewIds: string[], status: ReviewStatusValue) =>
    apiPost<{ updatedCount: number }>("reviews/bulk-status", { reviewIds, status }),

  /** Save or clear a public merchant reply on a review */
  saveReviewReply: (id: string, request: { reply?: string | null; authorName?: string | null }) =>
    apiPut<ReviewAdminDto>(`reviews/${id}/reply`, request),

  /** Delete a single review */
  deleteReview: (id: string) =>
    apiDelete<void>(`reviews/${id}`),

  /** Bulk delete reviews */
  bulkDeleteReviews: (reviewIds: string[]) =>
    apiPost<{ deletedCount: number }>("reviews/bulk-delete", { reviewIds }),

  /** Get all discovered review providers */
  getReviewProviders: () =>
    apiGet<ReviewProviderDto[]>("review-providers"),

  /** Get configuration fields for a review provider */
  getReviewProviderFields: (alias: string) =>
    apiGet<ReviewProviderFieldDto[]>(`review-providers/${alias}/fields`),

  /** Activate a review provider */
  activateReviewProvider: (alias: string) =>
    apiPut<{ message: string }>(`review-providers/${alias}/activate`),

  /** Save encrypted settings for a review provider */
  saveReviewProviderSettings: (alias: string, settings: { configuration?: Record<string, string>; useGlobalConfiguration?: boolean }) =>
    apiPut<{ message: string }>(`review-providers/${alias}/settings`, settings),

  /** Test review provider connectivity */
  testReviewProvider: (alias: string) =>
    apiPost<TestReviewProviderResultDto>(`review-providers/${alias}/test`),

  // ============================================
  // Shipping Tax Overrides API
  // ============================================

  /** Get all shipping tax overrides */
  getShippingTaxOverrides: () =>
    apiGet<ShippingTaxOverrideDto[]>('shipping-tax-overrides'),

  /** Get a single shipping tax override by ID */
  getShippingTaxOverride: (id: string) =>
    apiGet<ShippingTaxOverrideDto>(`shipping-tax-overrides/${id}`),

  /** Create a new shipping tax override */
  createShippingTaxOverride: (data: CreateShippingTaxOverrideDto) =>
    apiPost<ShippingTaxOverrideDto>('shipping-tax-overrides', data),

  /** Update an existing shipping tax override */
  updateShippingTaxOverride: (id: string, data: UpdateShippingTaxOverrideDto) =>
    apiPut<ShippingTaxOverrideDto>(`shipping-tax-overrides/${id}`, data),

  /** Delete a shipping tax override */
  deleteShippingTaxOverride: (id: string) =>
    apiDelete(`shipping-tax-overrides/${id}`),

  // Orders API
  getOrders: (params?: OrderListParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<OrderPageDto>(`orders${queryString ? `?${queryString}` : ''}`);
  },
  getOrder: (id: string) => apiGet<OrderDetailDto>(`orders/${id}`),
  getFulfillmentOrder: (orderId: string) =>
    apiGet<FulfillmentOrderLookupDto>(`orders/fulfillment-orders/${encodeURIComponent(orderId)}`),
  getShipment: (shipmentId: string) =>
    apiGet<ShipmentDetailDto>(`shipments/${encodeURIComponent(shipmentId)}`),
  addInvoiceNote: (invoiceId: string, data: AddInvoiceNoteDto) =>
    apiPost<InvoiceNoteDto>(`orders/${invoiceId}/notes`, data),
  updateBillingAddress: (invoiceId: string, address: AddressDto) =>
    apiPut<AddressDto>(`orders/${invoiceId}/billing-address`, address),
  updateShippingAddress: (invoiceId: string, address: AddressDto) =>
    apiPut<AddressDto>(`orders/${invoiceId}/shipping-address`, address),
  updatePurchaseOrder: (invoiceId: string, purchaseOrder: string | null) =>
    apiPut<{ purchaseOrder: string | null }>(`orders/${invoiceId}/purchase-order`, { purchaseOrder }),
  updateOrderExtendedDataProperty: (invoiceId: string, alias: string, value: string | null) =>
    apiPut<Record<string, unknown>>(`orders/${invoiceId}/extended-data`, { alias, value }),
  getOrderStats: () => apiGet<OrderStatsDto>('orders/stats'),
  getDashboardStats: () => apiGet<DashboardStatsDto>('orders/dashboard-stats'),

  /** Create a manual order from the admin backoffice */
  createManualOrder: (request: CreateManualOrderDto) =>
    apiPost<CreateManualOrderResultDto>('orders/manual', request),

  /** Search for customers by email or name (returns matching customers with their past shipping addresses) */
  searchCustomers: (email?: string, name?: string) => {
    const params = new URLSearchParams();
    if (email) params.set('email', email);
    if (name) params.set('name', name);
    const query = params.toString();
    return apiGet<CustomerLookupResultDto[]>(`orders/customer-lookup${query ? `?${query}` : ''}`);
  },

  /** Product variant autocomplete for add custom item in order edit (search by name or SKU) */
  searchOrderProducts: (query: string, limit: number = 10) => {
    const params = new URLSearchParams();
    params.set('query', query);
    params.set('limit', limit.toString());
    return apiGet<OrderProductAutocompleteDto[]>(`orders/product-autocomplete?${params.toString()}`);
  },

  /** Get all orders for a customer by their billing email address */
  getCustomerOrders: (email: string) =>
    apiGet<OrderListItemDto[]>(`orders/customer/${encodeURIComponent(email)}`),

  // Address Lookup (Backoffice) API
  /** Get address lookup configuration for the backoffice order creation UI */
  getOrderAddressLookupConfig: () =>
    apiGet<AddressLookupClientConfigDto>('orders/address-lookup/config'),

  /** Get address lookup suggestions for a query (backoffice - no rate limiting) */
  getOrderAddressLookupSuggestions: (request: AddressLookupSuggestionsRequestDto) =>
    apiPost<AddressLookupSuggestionsResponseDto>('orders/address-lookup/suggestions', request),

  /** Resolve an address lookup suggestion into a full address (backoffice - no rate limiting) */
  resolveOrderAddressLookup: (request: AddressLookupResolveRequestDto) =>
    apiPost<AddressLookupResolveResponseDto>('orders/address-lookup/resolve', request),

  /** Export orders within a date range for CSV generation */
  exportOrders: (request: ExportOrderDto) =>
    apiPost<OrderExportItemDto[]>('orders/export', request),

  /** Download a single order's PDF invoice */
  downloadOrderInvoicePdf: (invoiceId: string, templateAlias?: string | null) => {
    const qs = templateAlias ? `?templateAlias=${encodeURIComponent(templateAlias)}` : '';
    return apiDownloadBlob('GET', `orders/${invoiceId}/invoice-pdf${qs}`, `Invoice-${invoiceId}.pdf`);
  },

  /** Download a single fulfillment order's PDF packing slip */
  downloadOrderPackingSlipPdf: (orderId: string, hidePrices = true, templateAlias?: string | null) => {
    const query = new URLSearchParams({ hidePrices: String(hidePrices) });
    if (templateAlias) query.set('templateAlias', templateAlias);
    return apiDownloadBlob('GET', `orders/${orderId}/packing-slip-pdf?${query.toString()}`, `PackingSlip-${orderId}.pdf`);
  },

  /** Batch-print selected invoices/orders with a chosen print template */
  batchPrintOrders: (request: BatchPrintOrdersDto) =>
    apiDownloadBlob('POST', 'orders/batch-print', 'Orders-Print.pdf', request),

  /** Batch-export selected invoices/orders with a chosen export template */
  batchExportOrders: (request: BatchExportOrdersDto) =>
    apiDownloadBlob('POST', 'orders/batch-export', 'Orders-Export.csv', request),

  // Custom Order Sub-Statuses
  getCustomOrderStatuses: () => apiGet<CustomOrderStatusDto[]>('custom-order-statuses'),
  createCustomOrderStatus: (data: CreateCustomOrderStatusDto) =>
    apiPost<CustomOrderStatusDto>('custom-order-statuses', data),
  updateCustomOrderStatus: (id: string, data: UpdateCustomOrderStatusDto) =>
    apiPut<CustomOrderStatusDto>(`custom-order-statuses/${id}`, data),
  deleteCustomOrderStatus: (id: string) => apiDelete(`custom-order-statuses/${id}`),
  reorderCustomOrderStatuses: (orderedIds: string[]) =>
    apiPut<void>('custom-order-statuses/reorder', { orderedIds }),
  assignOrderCustomStatus: (orderId: string, data: AssignCustomOrderStatusDto) =>
    apiPut<CustomOrderStatusDto | undefined>(`orders/${orderId}/custom-status`, data),

  /** Put an order on hold until staff release it. */
  placeOrderHold: (orderId: string, data: PlaceOrderHoldDto) =>
    apiPost<OrderHoldResultDto>(`orders/${orderId}/hold`, data),
  /** Release an order that is on hold. Answers 409 when the order changed since it was read. */
  releaseOrderHold: (orderId: string, data: ReleaseOrderHoldDto) =>
    apiPost<OrderHoldResultDto>(`orders/${orderId}/hold/release`, data),

  // Print & Export Document Templates
  getDocumentTemplates: (templateType?: DocumentTemplateType) => {
    const qs = templateType !== undefined ? `?templateType=${templateType}` : '';
    return apiGet<DocumentTemplateDto[]>(`document-templates${qs}`);
  },
  getDocumentTemplateTokens: () =>
    apiGet<DocumentTemplateTokenDto[]>('document-templates/tokens'),
  getDocumentTemplateCsvColumns: () =>
    apiGet<string[]>('document-templates/csv-columns'),
  createDocumentTemplate: (data: CreateDocumentTemplateDto) =>
    apiPost<DocumentTemplateDto>('document-templates', data),
  updateDocumentTemplate: (id: string, data: UpdateDocumentTemplateDto) =>
    apiPut<DocumentTemplateDto>(`document-templates/${id}`, data),
  resetDocumentTemplate: (alias: string) =>
    apiPost<DocumentTemplateDto>(`document-templates/${encodeURIComponent(alias)}/reset`),
  previewDocumentTemplate: (data: PreviewDocumentTemplateDto) =>
    apiDownloadBlob('POST', 'document-templates/preview', 'Document-Preview.pdf', data),
  deleteDocumentTemplate: (id: string) => apiDelete(`document-templates/${id}`),

  /** Soft-delete multiple orders/invoices */
  deleteOrders: (ids: string[]) =>
    apiPost<DeleteOrdersResultDto>('orders/delete', { ids }),

  /** Cancel an invoice and all its unfulfilled orders */
  cancelInvoice: (invoiceId: string, reason: string) =>
    apiPost<{ success: boolean; cancelledOrderCount: number; errorMessage?: string }>(
      `orders/${invoiceId}/cancel`,
      { reason }
    ),

  // Order Ops Cockpit API
  getOrderFilterOptions: () => apiGet<OrderFilterOptionsDto>('orders/filter-options'),
  getOrderTags: (search?: string, limit: number = 50) => {
    const params = new URLSearchParams();
    if (search) params.set('search', search);
    if (limit > 0) params.set('limit', String(limit));
    const qs = params.toString();
    return apiGet<string[]>(`orders/tags${qs ? `?${qs}` : ''}`);
  },
  archiveOrder: (invoiceId: string, isArchived: boolean) =>
    apiPut<{ isArchived: boolean; archivedAtUtc?: string | null }>(`orders/${invoiceId}/archive`, { isArchived }),
  getOrderEmailDeliveries: (invoiceId: string) =>
    apiGet<OrderEmailDeliveryDto[]>(`orders/${invoiceId}/email-deliveries`),
  resendOrderEmail: (invoiceId: string, request: ResendOrderEmailDto) =>
    apiPost<ResendOrderEmailResultDto>(`orders/${invoiceId}/resend-email`, request),
  duplicateOrder: (invoiceId: string) =>
    apiPost<DuplicateOrderResultDto>(`orders/${invoiceId}/duplicate`, {}),
  bulkUpdateOrderTags: (request: BulkOrderTagsDto) =>
    apiPost<BulkOrderActionResultDto>('orders/bulk/tags', request),
  bulkArchiveOrders: (request: BulkOrderArchiveDto) =>
    apiPost<BulkOrderActionResultDto>('orders/bulk/archive', request),
  bulkFulfillOrders: (request: BulkOrderFulfillDto) =>
    apiPost<BulkOrderActionResultDto>('orders/bulk/fulfill', request),
  bulkCaptureOrders: (request: BulkOrderCaptureDto) =>
    apiPost<BulkOrderActionResultDto>('orders/bulk/capture', request),
  bulkAssignOrderCustomStatus: (request: BulkOrderCustomStatusDto) =>
    apiPost<BulkOrderActionResultDto>('orders/bulk/custom-status', request),
  bulkCancelOrders: (request: BulkOrderCancelDto) =>
    apiPost<BulkOrderActionResultDto>('orders/bulk/cancel', request),

  // Invoice Editing API
  /** Get invoice data prepared for editing */
  getInvoiceForEdit: (invoiceId: string) =>
    apiGet<InvoiceForEditDto>(`orders/${invoiceId}/edit`),

  /** Edit an invoice (update quantities, apply discounts, add custom items) */
  editInvoice: (invoiceId: string, request: EditInvoiceDto) =>
    apiPut<EditInvoiceResultDto>(`orders/${invoiceId}/edit`, request),

  /** Preview calculated totals for proposed invoice changes without persisting.
   * This is the single source of truth for all invoice calculations.
   * Frontend should call this instead of calculating locally. */
  previewInvoiceEdit: (invoiceId: string, request: EditInvoiceDto) =>
    apiPost<PreviewEditResultDto>(`orders/${invoiceId}/preview-edit`, request),

  /** Preview calculated discount amount for a line item.
   * This is the single source of truth for discount calculations.
   * Frontend should call this instead of calculating locally. */
  previewDiscount: (request: PreviewDiscountRequestDto) =>
    apiPost<PreviewDiscountResultDto>('orders/preview-discount', request),

  // Fulfillment API
  /** Get fulfillment summary for an invoice (used in fulfillment dialog) */
  getFulfillmentSummary: (invoiceId: string) =>
    apiGet<FulfillmentSummaryDto>(`orders/${invoiceId}/fulfillment-summary`),

  /** Explicitly release an order to Supplier Direct fulfilment. */
  releaseOrderFulfillment: (orderId: string, isConfirmedNotReceived = false) =>
    apiPost<ReleaseFulfillmentResultDto>(
      `orders/${orderId}/fulfillment/release${isConfirmedNotReceived ? "?isConfirmedNotReceived=true" : ""}`,
    ),

  /** Retry a failed fulfilment submission for an order. */
  retryOrderFulfillment: (orderId: string, isConfirmedNotReceived = false) =>
    apiPost<RetryFulfillmentResultDto>(
      `orders/${orderId}/fulfillment/retry${isConfirmedNotReceived ? "?isConfirmedNotReceived=true" : ""}`,
    ),

  /** Create a shipment for an order */
  createShipment: (orderId: string, request: CreateShipmentDto) =>
    apiPost<ShipmentDetailDto>(`orders/${orderId}/shipments`, request),

  /** Update shipment tracking information */
  updateShipment: (shipmentId: string, request: UpdateShipmentDto) =>
    apiPut<ShipmentDetailDto>(`shipments/${shipmentId}`, request),

  /** Update shipment status (e.g., Preparing -> Shipped -> Delivered) */
  updateShipmentStatus: (shipmentId: string, request: UpdateShipmentStatusDto) =>
    apiPut<ShipmentDetailDto>(`shipments/${shipmentId}/status`, request),

  /** Delete a shipment (releases items back to unfulfilled) */
  deleteShipment: (shipmentId: string) =>
    apiDelete(`shipments/${shipmentId}`),

  // ============================================
  // Outstanding Invoices API
  // ============================================

  /** Get paginated outstanding invoices across all customers */
  getOutstandingInvoices: (params?: {
    page?: number;
    pageSize?: number;
    accountCustomersOnly?: boolean;
    overdueOnly?: boolean;
    dueWithinDays?: number;
    search?: string;
    customerId?: string;
    sortBy?: string;
    sortDirection?: string;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<{
      items: OrderListItemDto[];
      page: number;
      pageSize: number;
      totalItems: number;
      totalPages: number;
    }>(`orders/outstanding${queryString ? `?${queryString}` : ''}`);
  },

  /** Batch mark multiple invoices as paid */
  batchMarkAsPaid: (data: {
    invoiceIds: string[];
    paymentMethod: string;
    reference?: string | null;
    dateReceived?: string | null;
    idempotencyKey?: string | null;
  }) => apiPost<{
    successCount: number;
    messages: string[];
    paymentIds: string[];
  }>('orders/batch-mark-paid', data),

  /** Get outstanding balance summary for a customer */
  getCustomerOutstandingBalance: (customerId: string) =>
    apiGet<OutstandingBalanceDto>(`customers/${customerId}/outstanding`),

  /** Get outstanding invoices for a specific customer */
  getCustomerOutstandingInvoices: (customerId: string) =>
    apiGet<OrderListItemDto[]>(`customers/${customerId}/outstanding/invoices`),

  /** Download a customer statement PDF */
  downloadCustomerStatement: async (
    customerId: string,
    periodStart?: string,
    periodEnd?: string
  ): Promise<{ blob?: Blob; filename?: string; omittedInvoiceCount?: number; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const requestHeaders = { ...(headers as Record<string, string>) };
      delete requestHeaders['Content-Type'];
      delete requestHeaders['content-type'];
      const baseUrl = apiConfig.baseUrl || '';
      const params = new URLSearchParams();
      if (periodStart) params.append('periodStart', periodStart);
      if (periodEnd) params.append('periodEnd', periodEnd);
      const queryString = params.toString();
      const url = `${baseUrl}${API_BASE}/customers/${customerId}/statement${queryString ? `?${queryString}` : ''}`;

      const response = await apiFetch(url, {
        method: 'GET',
        credentials: apiConfig.credentials,
        headers: requestHeaders,
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const contentType = response.headers.get('content-type') || '';
      const blob = await response.blob();
      if (blob.size === 0 || (contentType && !contentType.includes('application/pdf') && !contentType.includes('application/octet-stream'))) {
        return { error: new Error('Invalid statement PDF response received from server.') };
      }

      const filename = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        'statement.pdf'
      );
      const omittedInvoiceCount = Number(response.headers.get('x-merchello-statement-omitted-invoices')) || 0;

      return { blob, filename, omittedInvoiceCount };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  // ============================================
  // Payment Providers API
  // ============================================

  /** Get all available payment providers (discovered from assemblies) */
  getAvailablePaymentProviders: () =>
    apiGet<PaymentProviderDto[]>('payment-providers/available'),

  /** Get all configured payment provider settings */
  getPaymentProviders: () =>
    apiGet<PaymentProviderSettingDto[]>('payment-providers'),

  /** Get a specific payment provider setting by ID */
  getPaymentProvider: (id: string) =>
    apiGet<PaymentProviderSettingDto>(`payment-providers/${id}`),

  /** Get configuration fields for a payment provider */
  getPaymentProviderFields: (alias: string) =>
    apiGet<PaymentProviderFieldDto[]>(`payment-providers/${alias}/fields`),

  /** Create/enable a payment provider */
  createPaymentProvider: (data: CreatePaymentProviderDto) =>
    apiPost<PaymentProviderSettingDto>('payment-providers', data),

  /** Update a payment provider setting */
  updatePaymentProvider: (id: string, data: UpdatePaymentProviderDto) =>
    apiPut<PaymentProviderSettingDto>(`payment-providers/${id}`, data),

  /** Delete a payment provider setting */
  deletePaymentProvider: (id: string) =>
    apiDelete(`payment-providers/${id}`),

  /** Toggle payment provider enabled status */
  togglePaymentProvider: (id: string, isEnabled: boolean) =>
    apiPut<PaymentProviderSettingDto>(`payment-providers/${id}/toggle`, { isEnabled }),

  /** Reorder payment providers */
  reorderPaymentProviders: (orderedIds: string[]) =>
    apiPut<void>('payment-providers/reorder', { orderedIds }),

  /** Test a payment provider configuration */
  testPaymentProvider: (
    settingId: string,
    request: TestPaymentProviderDto,
    storeIdOverride?: string,
  ) =>
    apiPost<TestPaymentProviderResultDto>(
      `payment-providers/${settingId}/test`,
      request,
      storeIdOverride ? { storeIdOverride } : undefined,
    ),

  /** Process a test payment (for hosted fields/widget integration types) */
  processTestPayment: (settingId: string, request: ProcessTestPaymentDto) =>
    apiPost<PaymentResultDto>(`payment-providers/${settingId}/test/process-payment`, request),

  /** Get express checkout client configuration for testing */
  getTestExpressConfig: (settingId: string, methodAlias: string, amount: number = 100) =>
    apiGet<ExpressCheckoutClientConfigDto>(`payment-providers/${settingId}/test/express-config?methodAlias=${methodAlias}&amount=${amount}`),

  /** Get available webhook event templates for simulation */
  getWebhookEventTemplates: (settingId: string) =>
    apiGet<WebhookEventTemplateDto[]>(`payment-providers/${settingId}/test/webhook-events`),

  /** Simulate a webhook event for testing */
  simulateWebhook: (settingId: string, request: SimulateWebhookDto) =>
    apiPost<WebhookSimulationResultDto>(`payment-providers/${settingId}/test/simulate-webhook`, request),

  /** Test payment link generation for a provider */
  testPaymentLink: (settingId: string, request: { amount: number }) =>
    apiPost<{ success: boolean; paymentUrl?: string; errorMessage?: string }>(`payment-providers/${settingId}/test/payment-link`, request),

  /** Test vault setup session creation */
  testVaultSetup: (settingId: string, request: Record<string, unknown>) =>
    apiPost<{ success: boolean; setupSessionId?: string; clientSecret?: string; redirectUrl?: string; providerCustomerId?: string; errorMessage?: string }>(`payment-providers/${settingId}/test/vault-setup`, request),

  /** Test vault setup confirmation */
  testVaultConfirm: (settingId: string, request: { setupSessionId: string; paymentMethodToken?: string; providerCustomerId?: string }) =>
    apiPost<{ success: boolean; providerMethodId?: string; providerCustomerId?: string; displayLabel?: string; cardBrand?: string; last4?: string; expiryMonth?: number; expiryYear?: number; errorMessage?: string }>(`payment-providers/${settingId}/test/vault-confirm`, request),

  /** Test charging a vaulted payment method */
  testVaultCharge: (settingId: string, request: { providerMethodId: string; providerCustomerId?: string; amount: number; currencyCode: string }) =>
    apiPost<{ success: boolean; transactionId?: string; errorMessage?: string }>(`payment-providers/${settingId}/test/vault-charge`, request),

  /** Delete a vaulted payment method (for testing) */
  testVaultDelete: (settingId: string, providerMethodId: string) =>
    apiDelete(`payment-providers/${settingId}/test/vault/${providerMethodId}`),

  /** Get checkout preview showing which payment methods will appear and their deduplication status */
  getCheckoutPaymentPreview: () =>
    apiGet<CheckoutPaymentPreviewDto>('payment-providers/checkout-preview'),

  // ============================================
  // Payment Method Settings API
  // ============================================

  /** Get all payment methods for a provider with their settings */
  getPaymentProviderMethods: (providerSettingId: string) =>
    apiGet<PaymentMethodSettingDto[]>(`payment-providers/${providerSettingId}/methods`),

  /** Update a payment method setting (enable/disable) */
  updatePaymentMethodSetting: (providerSettingId: string, methodAlias: string, data: UpdatePaymentMethodSettingDto) =>
    apiPut<PaymentMethodSettingDto[]>(`payment-providers/${providerSettingId}/methods/${methodAlias}`, data),

  /** Reorder payment methods for a provider */
  reorderPaymentMethods: (providerSettingId: string, orderedMethodAliases: string[]) =>
    apiPut<void>(`payment-providers/${providerSettingId}/methods/reorder`, orderedMethodAliases),

  // ============================================
  // Payments API
  // ============================================

  /** Get all payments for an invoice */
  getInvoicePayments: (invoiceId: string) =>
    apiGet<PaymentDto[]>(`invoices/${invoiceId}/payments`),

  /** Get payment status for an invoice */
  getPaymentStatus: (invoiceId: string) =>
    apiGet<PaymentStatusDto>(`invoices/${invoiceId}/payment-status`),

  /** Get a specific payment by ID */
  getPayment: (id: string) =>
    apiGet<PaymentDto>(`payments/${id}`),

  /** Record a manual/offline payment */
  recordManualPayment: (invoiceId: string, data: RecordManualPaymentDto) =>
    apiPost<PaymentDto>(`invoices/${invoiceId}/payments/manual`, data),

  /** Get form fields for manual payments (payment method options, etc.) */
  getManualPaymentFormFields: () =>
    apiGet<CheckoutFormFieldDto[]>('payments/manual/form-fields'),

  /** Process a refund */
  processRefund: (paymentId: string, data: ProcessRefundDto) =>
    apiPost<PaymentDto>(`payments/${paymentId}/refund`, data),

  /** Preview a refund calculation without processing it */
  previewRefund: (paymentId: string, data?: PreviewRefundRequestDto) =>
    apiPost<RefundPreviewDto>(`payments/${paymentId}/preview-refund`, data ?? {}),

  /** Record what became of a refund without a clear answer, or send it again */
  resolveUnconfirmedRefund: (paymentId: string, refundId: string, action: UnconfirmedRefundAction) =>
    apiPost<void>(`payments/${paymentId}/unconfirmed-refunds/${refundId}/resolve`, { action }),

  /** Capture an authorized payment (full or partial) */
  capturePayment: (paymentId: string, data?: CapturePaymentDto) =>
    apiPost<PaymentDto>(`payments/${paymentId}/capture`, data ?? {}),

  /** Void/release an authorized payment prior to capture */
  voidPayment: (paymentId: string, data?: VoidPaymentDto) =>
    apiPost<PaymentDto>(`payments/${paymentId}/void`, data ?? {}),

  /** Manually resolve an open payment dispute (won/lost) or mark a lost chargeback as won on appeal */
  resolvePaymentDispute: (paymentId: string, data: ResolvePaymentDisputeDto) =>
    apiPost<PaymentDto>(`payments/${paymentId}/dispute/resolve`, data),

  // ============================================
  // Payment Links API
  // ============================================

  /** Get payment providers that support payment links */
  getPaymentLinkProviders: () =>
    apiGet<PaymentLinkProviderDto[]>('payment-links/providers'),

  /** Create a payment link for an invoice */
  createPaymentLink: (data: CreatePaymentLinkDto) =>
    apiPost<PaymentLinkInfoDto>('payment-links', data),

  /** Get the current payment link for an invoice */
  getPaymentLink: (invoiceId: string) =>
    apiGet<PaymentLinkInfoDto>(`invoices/${invoiceId}/payment-link`),

  /** Deactivate the payment link for an invoice */
  deactivatePaymentLink: (invoiceId: string) =>
    apiPost<{ success: boolean }>(`invoices/${invoiceId}/payment-link/deactivate`),

  /** Allow another payment although an earlier one was never confirmed */
  allowAnotherPayment: (invoiceId: string, holdId: string) =>
    apiPost<{ success: boolean }>(`invoices/${invoiceId}/payment-link/allow-another-payment`, { holdId }),

  /** Confirm that a payment link was closed at the gateway */
  confirmPaymentLinkClosed: (invoiceId: string, linkId: string) =>
    apiPost<{ success: boolean }>(`invoices/${invoiceId}/payment-link/confirm-closed`, { linkId }),

  // ============================================
  // Shipping Providers API
  // ============================================

  /** Get all available shipping providers (discovered from assemblies) */
  getAvailableShippingProviders: () =>
    apiGet<ShippingProviderDto[]>('shipping-providers/available'),

  /** Get all configured shipping provider settings */
  getShippingProviders: () =>
    apiGet<ShippingProviderConfigurationDto[]>('shipping-providers'),

  /** Get a specific shipping provider configuration by ID */
  getShippingProvider: (id: string) =>
    apiGet<ShippingProviderConfigurationDto>(`shipping-providers/${id}`),

  /** Get configuration fields for a shipping provider */
  getShippingProviderFields: (key: string) =>
    apiGet<ShippingProviderFieldDto[]>(`shipping-providers/${key}/fields`),

  /** Create/enable a shipping provider */
  createShippingProvider: (data: CreateShippingProviderDto) =>
    apiPost<ShippingProviderConfigurationDto>('shipping-providers', data),

  /** Update a shipping provider configuration */
  updateShippingProvider: (id: string, data: UpdateShippingProviderDto) =>
    apiPut<ShippingProviderConfigurationDto>(`shipping-providers/${id}`, data),

  /** Delete a shipping provider configuration */
  deleteShippingProvider: (id: string) =>
    apiDelete(`shipping-providers/${id}`),

  /** Toggle shipping provider enabled status */
  toggleShippingProvider: (id: string, isEnabled: boolean) =>
    apiPut<ShippingProviderConfigurationDto>(`shipping-providers/${id}/toggle`, { isEnabled }),

  /** Reorder shipping providers */
  reorderShippingProviders: (orderedIds: string[]) =>
    apiPut<void>('shipping-providers/reorder', { orderedIds }),

  /** Get method configuration fields and capabilities for a shipping provider */
  getShippingProviderMethodConfig: (providerKey: string) =>
    apiGet<ProviderMethodConfigDto>(`shipping-providers/${providerKey}/method-config`),

  /** Get providers available for adding shipping methods to a warehouse */
  getAvailableProvidersForWarehouse: () =>
    apiGet<AvailableProviderDto[]>('shipping-providers/available-for-warehouse'),

  /** Test a shipping provider configuration with sample data */
  testShippingProvider: (configurationId: string, request: TestShippingProviderDto) =>
    apiPost<TestShippingProviderResultDto>(`shipping-providers/${configurationId}/test`, request),

  // ============================================
  // Products API
  // ============================================

  /** Get paginated list of products */
  getProducts: (params?: ProductListParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<ProductPageDto>(`products${queryString ? `?${queryString}` : ''}`);
  },

  /** Get all product types for filtering */
  getProductTypes: () => apiGet<ProductTypeDto[]>('products/types'),

  /** Create a new product type */
  createProductType: (data: { name: string }) =>
    apiPost<ProductTypeDto>('products/types', data),

  /** Update an existing product type */
  updateProductType: (id: string, data: { name: string }) =>
    apiPut<ProductTypeDto>(`products/types/${id}`, data),

  /** Delete a product type */
  deleteProductType: (id: string) =>
    apiDelete(`products/types/${id}`),

  /** Get all product collections with product counts */
  getProductCollections: () => apiGet<ProductCollectionDto[]>('products/collections'),

  /** Get full detail for a single product collection */
  getProductCollectionDetail: (id: string) =>
    apiGet<ProductCollectionDetailDto>(`products/collections/${id}`),

  /** Create a new product collection */
  createProductCollection: (data: CreateProductCollectionDto) =>
    apiPost<ProductCollectionDetailDto>('products/collections', data),

  /** Update a product collection */
  updateProductCollection: (id: string, data: UpdateProductCollectionDto) =>
    apiPut<ProductCollectionDetailDto>(`products/collections/${id}`, data),

  /** Delete a product collection */
  deleteProductCollection: (id: string) =>
    apiDelete(`products/collections/${id}`),

  /** Get paginated products belonging to a collection */
  getCollectionProducts: (
    id: string,
    params?: {
      page?: number;
      pageSize?: number;
      search?: string;
      sortOrder?: CollectionSortOrder;
    },
  ) => {
    const query = new URLSearchParams();
    if (params?.page) query.set("page", String(params.page));
    if (params?.pageSize) query.set("pageSize", String(params.pageSize));
    if (params?.search?.trim()) query.set("search", params.search.trim());
    if (params?.sortOrder) query.set("sortOrder", params.sortOrder);
    const qs = query.toString();
    return apiGet<CollectionProductsPageDto>(`products/collections/${id}/products${qs ? `?${qs}` : ""}`);
  },

  /** Add product roots to a manual collection */
  addProductsToCollection: (id: string, productRootIds: string[]) =>
    apiPost<CollectionProductMutationResultDto>(`products/collections/${id}/products`, { productRootIds }),

  /** Remove a single product root from a manual collection */
  removeProductFromCollection: (id: string, productRootId: string) =>
    apiDelete<CollectionProductMutationResultDto>(`products/collections/${id}/products/${productRootId}`),

  /** Persist manual Featured sort order for products inside a collection */
  reorderCollectionProducts: (id: string, orderedProductRootIds: string[]) =>
    apiPut<void>(`products/collections/${id}/products/reorder`, { orderedProductRootIds }),

  /** Preview matching products for smart collection rules before saving */
  previewSmartCollectionRules: (data: PreviewSmartCollectionRulesDto) =>
    apiPost<SmartCollectionPreviewResultDto>('products/collections/preview-rules', data),

  /** Refresh materialized memberships for an automated collection */
  refreshSmartCollection: (id: string) =>
    apiPost<SmartCollectionRefreshResultDto>(`products/collections/${id}/refresh`, {}),

  /** Get product option settings (available type and UI aliases) */
  getProductOptionSettings: () => apiGet<ProductOptionSettingsDto>('settings/product-options'),

  /** Get description editor settings (DataType key for TipTap rich text editor) */
  getDescriptionEditorSettings: () => apiGet<DescriptionEditorSettingsDto>('settings/description-editor'),

  /** Get available Element Types for product content properties */
  getElementTypes: () => apiGet<ElementTypeListItemDto[]>('products/element-types'),

  /** Get the Element Type structure for product content properties by alias */
  getProductElementType: (alias: string) =>
    apiGet<ElementTypeDto | null>(`products/element-type?alias=${encodeURIComponent(alias)}`),

  /** Get available product views for the view selection dropdown */
  getProductViews: () => apiGet<ProductViewDto[]>('products/views'),

  /** Get Google Shopping categories for autocomplete (country resolved by backend settings). */
  getGoogleShoppingCategories: (params?: {
    query?: string;
    countryCode?: string;
    limit?: number;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<GoogleShoppingCategoryResultDto>(`products/google-shopping-categories${queryString ? `?${queryString}` : ''}`);
  },

  /** Get full product root with all variants and options */
  getProductDetail: (id: string) => apiGet<ProductRootDetailDto>(`products/${id}`),

  /** Create new product root with default variant */
  createProduct: (request: CreateProductRootDto) =>
    apiPost<ProductRootDetailDto>('products', request),

  /** Update product root */
  updateProduct: (id: string, request: UpdateProductRootDto) =>
    apiPut<ProductRootDetailDto>(`products/${id}`, request),

  /** Delete product root and all variants */
  deleteProduct: (id: string) => apiDelete(`products/${id}`),

  /** Deep-clone a product root into a new Draft product */
  cloneProduct: (id: string, request?: CloneProductDto) =>
    apiPost<ProductRootDetailDto>(`products/${id}/clone`, request ?? {}),

  /** Apply bulk catalog edits across multiple product roots */
  bulkEditProducts: (request: BulkEditProductsDto) =>
    apiPost<BulkEditProductsResultDto>('products/bulk-edit', request),

  /** Get normalized product tags with usage counts for autocomplete and filtering */
  getProductTags: (search?: string, limit = 50) => {
    const params = new URLSearchParams({ limit: String(limit) });
    if (search) params.set('search', search);
    return apiGet<ProductTagDto[]>(`products/tags?${params.toString()}`);
  },

  /** Get distinct product vendors for autocomplete and filtering */
  getProductVendors: (search?: string, limit = 50) => {
    const params = new URLSearchParams({ limit: String(limit) });
    if (search) params.set('search', search);
    return apiGet<string[]>(`products/vendors?${params.toString()}`);
  },

  // Variant operations
  /** Get a specific variant */
  getVariant: (productRootId: string, variantId: string) => 
    apiGet<ProductVariantDto>(`products/${productRootId}/variants/${variantId}`),

  /** Update a variant */
  updateVariant: (productRootId: string, variantId: string, request: UpdateVariantDto) =>
    apiPut<ProductVariantDto>(`products/${productRootId}/variants/${variantId}`, request),

  /** Set a variant as the default */
  setDefaultVariant: (productRootId: string, variantId: string) =>
    apiPut(`products/${productRootId}/variants/${variantId}/set-default`),

  /**
   * Get product variants by their IDs for property editors.
   * Returns lookup results with a 'found' flag to detect deleted products.
   */
  getVariantsByIds: (variantIds: string[]) =>
    apiPost<VariantLookupDto[]>('products/variants/by-ids', variantIds),

  // Options operations
  /** Save all product options (replaces existing). Variants are automatically regenerated. */
  saveProductOptions: (productRootId: string, options: SaveProductOptionDto[]) =>
    apiPut<ProductOptionDto[]>(`products/${productRootId}/options`, options),

  // Shipping Exclusions
  /** Get available shipping options for a product with their exclusion status */
  getProductShippingOptions: (productRootId: string) =>
    apiGet<ShippingOptionExclusionDto[]>(`products/${productRootId}/shipping-options`),

  /** Update shipping exclusions for all variants (bulk mode) */
  updateProductShippingExclusions: (productRootId: string, excludedIds: string[]) =>
    apiPut<void>(`products/${productRootId}/shipping-exclusions`, {
      excludedShippingOptionIds: excludedIds,
    } as UpdateShippingExclusionsDto),

  /** Exclude or allow single shipping options for all variants, or for one, keeping other exclusions */
  changeShippingExclusions: (productRootId: string, request: ChangeShippingExclusionsDto) =>
    apiPatch<void>(`products/${productRootId}/shipping-exclusions`, request),

  /** Update shipping exclusions for a specific variant */
  updateVariantShippingExclusions: (productRootId: string, variantId: string, excludedIds: string[]) =>
    apiPut<void>(`products/${productRootId}/variants/${variantId}/shipping-exclusions`, {
      excludedShippingOptionIds: excludedIds,
    } as UpdateShippingExclusionsDto),

  /**
   * Get fulfillment options for a product variant to a destination.
   * Returns the best warehouse that can fulfill based on priority, region eligibility, and stock.
   * This is a single API call replacement for frontend warehouse iteration.
   */
  getProductFulfillmentOptions: (variantId: string, destinationCountryCode: string, destinationStateCode?: string) => {
    const params = new URLSearchParams();
    params.set('destinationCountryCode', destinationCountryCode);
    if (destinationStateCode) params.set('destinationStateCode', destinationStateCode);
    return apiGet<ProductFulfillmentOptionsDto>(`products/variants/${variantId}/fulfillment-options?${params.toString()}`);
  },

  /**
   * Get the default fulfilling warehouse for a product variant based on priority and stock.
   * Used when no destination address is known (e.g., browsing products before checkout).
   * Unlike getProductFulfillmentOptions, this does NOT check region serviceability.
   */
  getDefaultFulfillingWarehouse: (variantId: string) =>
    apiGet<ProductFulfillmentOptionsDto>(`products/variants/${variantId}/default-warehouse`),

  /**
   * Preview addon price calculation for a variant.
   * Returns base price, addon total, and combined total calculated by backend.
   * This is the single source of truth for addon pricing - frontend should use this.
   */
  previewAddonPrice: (variantId: string, request: AddonPricePreviewRequestDto) =>
    apiPost<AddonPricePreviewDto>(`products/variants/${variantId}/preview-addon-price`, request),

  // ============================================
  // Product Feeds API
  // ============================================

  /** Get all configured product feeds */
  getProductFeeds: () =>
    apiGet<ProductFeedListItemDto[]>('product-feeds'),

  /** Get a product feed by ID */
  getProductFeed: (id: string) =>
    apiGet<ProductFeedDetailDto>(`product-feeds/${id}`),

  /** Create a product feed */
  createProductFeed: (request: CreateProductFeedDto) =>
    apiPost<ProductFeedDetailDto>('product-feeds', request),

  /** Update a product feed */
  updateProductFeed: (id: string, request: UpdateProductFeedDto) =>
    apiPut<ProductFeedDetailDto>(`product-feeds/${id}`, request),

  /** Delete a product feed */
  deleteProductFeed: (id: string) =>
    apiDelete(`product-feeds/${id}`),

  /** Rebuild product and promotions XML snapshots for a feed */
  rebuildProductFeed: (id: string) =>
    apiPost<ProductFeedRebuildResultDto>(`product-feeds/${id}/rebuild`),

  /** Preview feed generation diagnostics */
  previewProductFeed: (id: string) =>
    apiGet<ProductFeedPreviewDto>(`product-feeds/${id}/preview`),

  /** Validate feed output and run Google spec checks */
  validateProductFeed: (id: string, request: ValidateProductFeedDto) =>
    apiPost<ProductFeedValidationDto>(`product-feeds/${id}/validate`, request),

  /** Get available dynamic value resolvers for custom labels/fields */
  getProductFeedResolvers: () =>
    apiGet<ProductFeedResolverDescriptorDto[]>('product-feeds/resolvers'),

  /** Get supported feed channels, formats, allowed attributes, and value resolvers */
  getProductFeedMetadata: () =>
    apiGet<ProductFeedMetadataDto>('product-feeds/metadata'),

  // ============================================
  // Product Import / Export API
  // ============================================

  /** Validate an import CSV without mutating products. */
  validateProductImport: (file: File, request: ValidateProductImportDto) => {
    const formData = new FormData();
    formData.append('file', file);
    formData.append('profile', String(request.profile));
    if (request.maxIssues !== null && request.maxIssues !== undefined) {
      formData.append('maxIssues', String(request.maxIssues));
    }

    return apiPostMultipart<ProductImportValidationDto>('product-sync/imports/validate', formData);
  },

  /** Queue a product import run after validation. */
  startProductImport: (file: File, request: StartProductImportDto) => {
    const formData = new FormData();
    formData.append('file', file);
    formData.append('profile', String(request.profile));
    formData.append('continueOnImageFailure', String(request.continueOnImageFailure));
    if (request.maxIssues !== null && request.maxIssues !== undefined) {
      formData.append('maxIssues', String(request.maxIssues));
    }

    return apiPostMultipart<ProductSyncRunDto>('product-sync/imports/start', formData);
  },

  /** Queue a product export run. */
  startProductExport: (request: StartProductExportDto) =>
    apiPost<ProductSyncRunDto>('product-sync/exports/start', request),

  /** Get paginated sync run history. */
  getProductSyncRuns: (params?: ProductSyncRunQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<ProductSyncRunPageDto>(`product-sync/runs${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single sync run by id. */
  getProductSyncRun: (id: string) =>
    apiGet<ProductSyncRunDto>(`product-sync/runs/${id}`),

  /** Get paginated issues for a run. */
  getProductSyncRunIssues: (id: string, params?: ProductSyncIssueQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<ProductSyncIssuePageDto>(`product-sync/runs/${id}/issues${queryString ? `?${queryString}` : ''}`);
  },

  /** Download completed export CSV artifact for a run. */
  downloadProductSyncExport: async (
    runId: string
  ): Promise<{ blob?: Blob; fileName?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const requestHeaders = { ...(headers as Record<string, string>) };
      delete requestHeaders['Content-Type'];
      delete requestHeaders['content-type'];

      const baseUrl = apiConfig.baseUrl || '';
      const response = await apiFetch(`${baseUrl}${API_BASE}/product-sync/runs/${runId}/download`, {
        method: 'GET',
        credentials: apiConfig.credentials,
        headers: requestHeaders,
      });

      if (!response.ok) {
        return { error: new Error(await extractApiErrorMessage(response)) };
      }

      const blob = await response.blob();
      const contentDisposition = response.headers.get('content-disposition');
      let fileName = `product-sync-${runId}.csv`;

      if (contentDisposition) {
        const match = contentDisposition.match(/filename[^;=\n]*=((['"]).*?\2|[^;\n]*)/);
        if (match && match[1]) {
          fileName = match[1].replace(/['"]/g, '');
        }
      }

      return { blob, fileName };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  // ============================================
  // DataSync (Store Migration & Import Studio) API
  // ============================================

  getDataSyncOverview: () =>
    apiGet<DataSyncMigrationOverviewDto>('data-sync/overview'),

  getDataSyncAdapters: () =>
    apiGet<DataSyncSourceAdapterDto[]>('data-sync/adapters'),

  uploadDataSyncSession: (
    file: File,
    entityType?: DataSyncEntityType | null,
    sourceAdapterAlias?: string | null
  ) => {
    const formData = new FormData();
    formData.append('file', file);
    if (entityType !== null && entityType !== undefined) {
      formData.append('entityType', String(entityType));
    }
    if (sourceAdapterAlias) {
      formData.append('sourceAdapterAlias', sourceAdapterAlias);
    }
    return apiPostMultipart<DataSyncSessionDto>('data-sync/sessions/upload', formData);
  },

  pullShopifyApiSession: (request: ShopifyGraphQlPullRequestDto) =>
    apiPost<DataSyncSessionDto>('data-sync/sessions/shopify-api', request),

  getDataSyncSession: (sessionId: string) =>
    apiGet<DataSyncSessionDto>(`data-sync/sessions/${sessionId}`),

  updateDataSyncSession: (sessionId: string, request: UpdateDataSyncSessionDto) =>
    apiPut<DataSyncSessionDto>(`data-sync/sessions/${sessionId}`, request),

  patchDataSyncCells: (sessionId: string, request: PatchDataSyncCellsDto) =>
    apiPatch<DataSyncSessionDto>(`data-sync/sessions/${sessionId}/cells`, request),

  applyDataSyncAutoFix: (sessionId: string, autoFixCode: string) =>
    apiPost<DataSyncSessionDto>(`data-sync/sessions/${sessionId}/auto-fix/${encodeURIComponent(autoFixCode)}`),

  getDataSyncGrid: (
    sessionId: string,
    params?: { filter?: string; search?: string; page?: number; pageSize?: number }
  ) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<DataSyncGridPageDto>(`data-sync/sessions/${sessionId}/grid${queryString ? `?${queryString}` : ''}`);
  },

  commitDataSyncSession: (sessionId: string, request: CommitDataSyncSessionDto) =>
    apiPost<DataSyncRunDto>(`data-sync/sessions/${sessionId}/commit`, request),

  startDataSyncExport: (request: StartDataSyncExportDto) =>
    apiPost<DataSyncRunDto>('data-sync/exports/start', request),

  getDataSyncRuns: (params?: {
    entityType?: DataSyncEntityType;
    direction?: DataSyncDirection;
    status?: DataSyncRunStatus;
    page?: number;
    pageSize?: number;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<DataSyncRunPageDto>(`data-sync/runs${queryString ? `?${queryString}` : ''}`);
  },

  getDataSyncRun: (runId: string) =>
    apiGet<DataSyncRunDto>(`data-sync/runs/${runId}`),

  getDataSyncRunIssues: (
    runId: string,
    params?: { severity?: DataSyncIssueSeverity; page?: number; pageSize?: number }
  ) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<DataSyncIssuePageDto>(`data-sync/runs/${runId}/issues${queryString ? `?${queryString}` : ''}`);
  },

  cancelDataSyncRun: (runId: string) =>
    apiPost<DataSyncRunDto>(`data-sync/runs/${runId}/cancel`),

  revertDataSyncRun: (runId: string) =>
    apiPost<DataSyncRunDto>(`data-sync/runs/${runId}/revert`),

  downloadDataSyncArtifact: async (
    runId: string,
    artifactKind: 'export' | 'errors' | 'redirects'
  ): Promise<{ blob?: Blob; fileName?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const requestHeaders = { ...(headers as Record<string, string>) };
      delete requestHeaders['Content-Type'];
      delete requestHeaders['content-type'];

      const baseUrl = apiConfig.baseUrl || '';
      const response = await apiFetch(`${baseUrl}${API_BASE}/data-sync/runs/${runId}/artifacts/${artifactKind}`, {
        method: 'GET',
        credentials: apiConfig.credentials,
        headers: requestHeaders,
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const blob = await response.blob();
      const fileName = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        `merchello-${artifactKind}-${runId}.csv`
      );
      return { blob, fileName };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  getDataSyncPresets: (entityType?: DataSyncEntityType) => {
    const queryString = entityType !== undefined ? `?entityType=${entityType}` : '';
    return apiGet<DataSyncMappingPresetDto[]>(`data-sync/presets${queryString}`);
  },

  saveDataSyncPreset: (request: SaveDataSyncMappingPresetDto) =>
    apiPost<DataSyncMappingPresetDto>('data-sync/presets', request),

  deleteDataSyncPreset: (presetId: string) =>
    apiDelete<void>(`data-sync/presets/${presetId}`),

  downloadDataSyncTemplate: async (
    entityType: DataSyncEntityType
  ): Promise<{ blob?: Blob; fileName?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const requestHeaders = { ...(headers as Record<string, string>) };
      delete requestHeaders['Content-Type'];
      delete requestHeaders['content-type'];

      const baseUrl = apiConfig.baseUrl || '';
      const response = await apiFetch(`${baseUrl}${API_BASE}/data-sync/templates/${entityType}`, {
        method: 'GET',
        credentials: apiConfig.credentials,
        headers: requestHeaders,
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const blob = await response.blob();
      const fileName = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        `merchello-template-${entityType}.csv`
      );
      return { blob, fileName };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  // ============================================
  // Shipping Options API
  // ============================================

  /** Get all warehouses for dropdown selection */
  getWarehouses: () => apiGet<WarehouseDto[]>('warehouses'),

  /** Get all shipping options */
  getShippingOptions: () => apiGet<ShippingOptionDto[]>('shipping-options'),

  /** Get a single shipping option with costs and weight tiers */
  getShippingOption: (id: string) => apiGet<ShippingOptionDetailDto>(`shipping-options/${id}`),

  /** Create a new shipping option */
  createShippingOption: (data: CreateShippingOptionDto) =>
    apiPost<ShippingOptionDetailDto>('shipping-options', data),

  /** Update a shipping option */
  updateShippingOption: (id: string, data: CreateShippingOptionDto) =>
    apiPut<ShippingOptionDetailDto>(`shipping-options/${id}`, data),

  /** Delete a shipping option */
  deleteShippingOption: (id: string) => apiDelete(`shipping-options/${id}`),

  /** Add a cost to a shipping option */
  addShippingCost: (optionId: string, data: CreateShippingCostDto) =>
    apiPost<ShippingCostDto>(`shipping-options/${optionId}/costs`, data),

  /** Add or bulk-update shipping costs for multiple destinations */
  batchUpsertShippingCosts: (optionId: string, data: BatchShippingCostsDto) =>
    apiPost<BatchShippingCostsResultDto>(`shipping-options/${optionId}/costs/batch`, data),

  /** Update a shipping cost */
  updateShippingCost: (costId: string, data: CreateShippingCostDto) =>
    apiPut<ShippingCostDto>(`shipping-costs/${costId}`, data),

  /** Delete a shipping cost */
  deleteShippingCost: (costId: string) => apiDelete(`shipping-costs/${costId}`),

  /** Add a weight tier to a shipping option */
  addShippingWeightTier: (optionId: string, data: CreateShippingWeightTierDto) =>
    apiPost<ShippingWeightTierDto>(`shipping-options/${optionId}/weight-tiers`, data),

  /** Update a weight tier */
  updateShippingWeightTier: (tierId: string, data: CreateShippingWeightTierDto) =>
    apiPut<ShippingWeightTierDto>(`shipping-weight-tiers/${tierId}`, data),

  /** Delete a weight tier */
  deleteShippingWeightTier: (tierId: string) => apiDelete(`shipping-weight-tiers/${tierId}`),

  /** Add a price tier to a shipping option */
  addShippingPriceTier: (optionId: string, data: CreateShippingPriceTierDto) =>
    apiPost<ShippingPriceTierDto>(`shipping-options/${optionId}/price-tiers`, data),

  /** Update a price tier */
  updateShippingPriceTier: (tierId: string, data: CreateShippingPriceTierDto) =>
    apiPut<ShippingPriceTierDto>(`shipping-price-tiers/${tierId}`, data),

  /** Delete a price tier */
  deleteShippingPriceTier: (tierId: string) => apiDelete(`shipping-price-tiers/${tierId}`),

  /** Add a quantity tier to a shipping option */
  addShippingQuantityTier: (optionId: string, data: CreateShippingQuantityTierDto) =>
    apiPost<ShippingQuantityTierDto>(`shipping-options/${optionId}/quantity-tiers`, data),

  /** Update a quantity tier */
  updateShippingQuantityTier: (tierId: string, data: CreateShippingQuantityTierDto) =>
    apiPut<ShippingQuantityTierDto>(`shipping-quantity-tiers/${tierId}`, data),

  /** Delete a quantity tier */
  deleteShippingQuantityTier: (tierId: string) => apiDelete(`shipping-quantity-tiers/${tierId}`),

  /** Add a postcode rule to a shipping option */
  addShippingPostcodeRule: (optionId: string, data: CreateShippingPostcodeRuleDto) =>
    apiPost<ShippingPostcodeRuleDto>(`shipping-options/${optionId}/postcode-rules`, data),

  /** Update a postcode rule */
  updateShippingPostcodeRule: (ruleId: string, data: CreateShippingPostcodeRuleDto) =>
    apiPut<ShippingPostcodeRuleDto>(`shipping-postcode-rules/${ruleId}`, data),

  /** Delete a postcode rule */
  deleteShippingPostcodeRule: (ruleId: string) => apiDelete(`shipping-postcode-rules/${ruleId}`),

  // ============================================
  // Warehouses Management API
  // ============================================

  /** Get all warehouses with summary data for list view */
  getWarehousesList: () => apiGet<WarehouseListDto[]>('warehouses'),

  /** Get a warehouse with full detail including service regions */
  getWarehouseDetail: (id: string) => apiGet<WarehouseDetailDto>(`warehouses/${id}`),

  /** Create a new warehouse */
  createWarehouse: (data: CreateWarehouseDto) =>
    apiPost<WarehouseDetailDto>('warehouses', data),

  /** Update a warehouse */
  updateWarehouse: (id: string, data: UpdateWarehouseDto) =>
    apiPut<WarehouseDetailDto>(`warehouses/${id}`, data),

  /** Delete a warehouse */
  deleteWarehouse: (id: string, force = false) =>
    apiDelete(`warehouses/${id}${force ? '?force=true' : ''}`),

  // ============================================
  // Service Regions API
  // ============================================

  /** Add a service region to a warehouse */
  addServiceRegion: (warehouseId: string, data: CreateServiceRegionDto) =>
    apiPost<ServiceRegionDto>(`warehouses/${warehouseId}/service-regions`, data),

  /** Add or update multiple service regions on a warehouse in one atomic operation */
  addServiceRegionsBatch: (warehouseId: string, data: CreateServiceRegionsBatchDto) =>
    apiPost<ServiceRegionsBatchResultDto>(`warehouses/${warehouseId}/service-regions/batch`, data),

  /** Update a service region */
  updateServiceRegion: (warehouseId: string, regionId: string, data: CreateServiceRegionDto) =>
    apiPut<ServiceRegionDto>(`warehouses/${warehouseId}/service-regions/${regionId}`, data),

  /** Delete a service region */
  deleteServiceRegion: (warehouseId: string, regionId: string) =>
    apiDelete(`warehouses/${warehouseId}/service-regions/${regionId}`),

  // ============================================
  // Warehouse Products API
  // ============================================

  /** Get paginated products assigned to a warehouse */
  getWarehouseProducts: (warehouseId: string, page = 1, pageSize = 20, search?: string) => {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
    if (search) params.set('search', search);
    return apiGet<ProductPageDto>(`warehouses/${warehouseId}/products?${params.toString()}`);
  },

  /** Add products to a warehouse */
  addProductsToWarehouse: (warehouseId: string, productRootIds: string[]) =>
    apiPost<number>(`warehouses/${warehouseId}/products`, { productRootIds }),

  /** Remove products from a warehouse */
  removeProductsFromWarehouse: (warehouseId: string, productRootIds: string[]) =>
    apiPost<void>(`warehouses/${warehouseId}/products/remove`, { productRootIds }),

  // ============================================
  // Warehouse Stock & Inventory Ledger API
  // ============================================

  /** Get paginated cross-location variant inventory levels (Simple Mode and Enterprise Mode) */
  getCrossLocationInventory: (options?: CrossLocationInventoryParams) => {
    const params = new URLSearchParams({
      page: String(options?.page ?? 1),
      pageSize: String(options?.pageSize ?? 25),
    });
    if (options?.warehouseId) params.set('warehouseId', options.warehouseId);
    if (options?.search) params.set('search', options.search);
    if (options?.stockStatus && options.stockStatus !== 'all') params.set('stockStatus', options.stockStatus);
    if (options?.lowStockOnly) params.set('lowStockOnly', 'true');
    return apiGet<WarehouseInventoryPageDto>(`inventory?${params.toString()}`);
  },

  /** Get paginated cross-location inventory movement history */
  getCrossLocationInventoryMovements: (options?: {
    warehouseId?: string;
    productId?: string;
    movementType?: number;
    search?: string;
    page?: number;
    pageSize?: number;
  }) => {
    const params = new URLSearchParams({
      page: String(options?.page ?? 1),
      pageSize: String(options?.pageSize ?? 25),
    });
    if (options?.warehouseId) params.set('warehouseId', options.warehouseId);
    if (options?.productId) params.set('productId', options.productId);
    if (options?.movementType !== undefined) params.set('movementType', String(options.movementType));
    if (options?.search) params.set('search', options.search);
    return apiGet<InventoryMovementPageDto>(`inventory/movements?${params.toString()}`);
  },

  /** Get paginated variant inventory levels for a warehouse */
  getWarehouseInventory: (warehouseId: string, page = 1, pageSize = 25, search?: string, lowStockOnly = false) => {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
    if (search) params.set('search', search);
    if (lowStockOnly) params.set('lowStockOnly', 'true');
    return apiGet<WarehouseInventoryPageDto>(`warehouses/${warehouseId}/inventory?${params.toString()}`);
  },

  /** Set exact stock level for a variant at a warehouse */
  setWarehouseStock: (warehouseId: string, data: SetWarehouseStockDto) =>
    apiPost<{ success: boolean }>(`warehouses/${warehouseId}/stock/set`, data),

  /** Adjust stock level for a variant at a warehouse by a positive or negative delta */
  adjustWarehouseStock: (warehouseId: string, data: AdjustWarehouseStockDto) =>
    apiPost<{ success: boolean }>(`warehouses/${warehouseId}/stock/adjust`, data),

  /** Transfer stock for a variant between two warehouses */
  transferWarehouseStock: (data: TransferWarehouseStockDto) =>
    apiPost<{ success: boolean }>('warehouses/stock/transfer', data),

  /** Get paginated immutable inventory movement history for a warehouse */
  getWarehouseStockMovements: (
    warehouseId: string,
    page = 1,
    pageSize = 25,
    options?: { productId?: string; movementType?: number; search?: string }
  ) => {
    const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) });
    if (options?.productId) params.set('productId', options.productId);
    if (options?.movementType !== undefined) params.set('movementType', String(options.movementType));
    if (options?.search) params.set('search', options.search);
    return apiGet<InventoryMovementPageDto>(`warehouses/${warehouseId}/stock/movements?${params.toString()}`);
  },

  // ============================================
  // Warehouse Available Destinations API
  // ============================================

  /** Get countries that a warehouse can service based on its service regions */
  getAvailableDestinationsForWarehouse: (warehouseId: string) =>
    apiGet<{ code: string; name: string }[]>(`warehouses/${warehouseId}/available-destinations`),

  /** Get regions that a warehouse can service for a given country */
  getAvailableRegionsForWarehouse: (warehouseId: string, countryCode: string) =>
    apiGet<{ regionCode: string; name: string }[]>(`warehouses/${warehouseId}/available-destinations/${countryCode}/regions`),

  /** Get available shipping options for a warehouse and destination */
  getShippingOptionsForWarehouse: (warehouseId: string, destinationCountryCode: string, destinationStateCode?: string) => {
    const params = new URLSearchParams();
    params.set('destinationCountryCode', destinationCountryCode);
    if (destinationStateCode) params.set('destinationStateCode', destinationStateCode);
    return apiGet<WarehouseShippingOptionsResultDto>(`warehouses/${warehouseId}/shipping-options?${params.toString()}`);
  },

  // ============================================
  // Suppliers API
  // ============================================

  /** Get all suppliers with warehouse count */
  getSuppliers: () => apiGet<SupplierListItemDto[]>('suppliers'),

  /** Get a single supplier by ID */
  getSupplier: (id: string) => apiGet<SupplierDetailDto>(`suppliers/${id}`),

  /** Create a new supplier */
  createSupplier: (data: CreateSupplierDto) =>
    apiPost<SupplierDetailDto>('suppliers', data),

  /** Update an existing supplier */
  updateSupplier: (id: string, data: UpdateSupplierDto) =>
    apiPut<SupplierDetailDto>(`suppliers/${id}`, data),

  /** Delete a supplier */
  deleteSupplier: (id: string, force = false) =>
    apiDelete(`suppliers/${id}${force ? '?force=true' : ''}`),

  /** Test supplier FTP/SFTP connection settings */
  testSupplierFtpConnection: (data: TestSupplierFtpConnectionDto) =>
    apiPost<TestSupplierFtpConnectionResultDto>('suppliers/test-ftp-connection', data),

  // ============================================
  // Permissions API
  // ============================================

  /** Get current backoffice user's effective Merchello permissions and refund cap */
  getCurrentUserPermissions: () =>
    apiGet<CurrentUserPermissionsDto>('permissions/current'),

  // ============================================
  // Customers API
  // ============================================

  /** Get paginated list of customers with optional search */
  getCustomers: (params?: CustomerListParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<CustomerPageDto>(`customers${queryString ? `?${queryString}` : ''}`);
  },

  /** Manually create a new customer */
  createCustomer: (data: CreateCustomerDto) =>
    apiPost<CustomerListItemDto>('customers', data),

  /** Get a single customer by ID */
  getCustomer: (id: string) => apiGet<CustomerListItemDto>(`customers/${id}`),

  /** Get unified Customer Detail profile for the Customer Detail workspace */
  getCustomerDetail: (id: string) => apiGet<CustomerDetailDto>(`customers/${id}/detail`),

  /** Get paginated orders for a customer by ID */
  getCustomerOrdersById: (id: string, page = 1, pageSize = 20) =>
    apiGet<OrderPageDto>(`customers/${id}/orders?page=${page}&pageSize=${pageSize}`),

  /** Get dynamic filter options for Customers list (tags, countries, active segments) */
  getCustomerFilterOptions: () => apiGet<CustomerFilterOptionsDto>('customers/filter-options'),

  /** Revoke a vaulted saved payment method belonging to a customer */
  revokeCustomerPaymentMethod: (customerId: string, paymentMethodId: string) =>
    apiDelete(`customers/${customerId}/payment-methods/${paymentMethodId}`),

  /** Bulk add/remove tags on up to 200 customers */
  bulkUpdateCustomerTags: (data: BulkCustomerTagsDto) =>
    apiPost<BulkCustomerActionResultDto>('customers/bulk-tags', data),

  /** Bulk add/remove up to 200 customers from a manual segment */
  bulkUpdateCustomerSegments: (data: BulkCustomerSegmentDto) =>
    apiPost<BulkCustomerActionResultDto>('customers/bulk-segments', data),

  /** Export selected or filtered customers as CSV */
  exportCustomersCsv: async (
    request?: ExportCustomersRequestDto,
  ): Promise<{ blob?: Blob; filename?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const baseUrl = apiConfig.baseUrl || '';
      const response = await apiFetch(`${baseUrl}${API_BASE}/customers/export`, {
        method: 'POST',
        credentials: apiConfig.credentials,
        headers,
        body: JSON.stringify(request ?? {}),
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const blob = await response.blob();
      const filename = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        `merchello-customers-${new Date().toISOString().slice(0, 10)}.csv`,
      );
      return { blob, filename };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  /** Update an existing customer */
  updateCustomer: (id: string, data: UpdateCustomerDto) =>
    apiPut<CustomerListItemDto>(`customers/${id}`, data),

  /** Re-send marketing double-opt-in confirmation email for a pending customer */
  resendMarketingConfirmation: (id: string) =>
    apiPost<CustomerListItemDto>(`customers/${id}/resend-marketing-confirmation`, {}),

  /** Get store-scoped customer account activation readiness summary */
  getAccountActivationSummary: () =>
    apiGet<AccountActivationSummaryDto>('customers/account-activation/summary'),

  /** Send signed single-use account activation invites in bulk (explicit IDs, segment, or eligible wave) */
  sendAccountActivationInvites: (data: SendAccountActivationInvitesDto) =>
    apiPost<AccountActivationInviteResultDto>('customers/account-activation/send', data),

  /** Send or resend a signed single-use account activation invite for a single customer */
  sendCustomerAccountActivationInvite: (id: string, expiryDays?: number) => {
    const query = expiryDays ? `?expiryDays=${encodeURIComponent(String(expiryDays))}` : '';
    return apiPost<AccountActivationInviteResultDto>(`customers/${id}/send-account-activation${query}`, {});
  },

  /** Permanently delete a customer with zero financial or legal history */
  deleteCustomer: (id: string) => apiDelete(`customers/${id}`),

  /** Preview merging a source customer into a surviving target customer */
  previewCustomerMerge: (data: MergeCustomersPreviewRequestDto) =>
    apiPost<CustomerMergePreviewDto>('customers/merge/preview', data),

  /** Execute an atomic merge of a source customer into a surviving target customer */
  mergeCustomers: (data: MergeCustomersDto) =>
    apiPost<CustomerMergeResultDto>('customers/merge', data),

  /** Get GDPR privacy footprint summary and delete/erasure eligibility */
  getCustomerPrivacySummary: (id: string) =>
    apiGet<CustomerPrivacySummaryDto>(`customers/${id}/privacy-summary`),

  /** Download a GDPR Art. 15 / Art. 20 DSAR JSON data export package */
  downloadCustomerDsarExport: async (
    id: string,
    includeOperationalLogs = true,
    includeInternalNotes = false,
  ): Promise<{ blob?: Blob; filename?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const requestHeaders = { ...(headers as Record<string, string>) };
      delete requestHeaders['Content-Type'];
      delete requestHeaders['content-type'];
      const baseUrl = apiConfig.baseUrl || '';
      const params = new URLSearchParams({
        includeOperationalLogs: String(includeOperationalLogs),
        includeInternalNotes: String(includeInternalNotes),
      });
      const url = `${baseUrl}${API_BASE}/customers/${id}/dsar-export?${params.toString()}`;

      const response = await apiFetch(url, {
        method: 'GET',
        credentials: apiConfig.credentials,
        headers: requestHeaders,
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const blob = await response.blob();
      if (blob.size === 0) {
        return { error: new Error('Empty DSAR export response received from server.') };
      }

      const filename = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        `dsar-customer-${id}.json`,
      );

      return { blob, filename };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  /** Execute GDPR Right-to-Erasure / PII anonymization for a customer */
  eraseCustomer: (id: string, data: EraseCustomerDto) =>
    apiPost<CustomerErasureResultDto>(`customers/${id}/erase`, data),

  /** Get saved addresses for a customer */
  getCustomerAddresses: (id: string) =>
    apiGet<CustomerAddressDto[]>(`customers/${id}/addresses`),

  /** Create a saved address for a customer */
  createCustomerAddress: (id: string, data: CreateCustomerAddressDto) =>
    apiPost<CustomerAddressDto>(`customers/${id}/addresses`, data),

  /** Update a saved address for a customer */
  updateCustomerAddress: (id: string, addressId: string, data: UpdateCustomerAddressDto) =>
    apiPut<CustomerAddressDto>(`customers/${id}/addresses/${addressId}`, data),

  /** Delete a saved address for a customer */
  deleteCustomerAddress: (id: string, addressId: string) =>
    apiDelete(`customers/${id}/addresses/${addressId}`),

  /** Get segments that a customer belongs to (by email) */
  getCustomerSegmentBadges: (email: string) =>
    apiGet<CustomerSegmentBadgeDto[]>(`customers/segments?email=${encodeURIComponent(email)}`),

  /** Get all unique customer tags (for autocomplete) */
  getAllCustomerTags: () => apiGet<string[]>('customers/tags'),

  // ============================================
  // Customer Segments API
  // ============================================

  /** Get all customer segments */
  getCustomerSegments: () =>
    apiGet<CustomerSegmentListItemDto[]>('customer-segments'),

  /** Get a single customer segment by ID */
  getCustomerSegment: (id: string) =>
    apiGet<CustomerSegmentDetailDto>(`customer-segments/${id}`),

  /** Create a new customer segment */
  createCustomerSegment: (data: CreateCustomerSegmentDto) =>
    apiPost<CustomerSegmentDetailDto>('customer-segments', data),

  /** Update a customer segment */
  updateCustomerSegment: (id: string, data: UpdateCustomerSegmentDto) =>
    apiPut<CustomerSegmentDetailDto>(`customer-segments/${id}`, data),

  /** Delete a customer segment */
  deleteCustomerSegment: (id: string) =>
    apiDelete(`customer-segments/${id}`),

  /** Get paginated members of a segment */
  getSegmentMembers: (segmentId: string, page = 1, pageSize = 50) =>
    apiGet<SegmentMembersResponseDto>(
      `customer-segments/${segmentId}/members?page=${page}&pageSize=${pageSize}`
    ),

  /** Add members to a manual segment */
  addSegmentMembers: (segmentId: string, data: AddSegmentMembersDto) =>
    apiPost<void>(`customer-segments/${segmentId}/members`, data),

  /** Remove members from a manual segment */
  removeSegmentMembers: (segmentId: string, data: RemoveSegmentMembersDto) =>
    apiDelete<void>(`customer-segments/${segmentId}/members`, data),

  /** Preview customers matching an automated segment's criteria */
  previewSegmentMatches: (segmentId: string, page = 1, pageSize = 50) =>
    apiGet<CustomerPreviewResponseDto>(
      `customer-segments/${segmentId}/preview?page=${page}&pageSize=${pageSize}`
    ),

  /** Live pre-save preview for unsaved automated segment criteria */
  previewSegmentCriteria: (request: PreviewSegmentCriteriaRequestDto) =>
    apiPost<SegmentCriteriaPreviewResponseDto>('customer-segments/preview', request),

  /** 1-click CSV export of all customers in a segment */
  exportSegmentCsv: async (
    segmentId: string,
  ): Promise<{ blob?: Blob; filename?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const requestHeaders = { ...(headers as Record<string, string>) };
      delete requestHeaders['Content-Type'];
      delete requestHeaders['content-type'];
      const baseUrl = apiConfig.baseUrl || '';
      const response = await apiFetch(`${baseUrl}${API_BASE}/customer-segments/${segmentId}/export`, {
        method: 'GET',
        credentials: apiConfig.credentials,
        headers: requestHeaders,
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const blob = await response.blob();
      const filename = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        `merchello-segment-${segmentId}.csv`,
      );
      return { blob, filename };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  /** Get statistics for a segment */
  getSegmentStatistics: (segmentId: string) =>
    apiGet<SegmentStatisticsDto>(`customer-segments/${segmentId}/statistics`),

  /** Get available criteria fields for automated segments */
  getCriteriaFields: () =>
    apiGet<CriteriaFieldMetadataDto[]>('customer-segments/criteria/fields'),

  /** Get lookup options for segment criteria dropdowns and autocomplete */
  getSegmentCriteriaOptions: () =>
    apiGet<SegmentCriteriaOptionsDto>('customer-segments/criteria/options'),

  /** Validate criteria rules */
  validateCriteria: (criteria: SegmentCriteriaDto[]) =>
    apiPost<CriteriaValidationResultDto>('customer-segments/criteria/validate', criteria),

  /** Search customers for segment member picker */
  searchCustomersForSegment: (search: string, excludeIds?: string[], pageSize = 50) => {
    const params = new URLSearchParams({ search, pageSize: String(pageSize) });
    if (excludeIds?.length) {
      params.set('excludeIds', excludeIds.join(','));
    }
    return apiGet<CustomerPageDto>(`customers/search?${params.toString()}`);
  },

  // ============================================
  // Locality API (Countries & Regions)
  // ============================================

  /** Get all countries for warehouse service region selection */
  getLocalityCountries: () => apiGet<CountryInfo[]>('countries'),

  /** Get regions/states for a country */
  getLocalityRegions: (countryCode: string) =>
    apiGet<SubdivisionInfo[]>(`countries/${countryCode}/regions`),

  // ============================================
  // Analytics & Reporting API
  // ============================================

  /** Get analytics summary for KPI cards */
  getAnalyticsSummary: (
    startDate: string,
    endDate: string,
    compareMode?: string,
    comparisonStartDate?: string,
    comparisonEndDate?: string,
    granularity?: TimeSeriesGranularity,
  ) =>
    apiGet<AnalyticsSummaryDto>(
      buildAnalyticsUrl("summary", startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity),
    ),

  /** Get daily sales time series data */
  getSalesTimeSeries: (startDate: string, endDate: string) =>
    apiGet<TimeSeriesDataPointDto[]>(`reporting/sales-timeseries?startDate=${startDate}&endDate=${endDate}`),

  /**
   * Get sales time series data with backend-calculated totals, percent change, and granularity.
   * Preferred over getSalesTimeSeries - avoids frontend calculation of aggregates.
   */
  getSalesTimeSeriesWithTotals: (
    startDate: string,
    endDate: string,
    compareMode?: string,
    comparisonStartDate?: string,
    comparisonEndDate?: string,
    granularity?: TimeSeriesGranularity,
  ) =>
    apiGet<TimeSeriesResultDto>(
      buildAnalyticsUrl("sales-timeseries-with-totals", startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity),
    ),

  /** Get daily average order value time series data */
  getAovTimeSeries: (startDate: string, endDate: string) =>
    apiGet<TimeSeriesDataPointDto[]>(`reporting/aov-timeseries?startDate=${startDate}&endDate=${endDate}`),

  /**
   * Get AOV time series data with backend-calculated totals, percent change, and granularity.
   * Preferred over getAovTimeSeries - avoids frontend calculation of aggregates.
   */
  getAovTimeSeriesWithTotals: (
    startDate: string,
    endDate: string,
    compareMode?: string,
    comparisonStartDate?: string,
    comparisonEndDate?: string,
    granularity?: TimeSeriesGranularity,
  ) =>
    apiGet<TimeSeriesResultDto>(
      buildAnalyticsUrl("aov-timeseries-with-totals", startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity),
    ),

  /** Get sales breakdown (gross, discounts, returns, net, shipping, taxes, COGS, gross profit, margin) */
  getSalesBreakdown: (
    startDate: string,
    endDate: string,
    compareMode?: string,
    comparisonStartDate?: string,
    comparisonEndDate?: string,
    granularity?: TimeSeriesGranularity,
  ) =>
    apiGet<SalesBreakdownDto>(
      buildAnalyticsUrl("breakdown", startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity),
    ),

  /** Get best-selling products report */
  getBestSellersReport: (startDate: string, endDate: string, take = 10) =>
    apiGet<BestSellersReportDto>(`reporting/best-sellers?${buildQueryString({ startDate, endDate, take })}`),

  /** Get Tax Liability report */
  getTaxLiabilityReport: (query: {
    startDate: string;
    endDate: string;
    countryCode?: string;
    regionCode?: string;
    taxGroupId?: string;
    taxStatus?: string;
    sortBy?: string;
    sortDir?: string;
    page?: number;
    pageSize?: number;
  }) =>
    apiGet<TaxLiabilityReportDto>(`reporting/tax-liability?${buildQueryString(query)}`),

  /** Get Product & SKU Performance report */
  getProductPerformanceReport: (query: {
    startDate: string;
    endDate: string;
    groupBy?: ProductPerformanceGroupBy;
    search?: string;
    sortBy?: string;
    sortDir?: string;
    page?: number;
    pageSize?: number;
  }) =>
    apiGet<ProductPerformanceReportDto>(`reporting/product-performance?${buildQueryString(query)}`),

  /** Get Dimensional Sales report */
  getDimensionalSalesReport: (query: {
    startDate: string;
    endDate: string;
    dimension?: SalesDimension;
    sortBy?: string;
    sortDir?: string;
    page?: number;
    pageSize?: number;
  }) =>
    apiGet<DimensionalSalesReportDto>(`reporting/sales-by-dimension?${buildQueryString(query)}`),

  /** Get Payment, Refund & Settlement FX Reconciliation report */
  getPaymentReconciliationReport: (query: {
    startDate: string;
    endDate: string;
    paymentProviderAlias?: string;
    currencyCode?: string;
    sortBy?: string;
    sortDir?: string;
    page?: number;
    pageSize?: number;
  }) =>
    apiGet<PaymentReconciliationReportDto>(`reporting/payment-reconciliation?${buildQueryString(query)}`),

  /** Get Inventory Valuation, Sell-Through, Low Stock & Dead Stock report */
  getInventoryValuationReport: (query: {
    startDate: string;
    endDate: string;
    warehouseId?: string;
    filter?: InventoryHealthFilter;
    deadStockDays?: number;
    search?: string;
    sortBy?: string;
    sortDir?: string;
    page?: number;
    pageSize?: number;
  }) =>
    apiGet<InventoryValuationReportDto>(`reporting/inventory-valuation?${buildQueryString(query)}`),

  /** Get Customer LTV & Monthly Cohort Retention report */
  getCustomerCohortReport: (query: {
    startDate: string;
    endDate: string;
    maxCohortMonths?: number;
  }) =>
    apiGet<CustomerCohortReportDto>(`reporting/customer-cohorts?${buildQueryString(query)}`),

  /** Download any analytics report as streaming CSV or XLSX */
  downloadAnalyticsReportExport: (query: {
    reportType: ReportExportType;
    format: ReportExportFormat;
    startDate: string;
    endDate: string;
    compareMode?: string;
    comparisonStartDate?: string;
    comparisonEndDate?: string;
    granularity?: TimeSeriesGranularity;
    take?: number;
    countryCode?: string;
    regionCode?: string;
    taxGroupId?: string;
    taxStatus?: string;
    groupBy?: ProductPerformanceGroupBy;
    dimension?: SalesDimension;
    paymentProviderAlias?: string;
    currencyCode?: string;
    warehouseId?: string;
    filter?: InventoryHealthFilter;
    deadStockDays?: number;
    maxCohortMonths?: number;
    search?: string;
    sortBy?: string;
    sortDir?: string;
  }) => {
    const { reportType, ...rest } = query;
    const qs = buildQueryString(rest);
    const fallback = `merchello-${reportType.toLowerCase()}-${query.startDate}-to-${query.endDate}.${query.format}`;
    return apiDownloadBlob('GET', `reporting/export/${encodeURIComponent(reportType)}?${qs}`, fallback);
  },

  // ============================================
  // Exchange Rate Providers API
  // ============================================

  /** Get all available exchange rate providers (discovered from assemblies) */
  getAvailableExchangeRateProviders: () =>
    apiGet<ExchangeRateProviderDto[]>('exchange-rate-providers/available'),

  /** Get all exchange rate providers with their settings */
  getExchangeRateProviders: () =>
    apiGet<ExchangeRateProviderDto[]>('exchange-rate-providers'),

  /** Get configuration fields for an exchange rate provider */
  getExchangeRateProviderFields: (alias: string) =>
    apiGet<ExchangeRateProviderFieldDto[]>(`exchange-rate-providers/${alias}/fields`),

  /** Activate an exchange rate provider (only one can be active at a time) */
  activateExchangeRateProvider: (alias: string) =>
    apiPut<{ message: string }>(`exchange-rate-providers/${alias}/activate`),

  /** Save exchange rate provider configuration settings */
  saveExchangeRateProviderSettings: (alias: string, settings: SaveExchangeRateProviderSettingsDto) =>
    apiPut<{ message: string }>(`exchange-rate-providers/${alias}/settings`, settings),

  /** Test an exchange rate provider by fetching rates */
  testExchangeRateProvider: (alias: string) =>
    apiPost<TestExchangeRateProviderResultDto>(`exchange-rate-providers/${alias}/test`),

  /** Force refresh the exchange rate cache */
  refreshExchangeRates: () =>
    apiPost<{ message: string }>('exchange-rate-providers/refresh'),

  /** Get the current exchange rate snapshot from cache */
  getExchangeRateSnapshot: () =>
    apiGet<ExchangeRateSnapshotDto>('exchange-rate-providers/snapshot'),

  // ============================================
  // Address Lookup Providers API
  // ============================================

  /** Get all address lookup providers */
  getAddressLookupProviders: () =>
    apiGet<AddressLookupProviderDto[]>('address-lookup-providers'),

  /** Get the currently active address lookup provider */
  getActiveAddressLookupProvider: () =>
    apiGet<AddressLookupProviderDto>('address-lookup-providers/active'),

  /** Get configuration fields for an address lookup provider */
  getAddressLookupProviderFields: (alias: string) =>
    apiGet<AddressLookupProviderFieldDto[]>(`address-lookup-providers/${alias}/fields`),

  /** Activate an address lookup provider (only one can be active at a time) */
  activateAddressLookupProvider: (alias: string) =>
    apiPut<{ message: string }>(`address-lookup-providers/${alias}/activate`),

  /** Deactivate all address lookup providers */
  deactivateAddressLookupProviders: () =>
    apiPut<{ message: string }>('address-lookup-providers/deactivate'),

  /** Save address lookup provider configuration settings */
  saveAddressLookupProviderSettings: (alias: string, settings: SaveAddressLookupProviderSettingsDto) =>
    apiPut<{ message: string }>(`address-lookup-providers/${alias}/settings`, settings),

  /** Test/validate an address lookup provider's configuration */
  testAddressLookupProvider: (alias: string) =>
    apiPost<TestAddressLookupProviderResultDto>(`address-lookup-providers/${alias}/test`),

  // ============================================
  // Filters API
  // ============================================

  /** Get all filter groups with their filters */
  getFilterGroups: () =>
    apiGet<ProductFilterGroupDto[]>('filter-groups'),

  /** Get a single filter group by ID */
  getFilterGroup: (id: string) =>
    apiGet<ProductFilterGroupDto>(`filter-groups/${id}`),

  /** Create a new filter group */
  createFilterGroup: (data: CreateFilterGroupDto) =>
    apiPost<ProductFilterGroupDto>('filter-groups', data),

  /** Update a filter group */
  updateFilterGroup: (id: string, data: UpdateFilterGroupDto) =>
    apiPut<ProductFilterGroupDto>(`filter-groups/${id}`, data),

  /** Delete a filter group */
  deleteFilterGroup: (id: string) =>
    apiDelete(`filter-groups/${id}`),

  /** Reorder filter groups */
  reorderFilterGroups: (orderedIds: string[]) =>
    apiPut<void>('filter-groups/reorder', orderedIds),

  /** Create a new filter within a group */
  createFilter: (groupId: string, data: CreateFilterDto) =>
    apiPost<ProductFilterDto>(`filter-groups/${groupId}/filters`, data),

  /** Get a single filter by ID */
  getFilter: (id: string) =>
    apiGet<ProductFilterDto>(`filters/${id}`),

  /** Update a filter */
  updateFilter: (id: string, data: UpdateFilterDto) =>
    apiPut<ProductFilterDto>(`filters/${id}`, data),

  /** Delete a filter */
  deleteFilter: (id: string) =>
    apiDelete(`filters/${id}`),

  /** Reorder filters within a group */
  reorderFilters: (groupId: string, orderedIds: string[]) =>
    apiPut<void>(`filter-groups/${groupId}/filters/reorder`, orderedIds),

  /** Get filters assigned to a product */
  getFiltersForProduct: (productId: string) =>
    apiGet<ProductFilterDto[]>(`products/${productId}/filters`),

  /** Get aggregated filter assignment counts across all variants of a product root */
  getProductRootFiltersSummary: (productRootId: string) =>
    apiGet<ProductRootFiltersSummaryDto>(`products/${productRootId}/variant-filters`),

  /** Batch-apply or remove filters across variants of a product root */
  batchUpdateProductRootFilters: (productRootId: string, data: BatchUpdateProductRootFiltersDto) =>
    apiPut<ProductRootFiltersSummaryDto>(`products/${productRootId}/variant-filters`, data),

  // ============================================
  // Discounts API
  // ============================================

  /** Get paginated list of discounts */
  getDiscounts: (params?: DiscountQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<DiscountPageDto>(`discounts${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single discount by ID with full details */
  getDiscount: (id: string) =>
    apiGet<DiscountDetailDto>(`discounts/${id}`),

  /** Create a new discount */
  createDiscount: (data: CreateDiscountDto) =>
    apiPost<DiscountDetailDto>('discounts', data),

  /** Update an existing discount */
  updateDiscount: (id: string, data: UpdateDiscountDto) =>
    apiPut<DiscountDetailDto>(`discounts/${id}`, data),

  /** Delete a discount */
  deleteDiscount: (id: string) =>
    apiDelete(`discounts/${id}`),

  /** Activate a discount */
  activateDiscount: (id: string) =>
    apiPost<DiscountDetailDto>(`discounts/${id}/activate`),

  /** Deactivate a discount */
  deactivateDiscount: (id: string) =>
    apiPost<DiscountDetailDto>(`discounts/${id}/deactivate`),

  /** Generate a unique discount code */
  generateDiscountCode: (length = 8) =>
    apiGet<{ code: string }>(`discounts/generate-code?length=${length}`),

  /** Check if a discount code is available */
  checkDiscountCodeAvailable: (code: string, excludeId?: string) => {
    const params = new URLSearchParams({ code });
    if (excludeId) params.set('excludeId', excludeId);
    return apiGet<{ isAvailable: boolean; available?: boolean }>(`discounts/validate-code?${params.toString()}`);
  },

  /** Apply a promotional discount to an invoice */
  applyDiscountToInvoice: (invoiceId: string, discountId: string) =>
    apiPost<ApplyDiscountResultDto>(`orders/${invoiceId}/apply-discount`, { discountId }),

  /** Get performance metrics for a discount */
  getDiscountPerformance: (id: string, startDate?: string, endDate?: string) => {
    const params = new URLSearchParams();
    if (startDate) params.set('startDate', startDate);
    if (endDate) params.set('endDate', endDate);
    const queryString = params.toString();
    return apiGet<DiscountPerformanceDto>(`discounts/${id}/performance${queryString ? `?${queryString}` : ''}`);
  },

  // ============================================
  // Upsells API
  // ============================================

  /** Get paginated list of upsell rules */
  getUpsells: (params?: UpsellQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<UpsellPageDto>(`upsells${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single upsell rule by ID with full details */
  getUpsell: (id: string) =>
    apiGet<UpsellDetailDto>(`upsells/${id}`),

  /** Create a new upsell rule */
  createUpsell: (data: CreateUpsellDto) =>
    apiPost<UpsellDetailDto>('upsells', data),

  /** Update an existing upsell rule */
  updateUpsell: (id: string, data: UpdateUpsellDto) =>
    apiPut<UpsellDetailDto>(`upsells/${id}`, data),

  /** Delete an upsell rule */
  deleteUpsell: (id: string) =>
    apiDelete(`upsells/${id}`),

  /** Activate an upsell rule */
  activateUpsell: (id: string) =>
    apiPost<UpsellDetailDto>(`upsells/${id}/activate`),

  /** Deactivate an upsell rule */
  deactivateUpsell: (id: string) =>
    apiPost<UpsellDetailDto>(`upsells/${id}/deactivate`),

  /** Get performance metrics for an upsell rule */
  getUpsellPerformance: (id: string, startDate?: string, endDate?: string) => {
    const params = new URLSearchParams();
    if (startDate) params.set('startDate', startDate);
    if (endDate) params.set('endDate', endDate);
    const queryString = params.toString();
    return apiGet<UpsellPerformanceDto>(`upsells/${id}/performance${queryString ? `?${queryString}` : ''}`);
  },

  /** Get upsell analytics dashboard data */
  getUpsellDashboard: (startDate?: string, endDate?: string) => {
    const params = new URLSearchParams();
    if (startDate) params.set('startDate', startDate);
    if (endDate) params.set('endDate', endDate);
    const queryString = params.toString();
    return apiGet<UpsellDashboardDto>(`upsells/dashboard${queryString ? `?${queryString}` : ''}`);
  },

  /** Get aggregated upsell summary report */
  getUpsellSummary: (startDate?: string, endDate?: string, topN?: number) => {
    const params = new URLSearchParams();
    if (startDate) params.set('startDate', startDate);
    if (endDate) params.set('endDate', endDate);
    if (topN) params.set('topN', topN.toString());
    const queryString = params.toString();
    return apiGet<UpsellSummaryDto[]>(`upsells/summary${queryString ? `?${queryString}` : ''}`);
  },

  // ============================================
  // Email Configurations API
  // ============================================

  /** Get paginated list of email configurations */
  getEmailConfigurations: (params?: EmailConfigurationListParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<EmailConfigurationPageDto>(`emails${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single email configuration by ID with full detail */
  getEmailConfiguration: (id: string) =>
    apiGet<EmailConfigurationDetailDto>(`emails/${id}`),

  /** Create a new email configuration */
  createEmailConfiguration: (data: CreateEmailConfigurationDto) =>
    apiPost<EmailConfigurationDto>('emails', data),

  /** Update an existing email configuration */
  updateEmailConfiguration: (id: string, data: UpdateEmailConfigurationDto) =>
    apiPut<EmailConfigurationDto>(`emails/${id}`, data),

  /** Delete an email configuration */
  deleteEmailConfiguration: (id: string) =>
    apiDelete(`emails/${id}`),

  /** Toggle email configuration enabled status */
  toggleEmailConfiguration: (id: string) =>
    apiPost<EmailConfigurationDto>(`emails/${id}/toggle`),

  /** Preview an email without sending */
  previewEmail: (id: string) =>
    apiGet<EmailPreviewDto>(`emails/${id}/preview`),

  /** Preview an unsaved draft email configuration using sample notification data */
  previewEmailDraft: (data: PreviewEmailDraftDto) =>
    apiPost<EmailPreviewDto>('emails/preview-draft', data),

  /** Get paginated outbound delivery logs for an email configuration */
  getEmailDeliveries: (id: string, params?: EmailDeliveryQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<EmailDeliveryPageDto>(`emails/${id}/deliveries${queryString ? `?${queryString}` : ''}`);
  },

  /** Get detailed outbound delivery info for a single email delivery */
  getEmailDeliveryDetail: (deliveryId: string) =>
    apiGet<EmailDeliveryDetailDto>(`emails/deliveries/${deliveryId}`),

  /** Manually retry a failed or abandoned email delivery */
  retryEmailDelivery: (deliveryId: string) =>
    apiPost<EmailDeliveryDto>(`emails/deliveries/${deliveryId}/retry`),

  /** Get SMTP diagnostic status */
  getEmailSmtpStatus: () =>
    apiGet<EmailSmtpStatusDto>('emails/smtp-status'),

  /** Idempotently create built-in starter email configurations */
  createStarterEmails: (data?: CreateStarterEmailsRequestDto) =>
    apiPost<CreateStarterEmailsResultDto>('emails/starter-configs', data ?? {}),

  /** Send a test email */
  sendTestEmail: (id: string, data: SendTestEmailDto) =>
    apiPost<EmailSendTestResultDto>(`emails/${id}/test`, data),

  // ============================================
  // Email Metadata API
  // ============================================

  /** Get all available email topics */
  getEmailTopics: () =>
    apiGet<EmailTopicDto[]>('emails/topics'),

  /** Get email topics grouped by category */
  getEmailTopicsGrouped: () =>
    apiGet<EmailTopicCategoryDto[]>('emails/topics/categories'),

  /** Get available tokens for a specific topic */
  getTopicTokens: (topic: string) =>
    apiGet<TokenInfoDto[]>(`emails/topics/${encodeURIComponent(topic)}/tokens`),

  /** Get suggested starter copy for a specific topic in the no-code email customizer */
  getEmailTopicStarterCopy: (topic: string) =>
    apiGet<EmailStarterCopyDto>(`emails/topics/${encodeURIComponent(topic)}/starter-copy`),

  /** Get all available email templates */
  getEmailTemplates: () =>
    apiGet<EmailTemplateDto[]>('emails/templates'),

  /** Check if a template path exists */
  checkTemplateExists: (path: string) =>
    apiGet<boolean>(`emails/templates/exists?path=${encodeURIComponent(path)}`),

  /** Get all available email attachments */
  getEmailAttachments: () =>
    apiGet<EmailAttachmentDto[]>('emails/attachments'),

  /** Get available attachments for a specific topic */
  getTopicAttachments: (topic: string) =>
    apiGet<EmailAttachmentDto[]>(`emails/topics/${encodeURIComponent(topic)}/attachments`),

  // ============================================
  // Webhooks API
  // ============================================

  /** Get paginated list of webhook subscriptions */
  getWebhookSubscriptions: (params?: WebhookSubscriptionQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<WebhookSubscriptionPageDto>(`webhooks${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single webhook subscription by ID with full detail */
  getWebhookSubscription: (id: string) =>
    apiGet<WebhookSubscriptionDetailDto>(`webhooks/${id}`),

  /** Create a new webhook subscription */
  createWebhookSubscription: (data: CreateWebhookSubscriptionDto) =>
    apiPost<WebhookSubscriptionDto>('webhooks', data),

  /** Update an existing webhook subscription */
  updateWebhookSubscription: (id: string, data: UpdateWebhookSubscriptionDto) =>
    apiPut<WebhookSubscriptionDto>(`webhooks/${id}`, data),

  /** Delete a webhook subscription */
  deleteWebhookSubscription: (id: string) =>
    apiDelete(`webhooks/${id}`),

  /** Regenerate HMAC secret for a webhook subscription */
  regenerateWebhookSecret: (id: string) =>
    apiPost<{ secret: string }>(`webhooks/${id}/regenerate-secret`),

  /** Send a test webhook */
  testWebhookSubscription: (id: string) =>
    apiPost<OutboundDeliveryResultDto>(`webhooks/${id}/test`),

  /** Ping a webhook URL to test connectivity */
  pingWebhookUrl: (url: string) =>
    apiPost<OutboundDeliveryResultDto>('webhooks/ping', { url }),

  // ============================================
  // Webhook Topics API
  // ============================================

  /** Get all available webhook topics */
  getWebhookTopics: () =>
    apiGet<WebhookTopicDto[]>('webhooks/topics'),

  /** Get webhook topics grouped by category */
  getWebhookTopicsByCategory: () =>
    apiGet<WebhookTopicCategoryDto[]>('webhooks/topics/by-category'),

  // ============================================
  // Webhook Deliveries API
  // ============================================

  /** Get paginated deliveries for a webhook subscription */
  getWebhookDeliveries: (subscriptionId: string, params?: OutboundDeliveryQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<OutboundDeliveryPageDto>(`webhooks/${subscriptionId}/deliveries${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single delivery with full detail */
  getDeliveryDetail: (id: string) =>
    apiGet<OutboundDeliveryDetailDto>(`webhooks/deliveries/${id}`),

  /** Retry a failed delivery */
  retryDelivery: (id: string) =>
    apiPost<void>(`webhooks/deliveries/${id}/retry`),

  // ============================================
  // Webhook Stats API
  // ============================================

  /** Get webhook delivery statistics */
  getWebhookStats: (from?: string, to?: string) => {
    const params: Record<string, string> = {};
    if (from) params.from = from;
    if (to) params.to = to;
    const queryString = buildQueryString(params);
    return apiGet<WebhookStatsDto>(`webhooks/stats${queryString ? `?${queryString}` : ''}`);
  },

  // ============================================
  // Abandoned Checkouts API
  // ============================================

  /** Get paginated list of abandoned checkouts */
  getAbandonedCheckouts: (params?: AbandonedCheckoutQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<AbandonedCheckoutPageDto>(`abandoned-checkouts${queryString ? `?${queryString}` : ''}`);
  },

  /** Get abandoned checkout detail by ID */
  getAbandonedCheckoutById: (id: string) =>
    apiGet<AbandonedCheckoutDetailDto>(`abandoned-checkouts/${id}`),

  /** Get abandoned checkout statistics */
  getAbandonedCheckoutStats: (fromDate?: string, toDate?: string) => {
    const params: Record<string, string> = {};
    if (fromDate) params.fromDate = fromDate;
    if (toDate) params.toDate = toDate;
    const queryString = buildQueryString(params);
    return apiGet<AbandonedCheckoutStatsDto>(`abandoned-checkouts/stats${queryString ? `?${queryString}` : ''}`);
  },

  /** Resend recovery email for an abandoned checkout */
  resendRecoveryEmail: (id: string) =>
    apiPost<ResendRecoveryEmailResultDto>(`abandoned-checkouts/${id}/resend-email`),

  /** Get existing recovery link without rotating token (read-only) */
  getRecoveryLink: (id: string) =>
    apiGet<RegenerateRecoveryLinkResultDto>(`abandoned-checkouts/${id}/recovery-link`),

  /** Regenerate recovery link for an abandoned checkout (explicitly rotates token) */
  regenerateRecoveryLink: (id: string) =>
    apiPost<RegenerateRecoveryLinkResultDto>(`abandoned-checkouts/${id}/regenerate-link`),

  /** Get recovery email delivery history for an abandoned checkout */
  getAbandonedCheckoutDeliveries: (id: string) =>
    apiGet<EmailDeliveryDto[]>(`abandoned-checkouts/${encodeURIComponent(id)}/deliveries`),

  /** Manually expire/dismiss an abandoned checkout */
  expireAbandonedCheckout: (id: string) =>
    apiPost<void>(`abandoned-checkouts/${id}/expire`),

  // ============================================
  // Fulfilment Providers API
  // ============================================

  /** Get all available fulfilment providers (discovered from assemblies) */
  getAvailableFulfilmentProviders: () =>
    apiGet<FulfilmentProviderDto[]>('fulfilment-providers/available'),

  /** Get all configured fulfilment provider settings */
  getFulfilmentProviderConfigurations: () =>
    apiGet<FulfilmentProviderListItemDto[]>('fulfilment-providers'),

  /** Get a specific fulfilment provider configuration by ID */
  getFulfilmentProviderConfiguration: (id: string) =>
    apiGet<FulfilmentProviderConfigurationDto>(`fulfilment-providers/${id}`),

  /** Get configuration fields for a fulfilment provider */
  getFulfilmentProviderFields: (key: string) =>
    apiGet<FulfilmentProviderFieldDto[]>(`fulfilment-providers/${key}/fields`),

  /** Create/enable a fulfilment provider */
  createFulfilmentProvider: (data: CreateFulfilmentProviderDto) =>
    apiPost<FulfilmentProviderDto>('fulfilment-providers', data),

  /** Update a fulfilment provider configuration */
  updateFulfilmentProvider: (id: string, data: UpdateFulfilmentProviderDto) =>
    apiPut<FulfilmentProviderDto>(`fulfilment-providers/${id}`, data),

  /** Delete a fulfilment provider configuration */
  deleteFulfilmentProvider: (id: string) =>
    apiDelete(`fulfilment-providers/${id}`),

  /** Toggle fulfilment provider enabled status */
  toggleFulfilmentProvider: (id: string, isEnabled: boolean) =>
    apiPut<FulfilmentProviderDto>(`fulfilment-providers/${id}/toggle`, { isEnabled }),

  /** Test a fulfilment provider connection */
  testFulfilmentProvider: (id: string) =>
    apiPost<TestFulfilmentProviderResultDto>(`fulfilment-providers/${id}/test/connection`),

  /** Submit a test order directly to the fulfilment provider */
  testFulfilmentOrderSubmission: (id: string, request: TestFulfilmentOrderSubmissionDto) =>
    apiPost<TestFulfilmentOrderSubmissionResultDto>(`fulfilment-providers/${id}/test/order`, request),

  /** Get webhook event templates for fulfilment provider simulation */
  getFulfilmentWebhookEventTemplates: (id: string) =>
    apiGet<FulfilmentWebhookEventTemplateDto[]>(`fulfilment-providers/${id}/test/webhook-events`),

  /** Simulate a fulfilment webhook event */
  simulateFulfilmentWebhook: (id: string, request: SimulateFulfilmentWebhookDto) =>
    apiPost<FulfilmentWebhookSimulationResultDto>(`fulfilment-providers/${id}/test/simulate-webhook`, request),

  /** Get fulfilment provider options for dropdown selection */
  getFulfilmentProviderOptions: () =>
    apiGet<FulfilmentProviderOptionDto[]>('fulfilment-providers/options'),

  // ============================================
  // Fulfilment Sync Logs API
  // ============================================

  /** Get paginated fulfilment sync logs */
  getFulfilmentSyncLogs: (params?: FulfilmentSyncLogQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<FulfilmentSyncLogPageDto>(`fulfilment-providers/sync-logs${queryString ? `?${queryString}` : ''}`);
  },

  /** Get a single sync log entry */
  getFulfilmentSyncLog: (id: string) =>
    apiGet<FulfilmentSyncLogDto>(`fulfilment-providers/sync-logs/${id}`),

  /** Trigger a product sync for a provider */
  triggerProductSync: (providerConfigId: string) =>
    apiPost<FulfilmentSyncLogDto>(`fulfilment-providers/${providerConfigId}/sync/products`),

  /** Trigger product sync through test endpoint for provider modal */
  testFulfilmentProductSync: (providerConfigId: string) =>
    apiPost<FulfilmentSyncLogDto>(`fulfilment-providers/${providerConfigId}/test/product-sync`),

  /** Trigger an inventory sync for a provider */
  triggerInventorySync: (providerConfigId: string) =>
    apiPost<FulfilmentSyncLogDto>(`fulfilment-providers/${providerConfigId}/sync/inventory`),

  /** Trigger inventory sync through test endpoint for provider modal */
  testFulfilmentInventorySync: (providerConfigId: string) =>
    apiPost<FulfilmentSyncLogDto>(`fulfilment-providers/${providerConfigId}/test/inventory-sync`),

  // ============================================
  // Notifications Discovery API (Developer Tools)
  // ============================================

  /** Get all notifications and handlers for developer view */
  getNotifications: () =>
    apiGet<NotificationDiscoveryResultDto>('notifications'),

  // ============================================
  // Health Checks API
  // ============================================

  /** Get available health checks */
  getHealthChecks: () =>
    apiGet<HealthCheckMetadataDto[]>('health-checks'),

  /** Run a single health check */
  runHealthCheck: (alias: string) =>
    apiPost<HealthCheckResultDto>(`health-checks/${encodeURIComponent(alias)}/run`),

  /** Get paginated detail items for a health check */
  getHealthCheckDetail: (alias: string, page: number = 1, pageSize: number = 25) =>
    apiGet<HealthCheckDetailPageDto>(
      `health-checks/${encodeURIComponent(alias)}/details?page=${page}&pageSize=${pageSize}`),

  // ============================================
  // Merchello Actions API
  // ============================================

  /** Get available actions for a category */
  getActions: (category: string) =>
    apiGet<ActionDto[]>(`actions?category=${encodeURIComponent(category)}`),

  /** Get all discovered server-side actions across all categories */
  getServerSideActions: () =>
    apiGet<ActionDto[]>("actions?behavior=serverSide"),

  /** Execute a server-side action */
  executeAction: (dto: ExecuteActionDto) =>
    apiPost<ExecuteActionResultDto>('actions/execute', dto),

  /** Execute a download action and return the file blob */
  downloadAction: async (
    dto: ExecuteActionDto
  ): Promise<{ blob?: Blob; filename?: string; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const baseUrl = apiConfig.baseUrl || '';
      const url = `${baseUrl}${API_BASE}/actions/download`;

      const response = await apiFetch(url, {
        method: 'POST',
        credentials: apiConfig.credentials,
        headers,
        body: JSON.stringify(dto),
      });

      if (!response.ok) {
        const message = await extractApiErrorMessage(response);
        return { error: new Error(message) };
      }

      const blob = await response.blob();
      const filename = extractFilenameFromContentDisposition(
        response.headers.get('content-disposition'),
        'download'
      );

      return { blob, filename };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  // ============================================
  // MCP Server, OAuth, API Keys & Proposals API
  // ============================================

  /** Get MCP server overview, capabilities, counts, and quick-connect snippets */
  getMcpOverview: () =>
    apiGet<McpOverviewDto>('mcp/overview'),

  /** Run live JSON-RPC self-test probe against the built-in MCP server */
  runMcpSelfTest: () =>
    apiPost<McpSelfTestResultDto>('mcp/self-test'),

  /** List connected OAuth 2.1 AI apps */
  getMcpGrants: () =>
    apiGet<McpOAuthGrantListDto>('mcp/grants'),

  /** Disconnect (revoke) a connected OAuth 2.1 AI app grant */
  revokeMcpGrant: (id: string) =>
    apiDelete(`mcp/grants/${encodeURIComponent(id)}`),

  /** List scoped MCP API keys */
  getMcpApiKeys: () =>
    apiGet<McpApiKeyListDto>('mcp/api-keys'),

  /** Mint a new scoped MCP API key (plaintext returned once) */
  createMcpApiKey: (request: CreateMcpApiKeyDto) =>
    apiPost<CreateMcpApiKeyResultDto>('mcp/api-keys', request),

  /** Revoke a scoped MCP API key */
  revokeMcpApiKey: (id: string) =>
    apiDelete(`mcp/api-keys/${encodeURIComponent(id)}`),

  /** Load a pending OAuth 2.1 consent request for Backoffice approval */
  getMcpOAuthAuthorizeRequest: (id: string) =>
    apiGet<McpOAuthConsentRequestDto>(`mcp/oauth/authorize-requests/${encodeURIComponent(id)}`),

  /** Approve an OAuth 2.1 consent request with selected scopes */
  approveMcpOAuthAuthorizeRequest: (id: string, request: ApproveMcpOAuthConsentDto) =>
    apiPost<McpOAuthConsentDecisionResultDto>(`mcp/oauth/authorize-requests/${encodeURIComponent(id)}/approve`, request),

  /** Deny an OAuth 2.1 consent request */
  denyMcpOAuthAuthorizeRequest: (id: string) =>
    apiPost<McpOAuthConsentDecisionResultDto>(`mcp/oauth/authorize-requests/${encodeURIComponent(id)}/deny`),

  /** Query AI-staged write proposals */
  getMcpProposals: (params?: McpProposalQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<McpProposalPageDto>(`mcp/proposals${queryString ? `?${queryString}` : ''}`);
  },

  /** Get full preview details for a single AI-staged proposal */
  getMcpProposal: (id: string) =>
    apiGet<McpProposalDetailDto>(`mcp/proposals/${encodeURIComponent(id)}`),

  /** Execute an AI-staged write proposal inside Umbraco Backoffice */
  executeMcpProposal: (id: string, request: ExecuteMcpProposalDto) =>
    apiPostProposal(`mcp/proposals/${encodeURIComponent(id)}/execute`, request),

  /** Cancel an AI-staged write proposal */
  cancelMcpProposal: (id: string) =>
    apiPostProposal(`mcp/proposals/${encodeURIComponent(id)}/cancel`),

  /** Complete a zero-secret provider handoff proposal with credentials entered directly in Backoffice */
  completeMcpProviderHandoff: (id: string, request: CompleteProviderHandoffDto) =>
    apiPostProposal(`mcp/proposals/${encodeURIComponent(id)}/complete-handoff`, request),

  // ============================================
  // Composable Discount Rules & Bulk Coupon Codes API
  // ============================================

  getDiscountRuleProviders: () =>
    apiGet<DiscountRuleProviderDto[]>('discounts/rule-providers'),

  getDiscountBulkCodes: (
    discountId: string,
    params?: { page?: number; pageSize?: number; batchName?: string; redeemedOnly?: boolean },
  ) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<DiscountCouponCodePageDto>(
      `discounts/${encodeURIComponent(discountId)}/bulk-codes${queryString ? `?${queryString}` : ''}`,
    );
  },

  generateDiscountBulkCodes: (discountId: string, request: GenerateBulkCouponCodesDto) =>
    apiPost<DiscountCouponCodeDto[]>(`discounts/${encodeURIComponent(discountId)}/bulk-codes`, request),

  revokeDiscountBulkCode: (discountId: string, codeId: string) =>
    apiDelete(`discounts/${encodeURIComponent(discountId)}/bulk-codes/${encodeURIComponent(codeId)}`),

  exportDiscountBulkCodes: (
    discountId: string,
    params?: { batchName?: string; redeemedOnly?: boolean },
  ) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiDownloadBlob(
      'GET',
      `discounts/${encodeURIComponent(discountId)}/bulk-codes/export${queryString ? `?${queryString}` : ''}`,
      `discount-${discountId}-codes.csv`,
    );
  },

  // ============================================
  // Back-in-Stock Waitlist API
  // ============================================

  getBackInStockSubscriptions: (params?: {
    productId?: string;
    productRootId?: string;
    status?: string;
    search?: string;
    page?: number;
    pageSize?: number;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<BackInStockSubscriptionPageDto>(
      `back-in-stock${queryString ? `?${queryString}` : ''}`,
    );
  },

  getBackInStockSummary: () =>
    apiGet<BackInStockSummaryDto>('back-in-stock/summary'),

  deleteBackInStockSubscription: (id: string) =>
    apiDelete(`back-in-stock/${encodeURIComponent(id)}`),

  processBackInStockNow: () =>
    apiPost<{ notifiedCount: number }>('back-in-stock/process', {}),

  // ============================================
  // Gift Cards API
  // ============================================

  // The search can be a whole code. It is sent in the body, because servers write URLs to their logs.
  getGiftCards: (query: GiftCardQueryDto = {}) =>
    apiPost<GiftCardPageDto>('gift-cards/search', query),

  getGiftCard: (id: string) =>
    apiGet<GiftCardDetailDto>(`gift-cards/${encodeURIComponent(id)}`),

  revealGiftCardCode: (id: string) =>
    apiPost<GiftCardCodeDto>(`gift-cards/${encodeURIComponent(id)}/reveal-code`),

  getWaitingGiftCards: (invoiceId: string) =>
    apiGet<WaitingGiftCardDto[]>(`gift-cards/purchased/${encodeURIComponent(invoiceId)}`),

  issueWaitingGiftCard: (invoiceId: string, request: IssueWaitingGiftCardDto) =>
    apiPost<GiftCardDetailDto>(`gift-cards/purchased/${encodeURIComponent(invoiceId)}/issue`, request),

  createGiftCard: (request: CreateGiftCardDto) =>
    apiPost<GiftCardDetailDto>('gift-cards', request),

  bulkGenerateGiftCards: (request: BulkGenerateGiftCardsDto) =>
    apiPost<BulkGenerateGiftCardsResultDto>('gift-cards/bulk', request),

  activateGiftCard: (id: string) =>
    apiPost<GiftCardDetailDto>(`gift-cards/${encodeURIComponent(id)}/activate`),

  reloadGiftCard: (id: string, request: ReloadGiftCardDto) =>
    apiPost<GiftCardDetailDto>(`gift-cards/${encodeURIComponent(id)}/reload`, request),

  adjustGiftCardBalance: (id: string, request: AdjustGiftCardBalanceDto) =>
    apiPost<GiftCardDetailDto>(`gift-cards/${encodeURIComponent(id)}/adjust`, request),

  suspendGiftCard: (id: string, reason?: string) =>
    apiPost<GiftCardDetailDto>(`gift-cards/${encodeURIComponent(id)}/suspend`, { reason }),

  cancelGiftCard: (id: string, reason?: string) =>
    apiPost<GiftCardDetailDto>(`gift-cards/${encodeURIComponent(id)}/cancel`, { reason }),

  // ============================================
  // Draft Orders & B2B Quotes API
  // ============================================

  getDraftOrders: (params?: { status?: string; search?: string; page?: number; pageSize?: number }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<DraftOrderPageDto>(`draft-orders${queryString ? `?${queryString}` : ''}`);
  },

  getDraftOrder: (id: string) =>
    apiGet<DraftOrderDetailDto>(`draft-orders/${encodeURIComponent(id)}`),

  createDraftOrder: (request: CreateDraftOrderDto) =>
    apiPost<DraftOrderDetailDto>('draft-orders', request),

  updateDraftOrder: (id: string, request: CreateDraftOrderDto) =>
    apiPut<DraftOrderDetailDto>(`draft-orders/${encodeURIComponent(id)}`, request),

  convertDraftOrderPrices: (id: string, request: ConvertDraftOrderPricesDto) =>
    apiPost<ConvertDraftOrderPricesResultDto>(`draft-orders/${encodeURIComponent(id)}/convert-prices`, request),

  generateDraftOrderPaymentLink: (id: string, request: GenerateDraftPaymentLinkDto) =>
    apiPost<DraftPaymentLinkResultDto>(`draft-orders/${encodeURIComponent(id)}/payment-link`, request),

  convertDraftOrder: (id: string, request: ConvertDraftOrderDto) =>
    apiPost<ConvertDraftOrderResultDto>(
      `draft-orders/${encodeURIComponent(id)}/convert`,
      request,
    ),

  cancelDraftOrder: (id: string) =>
    apiPost(`draft-orders/${encodeURIComponent(id)}/cancel`),

  deleteDraftOrder: (id: string) =>
    apiDelete(`draft-orders/${encodeURIComponent(id)}`),

  downloadDraftOrderQuotePdf: async (id: string): Promise<{ blob?: Blob; error?: Error }> => {
    try {
      const headers = await getHeaders();
      const response = await apiFetch(`${apiConfig.baseUrl}${API_BASE}/draft-orders/${encodeURIComponent(id)}/quote-pdf`, {
        method: 'GET',
        headers,
        credentials: apiConfig.credentials,
      });
      if (!response.ok) {
        return { error: new Error(await extractApiErrorMessage(response)) };
      }
      return { blob: await response.blob() };
    } catch (error) {
      return { error: error instanceof Error ? error : new Error(String(error)) };
    }
  },

  // ============================================
  // Multi-Store Management API
  // ============================================

  getAccessibleStores: () =>
    apiGet<AccessibleStoresResponseDto>('stores/accessible'),

  getStores: (includeInactive = true) =>
    apiGet<StoreSummaryDto[]>(`stores?includeInactive=${includeInactive ? 'true' : 'false'}`),

  getStoreManagementOptions: () =>
    apiGet<StoreManagementOptionsDto>('stores/options'),

  getStore: (storeId: string) =>
    apiGet<StoreDetailDto>(`stores/${encodeURIComponent(storeId)}`),

  createStore: (request: CreateStoreDto) =>
    apiPost<StoreSummaryDto>('stores', request),

  changeStoreMetadata: (storeId: string, request: ChangeStoreMetadataDto) =>
    apiPatch<StoreSummaryDto>(`stores/${encodeURIComponent(storeId)}`, request),

  getStoreOpenBusiness: (storeId: string) =>
    apiGet<StoreOpenBusinessDto>(`stores/${encodeURIComponent(storeId)}/open-business`),

  archiveStore: (storeId: string) =>
    apiDelete(`stores/${encodeURIComponent(storeId)}`),

  changeStoreDomains: (storeId: string, request: ChangeStoreDomainsDto) =>
    apiPatch<StoreDomainDto[]>(`stores/${encodeURIComponent(storeId)}/domains`, request),

  changeStoreCatalog: (storeId: string, request: ChangeStoreCatalogDto) =>
    apiPatch<void>(`stores/${encodeURIComponent(storeId)}/catalog`, request),

  changeStoreWarehouses: (storeId: string, request: ChangeStoreWarehousesDto) =>
    apiPatch<void>(`stores/${encodeURIComponent(storeId)}/warehouses`, request),

  getStoreProviderOverrides: (storeId: string) =>
    apiGet<StoreProviderOverrideSummaryDto[]>(`stores/${encodeURIComponent(storeId)}/providers`),

  revertProviderOverride: (storeId: string, providerType: string, providerKey: string) =>
    apiDelete(`stores/${encodeURIComponent(storeId)}/providers/${encodeURIComponent(providerType)}/${encodeURIComponent(providerKey)}`),

  getProductStores: (productRootId: string) =>
    apiGet<string[]>(`products/${encodeURIComponent(productRootId)}/stores`),

  changeProductStores: (productRootId: string, request: ChangeProductStoresDto) =>
    apiPatch<void>(`products/${encodeURIComponent(productRootId)}/stores`, request),

  // ============================================
  // Markets & Fixed Price Lists API (Milestone P4)
  // ============================================

  getMarkets: (includeInactive = true) =>
    apiGet<MarketDto[]>(`markets?includeInactive=${includeInactive ? 'true' : 'false'}`),

  getMarket: (id: string) =>
    apiGet<MarketDto>(`markets/${encodeURIComponent(id)}`),

  createMarket: (request: CreateMarketDto) =>
    apiPost<MarketDto>('markets', request),

  updateMarket: (id: string, request: UpdateMarketDto) =>
    apiPut<MarketDto>(`markets/${encodeURIComponent(id)}`, request),

  deleteMarket: (id: string) =>
    apiDelete(`markets/${encodeURIComponent(id)}`),

  getPriceLists: (includeInactive = true) =>
    apiGet<PriceListDto[]>(`price-lists?includeInactive=${includeInactive ? 'true' : 'false'}`),

  getPriceList: (id: string) =>
    apiGet<PriceListDto>(`price-lists/${encodeURIComponent(id)}`),

  createPriceList: (request: CreatePriceListDto) =>
    apiPost<PriceListDto>('price-lists', request),

  updatePriceList: (id: string, request: UpdatePriceListDto) =>
    apiPut<PriceListDto>(`price-lists/${encodeURIComponent(id)}`, request),

  deletePriceList: (id: string) =>
    apiDelete(`price-lists/${encodeURIComponent(id)}`),

  upsertPriceListEntries: (id: string, entries: UpsertPriceListEntryDto[]) =>
    apiPut<PriceListEntryDto[]>(`price-lists/${encodeURIComponent(id)}/entries`, entries),

  deletePriceListEntry: (id: string, entryId: string) =>
    apiDelete(`price-lists/${encodeURIComponent(id)}/entries/${encodeURIComponent(entryId)}`),

  // ============================================
  // Multi-Language Localization API (Milestone P4)
  // ============================================

  getConfiguredLanguages: () =>
    apiGet<LanguagesOverviewDto>('localization/languages'),

  getProductTranslatedCultures: (productRootId: string) =>
    apiGet<string[]>(`localization/products/${encodeURIComponent(productRootId)}/cultures`),

  getProductTranslation: (productRootId: string, culture: string) =>
    apiGet<ProductRootTranslationDto>(
      `localization/products/${encodeURIComponent(productRootId)}/translations/${encodeURIComponent(culture)}`,
    ),

  saveProductTranslation: (productRootId: string, culture: string, dto: ProductRootTranslationDto) =>
    apiPut<ProductRootTranslationDto>(
      `localization/products/${encodeURIComponent(productRootId)}/translations/${encodeURIComponent(culture)}`,
      dto,
    ),

  getCollectionTranslation: (collectionId: string, culture: string) =>
    apiGet<SimpleEntityTranslationDto>(
      `localization/collections/${encodeURIComponent(collectionId)}/translations/${encodeURIComponent(culture)}`,
    ),

  saveCollectionTranslation: (collectionId: string, culture: string, dto: SimpleEntityTranslationDto) =>
    apiPut<SimpleEntityTranslationDto>(
      `localization/collections/${encodeURIComponent(collectionId)}/translations/${encodeURIComponent(culture)}`,
      dto,
    ),

  getFilterTranslation: (filterId: string, culture: string) =>
    apiGet<SimpleEntityTranslationDto>(
      `localization/filters/${encodeURIComponent(filterId)}/translations/${encodeURIComponent(culture)}`,
    ),

  saveFilterTranslation: (filterId: string, culture: string, dto: SimpleEntityTranslationDto) =>
    apiPut<SimpleEntityTranslationDto>(
      `localization/filters/${encodeURIComponent(filterId)}/translations/${encodeURIComponent(culture)}`,
      dto,
    ),

  getShippingOptionTranslation: (shippingOptionId: string, culture: string) =>
    apiGet<SimpleEntityTranslationDto>(
      `localization/shipping-options/${encodeURIComponent(shippingOptionId)}/translations/${encodeURIComponent(culture)}`,
    ),

  saveShippingOptionTranslation: (shippingOptionId: string, culture: string, dto: SimpleEntityTranslationDto) =>
    apiPut<SimpleEntityTranslationDto>(
      `localization/shipping-options/${encodeURIComponent(shippingOptionId)}/translations/${encodeURIComponent(culture)}`,
      dto,
    ),

  getEmailTranslation: (emailConfigurationId: string, culture: string) =>
    apiGet<EmailConfigurationTranslationDto>(
      `localization/emails/${encodeURIComponent(emailConfigurationId)}/translations/${encodeURIComponent(culture)}`,
    ),

  saveEmailTranslation: (emailConfigurationId: string, culture: string, dto: EmailConfigurationTranslationDto) =>
    apiPut<EmailConfigurationTranslationDto>(
      `localization/emails/${encodeURIComponent(emailConfigurationId)}/translations/${encodeURIComponent(culture)}`,
      dto,
    ),

  // ============================================
  // Subscriptions, Bundles & Search Providers API (Milestone P5)
  // ============================================

  getSubscriptions: (params?: {
    page?: number;
    pageSize?: number;
    status?: number | string;
    customerId?: string;
    providerAlias?: string;
    search?: string;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<SubscriptionPageDto>(`subscriptions${queryString ? `?${queryString}` : ''}`);
  },

  getSubscription: (id: string) =>
    apiGet<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}`),

  getSubscriptionMetrics: () =>
    apiGet<SubscriptionMetricsDto>('subscriptions/metrics'),

  pauseSubscription: (id: string, resumeAtUtc?: string | null) =>
    apiPost<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/pause`, { resumeAtUtc: resumeAtUtc ?? null }),

  resumeSubscription: (id: string) =>
    apiPost<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/resume`),

  /** When the payment provider does not cancel it, nothing is changed and the error is a CancelRefusedError. */
  cancelSubscription: (id: string, body?: { cancelAtPeriodEnd?: boolean; reason?: string | null }) =>
    apiPost<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/cancel`, {
      cancelAtPeriodEnd: body?.cancelAtPeriodEnd ?? true,
      reason: body?.reason ?? null,
    }),

  /** For a subscription that staff stopped at the payment provider themselves, after a CancelRefusedError. */
  cancelStoppedSubscription: (id: string, reason?: string | null) =>
    apiPost<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/cancel-stopped`, { reason: reason ?? null }),

  /** With a confirmed total that is not the real one, nothing is changed and the answer is a RenewalPriceChangeError. */
  updateSubscriptionQuantity: (id: string, quantity: number, confirmedRenewalTotal?: number) =>
    apiPut<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/quantity`, { quantity, confirmedRenewalTotal }),

  syncSubscription: (id: string) =>
    apiPost<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/sync`),

  /** Without the confirmed total, an address that makes each renewal cost more is refused with a RenewalPriceChangeError. */
  updateSubscriptionShippingAddress: (
    id: string,
    shippingAddress: SubscriptionAddressDto,
    confirmedRenewalTotal?: number,
  ) =>
    apiPut<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/shipping-address`, {
      shippingAddress,
      confirmedRenewalTotal,
    }),

  skipSubscriptionNextDelivery: (id: string) =>
    apiPost<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/skip`),

  updateSubscriptionPaymentMethod: (id: string, savedPaymentMethodId: string) =>
    apiPut<SubscriptionDetailDto>(`subscriptions/${encodeURIComponent(id)}/payment-method`, { savedPaymentMethodId }),

  /** The subscriptions of an order that were paid but not set up. */
  getSubscriptionSetUp: (invoiceId: string) =>
    apiGet<SubscriptionSetUpDto>(`orders/${encodeURIComponent(invoiceId)}/subscription-set-up`),

  /** Sets one of them up. The customer is not charged again. Answers with what is still missing. */
  setUpSubscription: (invoiceId: string, lineItemId: string, hasCheckedProvider: boolean) =>
    apiPost<SubscriptionSetUpDto>(`orders/${encodeURIComponent(invoiceId)}/subscription-set-up`, { lineItemId, hasCheckedProvider }),

  getSellingPlanGroups: (includeInactive = true) =>
    apiGet<SellingPlanGroupDto[]>(`selling-plans?includeInactive=${includeInactive ? 'true' : 'false'}`),

  getSellingPlanGroup: (id: string) =>
    apiGet<SellingPlanGroupDto>(`selling-plans/${encodeURIComponent(id)}`),

  createSellingPlanGroup: (body: CreateSellingPlanGroupDto) =>
    apiPost<SellingPlanGroupDto>('selling-plans', body),

  updateSellingPlanGroup: (id: string, body: UpdateSellingPlanGroupDto) =>
    apiPut<SellingPlanGroupDto>(`selling-plans/${encodeURIComponent(id)}`, body),

  deleteSellingPlanGroup: (id: string) =>
    apiDelete<void>(`selling-plans/${encodeURIComponent(id)}`),

  getProductSellingPlans: (productRootId: string) =>
    apiGet<ProductSellingPlansDto>(`products/${encodeURIComponent(productRootId)}/selling-plans`),

  changeProductSellingPlans: (productRootId: string, request: ChangeProductSellingPlansDto) =>
    apiPatch<ProductSellingPlansDto>(`products/${encodeURIComponent(productRootId)}/selling-plans`, request),

  getProductBundleConfig: (productId: string, warehouseId?: string) =>
    apiGet<ProductBundleConfigDto>(
      `products/${encodeURIComponent(productId)}/bundle-components${warehouseId ? `?warehouseId=${encodeURIComponent(warehouseId)}` : ''}`,
    ),

  saveProductBundleConfig: (productId: string, body: unknown) =>
    apiPut<ProductBundleConfigDto>(`products/${encodeURIComponent(productId)}/bundle-components`, body),

  getSearchProviders: () =>
    apiGet<SearchProviderInfoDto[]>('search-providers'),

  activateSearchProvider: (key: string) =>
    apiPut<{ activated: string }>(`search-providers/${encodeURIComponent(key)}/activate`),

  saveSearchProviderSettings: (key: string, configuration: Record<string, string | null>) =>
    apiPut<{ saved: string }>(`search-providers/${encodeURIComponent(key)}/settings`, { configuration }),

  rebuildSearchIndex: () =>
    apiPost<SearchIndexStatsDto>('search-providers/rebuild'),

  getSearchIndexStats: () =>
    apiGet<SearchIndexStatsDto>('search-providers/stats'),

  exportStoreConfig: () =>
    apiGet<StoreConfigSnapshotDto>('config-sync/export'),

  previewStoreConfigImport: (request: ConfigSyncImportRequestDto) =>
    apiPost<ConfigSyncDiffResultDto>('config-sync/preview', request),

  importStoreConfig: (request: ConfigSyncImportRequestDto) =>
    apiPost<ConfigSyncDiffResultDto>('config-sync/import', request),

  // ============================================
  // Returns / RMA API (Phase 5)
  // ============================================

  getReturns: (params?: ReturnQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<ReturnPageDto>(`returns${queryString ? `?${queryString}` : ''}`);
  },

  getReturnStats: () =>
    apiGet<ReturnStatsDto>('returns/stats'),

  getReturn: (id: string) =>
    apiGet<ReturnDetailDto>(`returns/${encodeURIComponent(id)}`),

  updateReturnNotes: (id: string, staffNotes: string | null) =>
    apiPut<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/notes`, { staffNotes }),

  getReturnByRmaNumber: (rmaNumber: string) =>
    apiGet<ReturnDetailDto>(`returns/by-rma/${encodeURIComponent(rmaNumber)}`),

  getInvoiceReturns: (invoiceId: string) =>
    apiGet<ReturnListItemDto[]>(`invoices/${encodeURIComponent(invoiceId)}/returns`),

  getReturnEligibility: (invoiceId: string) =>
    apiGet<ReturnEligibilityDto>(`invoices/${encodeURIComponent(invoiceId)}/return-eligibility`),

  createReturn: (invoiceId: string, dto: CreateReturnRequestDto) =>
    apiPost<ReturnDetailDto>(`invoices/${encodeURIComponent(invoiceId)}/returns`, dto),

  approveReturn: (id: string, dto?: ApproveReturnDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/approve`, dto ?? {}),

  rejectReturn: (id: string, dto: RejectReturnDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/reject`, dto),

  markReturnInTransit: (id: string, dto: MarkReturnInTransitDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/in-transit`, dto),

  receiveReturn: (id: string, dto: ReceiveReturnDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/receive`, dto),

  previewReturnRefund: (id: string, dto?: ProcessReturnRefundDto) =>
    apiPost<ReturnRefundPreviewDto>(`returns/${encodeURIComponent(id)}/refund/preview`, dto ?? {}),

  processReturnRefund: (id: string, dto?: ProcessReturnRefundDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/refund`, dto ?? {}),

  restockReturnItems: (id: string, dto?: RestockReturnItemsDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/restock`, dto ?? {}),

  cancelReturn: (id: string, dto: CancelReturnDto) =>
    apiPost<ReturnDetailDto>(`returns/${encodeURIComponent(id)}/cancel`, dto),

  getReturnReasons: (activeOnly = false) =>
    apiGet<ReturnReasonDto[]>(`return-reasons${activeOnly ? '?activeOnly=true' : ''}`),

  createReturnReason: (dto: CreateReturnReasonDto) =>
    apiPost<ReturnReasonDto>('return-reasons', dto),

  updateReturnReason: (id: string, dto: UpdateReturnReasonDto) =>
    apiPut<ReturnReasonDto>(`return-reasons/${encodeURIComponent(id)}`, dto),

  reorderReturnReasons: (orderedIds: string[]) =>
    apiPut<void>('return-reasons/reorder', { orderedIds }),

  deleteReturnReason: (id: string) =>
    apiDelete(`return-reasons/${encodeURIComponent(id)}`),

  // ============================================
  // Product SEO: URL Change History, Redirects & Sitemap API (Phase 12)
  // ============================================

  getProductSitemapSummary: () =>
    apiGet<ProductSitemapSummaryDto>('products/seo/sitemap-summary'),

  getProductUrlHistory: (productRootId: string, resolution?: ProductUrlChangeResolution) => {
    const queryString = buildQueryString({ resolution });
    return apiGet<ProductUrlHistoryItemDto[]>(
      `products/${encodeURIComponent(productRootId)}/url-history${queryString ? `?${queryString}` : ''}`,
    );
  },

  queryProductUrlHistory: (params?: ProductUrlHistoryQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<ProductUrlHistoryPageDto>(`products/url-history${queryString ? `?${queryString}` : ''}`);
  },

  exportProductUrlHistoryCsv: (params?: {
    resolution?: ProductUrlChangeResolution | '';
    productRootId?: string;
    search?: string;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiDownloadBlob(
      'GET',
      `products/url-history/export${queryString ? `?${queryString}` : ''}`,
      'product-url-changes.csv',
    );
  },

  dismissProductUrlChange: (historyId: string) =>
    apiPost<{ dismissedCount: number }>(`products/url-history/${encodeURIComponent(historyId)}/dismiss`),

  dismissAllProductUrlChanges: (productRootId: string) =>
    apiPost<{ dismissedCount: number }>(`products/${encodeURIComponent(productRootId)}/url-history/dismiss-all`),

  activateRedirectFromHistory: (historyId: string, dto?: ActivateRedirectFromHistoryDto) =>
    apiPost<UrlRedirectDto>(
      `products/url-history/${encodeURIComponent(historyId)}/activate-redirect`,
      dto ?? { statusCode: 301 },
    ),

  queryUrlRedirects: (params?: UrlRedirectQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<UrlRedirectPageDto>(`products/redirects${queryString ? `?${queryString}` : ''}`);
  },

  getUrlRedirect: (id: string) =>
    apiGet<UrlRedirectDto>(`products/redirects/${encodeURIComponent(id)}`),

  createUrlRedirect: (dto: CreateUrlRedirectDto) =>
    apiPost<UrlRedirectDto>('products/redirects', dto),

  updateUrlRedirect: (id: string, dto: UpdateUrlRedirectDto) =>
    apiPut<UrlRedirectDto>(`products/redirects/${encodeURIComponent(id)}`, dto),

  deleteUrlRedirect: (id: string) =>
    apiDelete(`products/redirects/${encodeURIComponent(id)}`),

  exportUrlRedirectsCsv: (params?: {
    search?: string;
    productRootId?: string;
    culture?: string;
    statusCode?: number;
    isFromHistory?: boolean;
  }) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiDownloadBlob(
      'GET',
      `products/redirects/export${queryString ? `?${queryString}` : ''}`,
      'product-url-redirects.csv',
    );
  },

  importUrlRedirectsCsv: (file: File, overwriteExisting = false) => {
    const formData = new FormData();
    formData.append('file', file);
    const queryString = buildQueryString({ overwriteExisting });
    return apiPostMultipart<UrlRedirectCsvImportResultDto>(
      `products/redirects/import${queryString ? `?${queryString}` : ''}`,
      formData,
    );
  },

  searchBackofficeGlobal: (
    params: BackofficeGlobalSearchQueryParams,
    options?: { signal?: AbortSignal },
  ) => {
    const queryParts: string[] = [];
    if (params.query.trim()) {
      queryParts.push(`query=${encodeURIComponent(params.query.trim())}`);
    }
    if (typeof params.skip === 'number' && params.skip > 0) {
      queryParts.push(`skip=${encodeURIComponent(String(params.skip))}`);
    }
    if (typeof params.take === 'number' && params.take > 0) {
      queryParts.push(`take=${encodeURIComponent(String(params.take))}`);
    }
    if (params.entityTypes && params.entityTypes.length > 0) {
      for (const entityType of params.entityTypes) {
        if (entityType.trim()) {
          queryParts.push(`entityTypes=${encodeURIComponent(entityType.trim())}`);
        }
      }
    }
    const queryString = queryParts.join('&');
    return apiGet<BackofficeGlobalSearchResultDto>(
      `search/global${queryString ? `?${queryString}` : ''}`,
      options,
    );
  },

  // ============================================
  // M2M Admin API Keys
  // ============================================

  getCommerceApiKeys: () =>
    apiGet<CommerceApiKeyListDto>('api-keys'),

  getCommerceApiKey: (id: string) =>
    apiGet<CommerceApiKeyDto>(`api-keys/${encodeURIComponent(id)}`),

  getCommerceApiKeyPermissions: () =>
    apiGet<CommerceApiKeyPermissionOptionDto[]>('api-keys/permissions'),

  createCommerceApiKey: (dto: CreateCommerceApiKeyDto) =>
    apiPost<CreateCommerceApiKeyResultDto>('api-keys', dto),

  updateCommerceApiKey: (id: string, dto: UpdateCommerceApiKeyDto) =>
    apiPut<CommerceApiKeyDto>(`api-keys/${encodeURIComponent(id)}`, dto),

  rotateCommerceApiKey: (id: string) =>
    apiPost<CreateCommerceApiKeyResultDto>(`api-keys/${encodeURIComponent(id)}/rotate`),

  revokeCommerceApiKey: (id: string) =>
    apiPost<{ revoked: boolean }>(`api-keys/${encodeURIComponent(id)}/revoke`),

  deleteCommerceApiKey: (id: string) =>
    apiDelete(`api-keys/${encodeURIComponent(id)}`),

  // ============================================
  // Compliance Audit Trail
  // ============================================

  queryAuditTrail: (params?: AuditTrailQueryParams) => {
    const queryString = buildQueryString(params as Record<string, unknown>);
    return apiGet<AuditTrailPageDto>(`audit${queryString ? `?${queryString}` : ''}`);
  },

  getAuditTrailEntry: (id: string) =>
    apiGet<AuditTrailEntryDto>(`audit/${encodeURIComponent(id)}`),

  getAuditTrailFilterOptions: () =>
    apiGet<AuditTrailFilterOptionsDto>('audit/filter-options'),

  getAuditEntityHistory: (entityType: string, entityId: string) =>
    apiGet<AuditTrailEntryDto[]>(
      `audit/entity/${encodeURIComponent(entityType)}/${encodeURIComponent(entityId)}`,
    ),

  getAuditUserActivity: (userId: string, from?: string, to?: string) => {
    const queryString = buildQueryString({ from, to });
    return apiGet<AuditTrailEntryDto[]>(
      `audit/user/${encodeURIComponent(userId)}${queryString ? `?${queryString}` : ''}`,
    );
  },

  getAuditByCorrelationId: (correlationId: string) =>
    apiGet<AuditTrailEntryDto[]>(`audit/correlation/${encodeURIComponent(correlationId)}`),

  exportAuditTrail: (request: AuditTrailExportRequestDto) => {
    const ext =
      request.format === ExportFormat.Json
        ? 'json'
        : request.format === ExportFormat.Pdf
          ? 'pdf'
          : 'csv';
    const dateStamp = new Date().toISOString().slice(0, 10);
    return apiDownloadBlob('POST', 'audit/export', `audit-trail-${dateStamp}.${ext}`, request);
  },
};
