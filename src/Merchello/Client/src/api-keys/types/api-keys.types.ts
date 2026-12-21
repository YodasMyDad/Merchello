export interface CommerceApiKeyDto {
  id: string;
  storeId: string | null;
  storeName: string | null;
  name: string;
  description: string | null;
  keyPrefix: string;
  permissions: string[];
  rateLimitPerMinute: number;
  allowedIpCidrs: string[];
  expiresAtUtc: string | null;
  lastUsedAtUtc: string | null;
  isRevoked: boolean;
  revokedAtUtc: string | null;
  revokedByUserName: string | null;
  createdByUserName: string | null;
  isActive: boolean;
  isExpired: boolean;
  statusLabel: string;
  statusCssClass: string;
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface CommerceApiKeyListDto {
  items: CommerceApiKeyDto[];
  totalCount: number;
}

export interface CreateCommerceApiKeyDto {
  name: string;
  description?: string | null;
  storeId?: string | null;
  permissions: string[];
  rateLimitPerMinute?: number;
  allowedIpCidrs?: string[];
  expiresInDays?: number | null;
  expiresAtUtc?: string | null;
}

export interface CreateCommerceApiKeyResultDto {
  apiKey: CommerceApiKeyDto;
  plaintextKey: string;
}

export interface UpdateCommerceApiKeyDto {
  name?: string;
  description?: string | null;
  permissions?: string[];
  rateLimitPerMinute?: number;
  allowedIpCidrs?: string[];
  expiresAtUtc?: string | null;
  clearExpiration?: boolean;
}

export interface CommerceApiKeyPermissionOptionDto {
  verb: string;
  group: string;
  label: string;
  description: string;
}

export interface ApiKeyModalData {
  apiKey?: CommerceApiKeyDto;
  permissions: CommerceApiKeyPermissionOptionDto[];
  readonly?: boolean;
}

export interface ApiKeyModalValue {
  saved: boolean;
  updatedName?: string;
  createdResult?: CreateCommerceApiKeyResultDto;
}
