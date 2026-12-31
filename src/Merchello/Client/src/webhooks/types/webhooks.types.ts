import { lookupLocalizedTerm } from "@localization/utils/localize.js";

// Webhook Authentication Types
export enum WebhookAuthType {
  None = 0,
  HmacSha256 = 1,
  HmacSha512 = 2,
  BearerToken = 3,
  ApiKey = 4,
  BasicAuth = 5,
}

// Outbound Delivery Status
export enum OutboundDeliveryStatus {
  Pending = 0,
  Sending = 1,
  Succeeded = 2,
  Failed = 3,
  Retrying = 4,
  Abandoned = 5,
}

// Outbound Delivery Type
export enum OutboundDeliveryType {
  Webhook = 0,
  Email = 1,
  UcpWebhook = 2,
}

// Webhook Subscription DTOs
export interface WebhookSubscriptionDto {
  id: string;
  name: string;
  topic: string;
  topicDisplayName: string;
  targetUrl: string;
  isActive: boolean;
  authType: WebhookAuthType;
  authTypeDisplay: string;
  successCount: number;
  failureCount: number;
  consecutiveFailures: number;
  autoDisabledAtUtc: string | null;
  autoDisabledReason: string | null;
  isAutoDisabled: boolean;
  lastTriggeredUtc: string | null;
  lastSuccessUtc: string | null;
  lastErrorMessage: string | null;
  dateCreated: string;
  secret?: string | null;
}

export interface WebhookSubscriptionDetailDto extends WebhookSubscriptionDto {
  authHeaderName?: string | null;
  hasAuthHeaderValue?: boolean;
  apiVersion: string | null;
  timeoutSeconds: number;
  filterExpression: string | null;
  headers: Record<string, string>;
  recentDeliveries: OutboundDeliveryDto[];
}

export interface CreateWebhookSubscriptionDto {
  name: string;
  topic: string;
  targetUrl: string;
  authType?: WebhookAuthType;
  authHeaderName?: string;
  authHeaderValue?: string;
  timeoutSeconds?: number;
  filterExpression?: string;
  headers?: Record<string, string>;
}

export interface UpdateWebhookSubscriptionDto {
  name?: string;
  targetUrl?: string;
  isActive?: boolean;
  authType?: WebhookAuthType;
  authHeaderName?: string;
  authHeaderValue?: string;
  timeoutSeconds?: number;
  filterExpression?: string;
  headers?: Record<string, string>;
}

// Outbound Delivery DTOs
export interface OutboundDeliveryDto {
  id: string;
  deliveryType: OutboundDeliveryType;
  deliveryTypeDisplay: string;
  configurationId: string;
  topic: string;
  entityId: string | null;
  entityType: string | null;
  status: OutboundDeliveryStatus;
  statusDisplay: string;
  statusCssClass: string;
  responseStatusCode: number | null;
  errorMessage: string | null;
  dateCreated: string;
  dateSent?: string | null;
  dateCompleted: string | null;
  nextRetryUtc?: string | null;
  durationMs: number;
  attemptNumber: number;
}

export interface OutboundDeliveryDetailDto extends OutboundDeliveryDto {
  // Webhook-specific
  targetUrl: string | null;
  requestBody: string | null;
  requestHeaders: string | null;
  responseBody: string | null;
  responseHeaders: string | null;
  // Email-specific (not used for webhooks but included for completeness)
  emailRecipients: string | null;
  emailSubject: string | null;
  emailFrom: string | null;
  emailBody: string | null;
  /** The request and response bodies are hidden because this user may not view customers. */
  isCustomerDataHidden?: boolean;
}

// Webhook Topic DTOs
export interface WebhookTopicDto {
  key: string;
  displayName: string;
  description: string;
  category: string;
  samplePayload: string | null;
}

export interface WebhookTopicCategoryDto {
  name: string;
  topics: WebhookTopicDto[];
}

// Stats and Result DTOs
export interface WebhookStatsDto {
  totalSubscriptions: number;
  activeSubscriptions: number;
  totalDeliveries: number;
  successfulDeliveries: number;
  failedDeliveries: number;
  pendingDeliveries: number;
  abandonedDeliveries: number;
  successRate: number;
  averageResponseTimeMs: number;
  lastDeliveryUtc: string | null;
}

export interface OutboundDeliveryResultDto {
  success: boolean;
  statusCode: number | null;
  responseBody: string | null;
  errorMessage: string | null;
  durationMs: number;
  deliveryId: string | null;
}

export interface PingWebhookDto {
  url: string;
}

// Query Parameters
export interface WebhookSubscriptionQueryParams {
  topic?: string;
  isActive?: boolean;
  searchTerm?: string;
  page?: number;
  pageSize?: number;
  sortBy?: string;
  sortDirection?: string;
}

export interface OutboundDeliveryQueryParams {
  status?: OutboundDeliveryStatus;
  statuses?: OutboundDeliveryStatus[];
  page?: number;
  pageSize?: number;
}

// Paginated Response (mirrors C# PaginatedList<T>)
export interface WebhookSubscriptionPageDto {
  items: WebhookSubscriptionDto[];
  pageIndex?: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage?: boolean;
  hasNextPage?: boolean;
}

export interface OutboundDeliveryPageDto {
  items: OutboundDeliveryDto[];
  pageIndex?: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage?: boolean;
  hasNextPage?: boolean;
}

// Modal Data Types
export interface WebhookSubscriptionModalData {
  subscription?: WebhookSubscriptionDetailDto;
  topics: WebhookTopicCategoryDto[];
}

export interface WebhookSubscriptionModalValue {
  saved: boolean;
}

export interface WebhookTestModalData {
  subscription: WebhookSubscriptionDto;
}

export interface WebhookTestModalValue {
  tested: boolean;
}

export interface DeliveryDetailModalData {
  deliveryId: string;
}

export interface DeliveryDetailModalValue {
  retried: boolean;
}

// Helper function to get auth type display options
export function getAuthTypeOptions(): Array<{ name: string; value: string }> {
  return [
    {
      name: lookupLocalizedTerm("merchelloWebhooks_authNone") ?? "None",
      value: String(WebhookAuthType.None),
    },
    {
      name:
        lookupLocalizedTerm("merchelloWebhooks_authHmacSha256Recommended") ??
        "HMAC-SHA256 (Recommended)",
      value: String(WebhookAuthType.HmacSha256),
    },
    {
      name: lookupLocalizedTerm("merchelloWebhooks_authHmacSha512") ?? "HMAC-SHA512",
      value: String(WebhookAuthType.HmacSha512),
    },
    {
      name: lookupLocalizedTerm("merchelloWebhooks_authBearerToken") ?? "Bearer Token",
      value: String(WebhookAuthType.BearerToken),
    },
    {
      name: lookupLocalizedTerm("merchelloWebhooks_authApiKey") ?? "API Key",
      value: String(WebhookAuthType.ApiKey),
    },
    {
      name: lookupLocalizedTerm("merchelloWebhooks_authBasicAuth") ?? "Basic Auth",
      value: String(WebhookAuthType.BasicAuth),
    },
  ];
}
