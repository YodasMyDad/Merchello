/**
 * TypeScript DTOs mirroring C# Merchello.Core.Mcp.Dtos & StoreConfigurationMcpDto identically (camelCase).
 */

export interface StoreConfigurationMcpDto {
  enabled: boolean;
  allowWriteProposals: boolean;
  publicBaseUrl?: string | null;
  dailyToolCallQuota: number;
  defaultRateLimitPerMinute: number;
  allowedScopes: string[];
}

export interface McpScopeInfoDto {
  name: string;
  description: string;
  isWriteScope: boolean;
  requiredPermissions: string[];
  userCanGrant: boolean;
}

export interface McpQuickConnectSnippetsDto {
  mcpServerUrl: string;
  claudeDesktopJson: string;
  cursorJson: string;
  vsCodeJson?: string;
  claudeCodeCommand: string;
  pairedUmbracoMcpJson?: string;
  filteringHint?: string;
  localhostTunnelHint: string;
}

export interface McpOverviewDto {
  hostAllowEnable: boolean;
  storeEnabled: boolean;
  effectiveEnabled: boolean;
  allowWriteProposals: boolean;
  mcpEndpointUrl: string;
  oauthIssuerUrl: string;
  protectedResourceMetadataUrl: string;
  dailyToolCallQuota: number;
  defaultRateLimitPerMinute: number;
  allowedScopes: string[];
  connectedGrantsCount: number;
  activeApiKeysCount: number;
  pendingProposalsCount: number;
  supportedScopes: McpScopeInfoDto[];
  quickConnectSnippets: McpQuickConnectSnippetsDto;
}

export interface McpSelfTestResultDto {
  succeeded: boolean;
  protocolVersion: string;
  serverName: string;
  serverVersion: string;
  toolCount: number;
  resourceCount: number;
  resourceTemplateCount?: number;
  promptCount: number;
  errorMessage?: string | null;
  steps: string[];
}

export interface McpOAuthGrantDto {
  id: string;
  clientId: string;
  clientName: string;
  userKey: string;
  userName: string;
  scopes: string[];
  accessTokenPrefix: string;
  accessTokenExpiresAtUtc: string;
  refreshTokenExpiresAtUtc: string;
  rateLimitPerMinute: number;
  lastUsedAtUtc?: string | null;
  revokedAtUtc?: string | null;
  revokedReason?: string | null;
  isActive: boolean;
  dateCreatedUtc: string;
}

export interface McpOAuthGrantListDto {
  items: McpOAuthGrantDto[];
  totalCount: number;
}

export interface McpApiKeyDto {
  id: string;
  name: string;
  keyPrefix: string;
  userKey: string;
  userName: string;
  scopes: string[];
  rateLimitPerMinute: number;
  expiresAtUtc?: string | null;
  lastUsedAtUtc?: string | null;
  revokedAtUtc?: string | null;
  isActive: boolean;
  dateCreatedUtc: string;
}

export interface McpApiKeyListDto {
  items: McpApiKeyDto[];
  totalCount: number;
}

export interface CreateMcpApiKeyDto {
  name: string;
  scopes: string[];
  rateLimitPerMinute?: number | null;
  expiresInDays?: number | null;
}

export interface CreateMcpApiKeyResultDto {
  apiKey: McpApiKeyDto;
  plaintextKey: string;
}

export interface McpConsentScopeItemDto {
  name: string;
  description: string;
  isWriteScope: boolean;
  userCanGrant: boolean;
  ineligibleReason?: string | null;
}

export interface McpOAuthConsentRequestDto {
  requestId: string;
  clientId: string;
  clientName: string;
  redirectUri: string;
  redirectOrigin: string;
  expiresAtUtc: string;
  allowWriteProposalsEnabled: boolean;
  includeWriteProposalsRequested: boolean;
  scopes: McpConsentScopeItemDto[];
}

export interface ApproveMcpOAuthConsentDto {
  approvedScopes: string[];
}

export interface McpOAuthConsentDecisionResultDto {
  redirectUrl: string;
  approved: boolean;
}

export interface McpProposalAlertDto {
  code: string;
  detail?: string | null;
}

export interface McpProposalChangeItemDto {
  entity: string;
  field: string;
  oldValue?: string | null;
  newValue?: string | null;
  operation: string;
  note?: string | null;
  alerts?: McpProposalAlertDto[];
}

export interface McpProviderHandoffSensitiveFieldDto {
  key: string;
  label: string;
  description?: string | null;
  isRequired: boolean;
  /** False for a setting that is no secret, which a store needs for a set of its own and the assistant did not send. */
  isSensitive: boolean;
  fieldType: string;
}

export interface McpProposalPreviewDto {
  formatVersion?: number;
  changes: McpProposalChangeItemDto[];
  warnings: string[];
  skipped: string[];
  affectedCount: number;
  metadata?: Record<string, unknown> | null;
}

export interface McpProposalListItemDto {
  id: string;
  actionKind: string;
  mode: string;
  status: string;
  statusLabel: string;
  statusCssClass: string;
  title: string;
  summary: string;
  affectedCount: number;
  requiresTypedConfirm: boolean;
  confirmationPhrase?: string | null;
  reviewPath: string;
  credentialKind: string;
  createdByUserName?: string | null;
  confirmedByUserName?: string | null;
  expiresAtUtc: string;
  isExpired: boolean;
  dateCreatedUtc: string;
  executedAtUtc?: string | null;
  requiredPermissions?: string[];
}

export interface McpProposalDetailDto extends McpProposalListItemDto {
  storeId?: string | null;
  storeKey?: string | null;
  storeDisplayName?: string | null;
  preview?: McpProposalPreviewDto | null;
  requiresRestaging?: boolean;
  targetIds: string[];
  requiredPermissions: string[];
  resultJson?: string | null;
  errorCode?: string | null;
  confirmedAtUtc?: string | null;
  dateUpdatedUtc: string;
}

export interface McpProposalPageDto {
  items: McpProposalListItemDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

export interface McpProposalQueryParams {
  status?: string;
  actionKind?: string;
  page?: number;
  pageSize?: number;
}

export interface ExecuteMcpProposalDto {
  typedConfirmation?: string | null;
}

export interface CompleteProviderHandoffDto {
  secretFields: Record<string, string>;
  typedConfirmation?: string | null;
  enableAfterSave?: boolean | null;
  isTestMode?: boolean | null;
}

export interface McpProposalMutationResult {
  data?: McpProposalDetailDto;
  error?: Error;
  errorCode?: string;
  statusCode?: number;
  proposal?: McpProposalDetailDto;
}
