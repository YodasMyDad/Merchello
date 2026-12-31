// Email configuration list item DTO
export interface EmailConfigurationDto {
  id: string;
  name: string;
  topic: string;
  topicDisplayName: string | null;
  topicCategory: string | null;
  enabled: boolean;
  templatePath: string;
  toExpression: string;
  subjectExpression: string;
  description: string | null;
  dateCreated: string;
  dateModified: string;
  totalSent: number;
  totalFailed: number;
  lastSentUtc: string | null;
  attachmentAliases: string[];
  useCustomCopy?: boolean;
}

// Email configuration detail DTO (includes CC/BCC/From/ReplyTo + custom no-code copy)
export interface EmailConfigurationDetailDto extends EmailConfigurationDto {
  ccExpression: string | null;
  bccExpression: string | null;
  fromExpression: string | null;
  replyToExpression: string | null;
  useCustomCopy: boolean;
  headingExpression: string | null;
  bodyContent: string | null;
  ctaLabelExpression: string | null;
  ctaUrlExpression: string | null;
  footerCopyExpression: string | null;
  includeOrderSummary: boolean;
}

// Create email configuration DTO
export interface CreateEmailConfigurationDto {
  name: string;
  topic: string;
  templatePath: string;
  toExpression: string;
  subjectExpression: string;
  enabled?: boolean;
  ccExpression?: string | null;
  bccExpression?: string | null;
  fromExpression?: string | null;
  replyToExpression?: string | null;
  description?: string | null;
  attachmentAliases?: string[];
  useCustomCopy?: boolean;
  headingExpression?: string | null;
  bodyContent?: string | null;
  ctaLabelExpression?: string | null;
  ctaUrlExpression?: string | null;
  footerCopyExpression?: string | null;
  includeOrderSummary?: boolean;
}

// Update email configuration DTO
export interface UpdateEmailConfigurationDto {
  name: string;
  topic: string;
  templatePath: string;
  toExpression: string;
  subjectExpression: string;
  enabled: boolean;
  ccExpression?: string | null;
  bccExpression?: string | null;
  fromExpression?: string | null;
  replyToExpression?: string | null;
  description?: string | null;
  attachmentAliases?: string[];
  useCustomCopy?: boolean;
  headingExpression?: string | null;
  bodyContent?: string | null;
  ctaLabelExpression?: string | null;
  ctaUrlExpression?: string | null;
  footerCopyExpression?: string | null;
  includeOrderSummary?: boolean;
}

// Preview unsaved email configuration draft DTO
export interface PreviewEmailDraftDto {
  topic: string;
  templatePath: string;
  toExpression?: string | null;
  subjectExpression?: string | null;
  ccExpression?: string | null;
  bccExpression?: string | null;
  fromExpression?: string | null;
  replyToExpression?: string | null;
  attachmentAliases?: string[];
  useCustomCopy?: boolean;
  headingExpression?: string | null;
  bodyContent?: string | null;
  ctaLabelExpression?: string | null;
  ctaUrlExpression?: string | null;
  footerCopyExpression?: string | null;
  includeOrderSummary?: boolean;
}

// Starter copy suggestion for a topic in the no-code email editor
export interface EmailStarterCopyDto {
  topic: string;
  headingExpression: string;
  bodyContent: string;
  ctaLabelExpression: string | null;
  ctaUrlExpression: string | null;
  footerCopyExpression: string | null;
  includeOrderSummary: boolean;
}

// Send test email DTO
export interface SendTestEmailDto {
  recipient: string;
}

// Paginated response for email configurations (mirrors C# PaginatedList<EmailConfigurationDto>)
export interface EmailConfigurationPageDto {
  items: EmailConfigurationDto[];
  pageIndex?: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage?: boolean;
  hasNextPage?: boolean;
}

// Query parameters for email configuration list
export interface EmailConfigurationListParams {
  topic?: string;
  category?: string;
  enabled?: boolean;
  searchTerm?: string;
  page?: number;
  pageSize?: number;
  sortBy?: string;
  sortDirection?: string;
}

// Token information DTO
export interface TokenInfoDto {
  path: string;
  displayName: string;
  description: string | null;
  dataType: string;
}

// Email topic DTO
export interface EmailTopicDto {
  topic: string;
  displayName: string;
  description: string | null;
  category: string;
  availableTokens: TokenInfoDto[];
}

// Email topic category DTO
export interface EmailTopicCategoryDto {
  category: string;
  topics: EmailTopicDto[];
}

// Email template DTO
export interface EmailTemplateDto {
  path: string;
  displayName: string;
  fullPath: string | null;
  lastModified: string;
  source: "BuiltIn" | "SiteOverride" | "SiteCustom" | string;
  isHostOverride: boolean;
  modelTypeName: string | null;
  compatibleTopics: string[];
}

// Email preview DTO
export interface EmailPreviewDto {
  to: string;
  cc: string | null;
  bcc: string | null;
  from: string;
  replyTo?: string | null;
  subject: string;
  body: string;
  success: boolean;
  errorMessage: string | null;
  warnings: string[];
}

// Email send test result DTO
export interface EmailSendTestResultDto {
  success: boolean;
  recipient: string | null;
  errorMessage: string | null;
  deliveryId: string | null;
}

// Email attachment DTO
export interface EmailAttachmentDto {
  alias: string;
  displayName: string;
  description: string | null;
  iconSvg: string | null;
  topic: string;
}

// Email delivery list item DTO
export interface EmailDeliveryDto {
  id: string;
  configurationId: string;
  configurationName: string | null;
  topic: string;
  entityId: string | null;
  entityType: string | null;
  status: number;
  statusDisplay: string;
  statusCssClass: string;
  emailRecipients: string | null;
  emailSubject: string | null;
  emailFrom: string | null;
  errorMessage: string | null;
  dateCreated: string;
  dateSent: string | null;
  dateCompleted: string | null;
  nextRetryUtc: string | null;
  durationMs: number;
  attemptNumber: number;
  attachmentCount: number;
  canRetry: boolean;
}

// Email delivery detail DTO
export interface EmailDeliveryDetailDto extends EmailDeliveryDto {
  emailBody: string | null;
  cc: string | null;
  bcc: string | null;
  replyTo: string | null;
  attachmentNames: string[];
  isBodyRedacted: boolean;
  /** Recipients, subject and body are hidden because this user may not view customers. */
  isCustomerDataHidden?: boolean;
}

// Paginated email deliveries DTO
export interface EmailDeliveryPageDto {
  items: EmailDeliveryDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
}

// Email delivery query params
export interface EmailDeliveryQueryParams {
  status?: number;
  page?: number;
  pageSize?: number;
}

// SMTP diagnostic status DTO
export interface EmailSmtpStatusDto {
  isConfigured: boolean;
  deliveryMethod: string | null;
  host: string | null;
  port: number | null;
  fromAddress: string | null;
  message: string;
}

// Starter email presets request DTO
export interface CreateStarterEmailsRequestDto {
  enableByDefault?: boolean;
  topics?: string[];
}

// Starter email presets result DTO
export interface CreateStarterEmailsResultDto {
  createdCount: number;
  skippedExistingCount: number;
  createdConfigurations: EmailConfigurationDto[];
  message: string;
}
