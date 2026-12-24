// Payment Provider types matching the API DTOs

// Import shared types for provider configuration fields
import type {
  SelectOptionDto,
  ConfigurationFieldType,
  ProviderFieldDto,
} from "@shared/types/provider-fields.types.js";
import type { ProviderSettingsScopeDto } from "@shared/types/provider-settings-scope.types.js";

// Re-export shared types for backward compatibility
export type { SelectOptionDto, ConfigurationFieldType };

/** Payment integration types */
export enum PaymentIntegrationType {
  /** Customer is redirected to external payment page (e.g., Stripe Checkout, PayPal) */
  Redirect = 0,
  /** Payment fields rendered as iframes (e.g., Braintree Hosted Fields, Stripe Elements) */
  HostedFields = 10,
  /** Provider's embedded UI component (e.g., Klarna widget, PayPal Buttons) */
  Widget = 20,
  /** Custom form fields rendered directly (e.g., Purchase Order, Manual Payment) */
  DirectForm = 30,
}

/** Payment provider with metadata and enabled status */
export interface PaymentProviderDto {
  alias: string;
  displayName: string;
  icon?: string;
  iconHtml?: string;
  description?: string;
  supportsRefunds: boolean;
  supportsPartialRefunds: boolean;
  /** Integration type determining how the payment UI is rendered */
  integrationType: PaymentIntegrationType;
  supportsAuthAndCapture: boolean;
  /** Whether this provider supports generating payment links */
  supportsPaymentLinks: boolean;
  /** Whether this provider supports saving payment methods (vaulting) */
  supportsVaultedPayments: boolean;
  webhookPath?: string;
  /** Whether this provider is enabled (has a setting with IsEnabled = true) */
  isEnabled: boolean;
  /** The setting ID if configured */
  settingId?: string;
  /** Optional setup instructions/documentation for developers (markdown format) */
  setupInstructions?: string;
}

/** Configuration field definition for dynamic UI - uses shared ProviderFieldDto */
export type PaymentProviderFieldDto = ProviderFieldDto;

/** Persisted provider configuration */
export interface PaymentProviderSettingDto extends ProviderSettingsScopeDto {
  id: string;
  providerAlias: string;
  displayName: string;
  isEnabled: boolean;
  /** Whether the provider is in test/sandbox mode */
  isTestMode: boolean;
  /** Whether vaulting is enabled for this provider */
  isVaultingEnabled: boolean;
  configuration?: Record<string, string>;
  sortOrder: number;
  dateCreated: string;
  dateUpdated: string;
  /** Provider metadata */
  provider?: PaymentProviderDto;
}

/** Request to create/enable a payment provider */
export interface CreatePaymentProviderDto {
  /** The provider alias to enable */
  providerAlias: string;
  /** Display name override (optional, defaults to provider's display name) */
  displayName?: string;
  /** Whether to enable immediately */
  isEnabled?: boolean;
  /** Whether the provider is in test/sandbox mode */
  isTestMode?: boolean;
  /** Whether vaulting is enabled for this provider */
  isVaultingEnabled?: boolean;
  /** Configuration values (key-value pairs) */
  configuration?: Record<string, string>;
}

/** Request to update a payment provider setting */
export interface UpdatePaymentProviderDto {
  /** Display name override */
  displayName?: string;
  /** Whether the provider is enabled */
  isEnabled?: boolean;
  /** Whether the provider is in test/sandbox mode */
  isTestMode?: boolean;
  /** Whether vaulting is enabled for this provider */
  isVaultingEnabled?: boolean;
  /** Configuration values (key-value pairs) */
  configuration?: Record<string, string>;
  /** In a store: true to use the global settings, false to use the values sent with this request */
  useGlobalConfiguration?: boolean;
}

// ============================================
// Test Provider Types
// ============================================

/** Request to test a payment provider configuration */
export interface TestPaymentProviderDto {
  /** Test amount (defaults to 100.00) */
  amount?: number;
  /** Currency code (uses store default if not specified) */
  currencyCode?: string;
}

/** Result from testing a payment provider */
export interface TestPaymentProviderResultDto {
  /** Provider alias */
  providerAlias: string;
  /** Provider display name */
  providerName: string;
  /** Whether the test was successful */
  isSuccessful: boolean;
  /** Integration type of the provider */
  integrationType: PaymentIntegrationType;
  /** Redirect URL for Redirect integration type */
  redirectUrl?: string;
  /** Client token for HostedFields/Widget integration types */
  clientToken?: string;
  /** Client secret for HostedFields/Widget integration types */
  clientSecret?: string;
  /** JavaScript SDK URL for HostedFields/Widget integration types */
  javaScriptSdkUrl?: string;
  /** URL to the payment adapter JavaScript file */
  adapterUrl?: string;
  /** Configuration object to pass to the JavaScript SDK */
  sdkConfiguration?: Record<string, unknown>;
  /** The method alias within the provider */
  methodAlias?: string;
  /** Form fields for DirectForm integration type */
  formFields?: TestCheckoutFormFieldDto[];
  /** Session ID from the provider */
  sessionId?: string;
  /** Test invoice ID generated for this test session */
  testInvoiceId?: string;
  /** Error message if the test failed */
  errorMessage?: string;
  /** Error code from the provider */
  errorCode?: string;
}

/** Checkout form field for DirectForm providers */
export interface TestCheckoutFormFieldDto {
  /** Field key */
  key: string;
  /** Field label */
  label: string;
  /** Field description */
  description?: string;
  /** Field type */
  fieldType: string;
  /** Whether the field is required */
  isRequired: boolean;
}

/** Checkout form field with full configuration for DirectForm providers */
export interface CheckoutFormFieldDto {
  /** Field key */
  key: string;
  /** Field label */
  label: string;
  /** Field description */
  description?: string;
  /** Field type (text, select, textarea, date, email, phone) */
  fieldType: string;
  /** Whether the field is required */
  isRequired: boolean;
  /** Default value */
  defaultValue?: string;
  /** Placeholder text */
  placeholder?: string;
  /** Validation pattern (regex) */
  validationPattern?: string;
  /** Validation error message */
  validationMessage?: string;
  /** Options for select fields */
  options?: SelectOptionDto[];
}

// ============================================
// Checkout Preview Types
// ============================================

/**
 * Well-known payment method type constants for deduplication.
 * When multiple providers offer the same method type, only one is shown at checkout.
 * Third-party providers can use any string value - only matching types are deduplicated.
 */
export const PaymentMethodTypes = {
  Cards: "cards",
  ApplePay: "apple-pay",
  GooglePay: "google-pay",
  AmazonPay: "amazon-pay",
  PayPal: "paypal",
  Link: "link",
  BuyNowPayLater: "bnpl",
  BankTransfer: "bank-transfer",
  Venmo: "venmo",
  Manual: "manual",
} as const;

/** Type for well-known payment method types */
export type PaymentMethodType = (typeof PaymentMethodTypes)[keyof typeof PaymentMethodTypes] | string | null;

/** Preview of payment methods as they will appear at checkout */
export interface CheckoutPaymentPreviewDto {
  /** Express checkout methods that will appear (Apple Pay, Google Pay, etc.) */
  expressMethods: CheckoutMethodPreviewDto[];
  /** Standard payment methods that will appear as form-based options (Cards via HostedFields/DirectForm). Deduplicated by MethodType. */
  standardMethods: CheckoutMethodPreviewDto[];
  /** Redirect payment methods that will appear in the "Or pay with" section. NOT deduplicated. */
  redirectMethods: CheckoutMethodPreviewDto[];
  /** Methods that are enabled but hidden because another provider's method of the same type has a lower sort order */
  hiddenMethods: CheckoutMethodPreviewDto[];
}

/** A payment method in the checkout preview with provider context and deduplication status */
export interface CheckoutMethodPreviewDto {
  /** The provider alias (e.g., "stripe", "braintree") */
  providerAlias: string;
  /** The provider's display name for the UI */
  providerDisplayName: string;
  /** The provider setting ID for linking to configuration */
  providerSettingId: string;
  /** The method alias within the provider (e.g., "cards", "applepay") */
  methodAlias: string;
  /** Display name shown to customers */
  displayName: string;
  /** Icon identifier or URL */
  icon?: string;
  /** Icon HTML/SVG markup for the payment method */
  iconHtml?: string;
  /** The type/category of this payment method (e.g., Cards, ApplePay) */
  methodType?: PaymentMethodType;
  /** Sort order for display in checkout */
  sortOrder: number;
  /** True if this method will be shown at checkout (wins for its MethodType) */
  isActive: boolean;
  /** If hidden, the display name of the provider that outranks this method */
  outrankedBy?: string;
  /** Regions where this method is available (null = global) */
  supportedRegions?: PaymentMethodRegionDto[];
}

// ============================================
// Payment Method Settings Types
// ============================================

/** Region/country where a payment method is available */
export interface PaymentMethodRegionDto {
  /** ISO 3166-1 alpha-2 country code (e.g., "NL", "BE") or region code (e.g., "EU", "US") */
  code: string;
  /** Human-readable name of the region (e.g., "Netherlands", "Belgium") */
  name: string;
}

/** Checkout style customization for payment method display */
export interface PaymentMethodCheckoutStyleDto {
  /** Background color (e.g., "#f8f9fa" or "rgba(0,112,186,0.05)") */
  backgroundColor?: string | null;
  /** Border color (e.g., "#dee2e6") */
  borderColor?: string | null;
  /** Text/label color (e.g., "#333333") */
  textColor?: string | null;
  /** Background color when selected */
  selectedBackgroundColor?: string | null;
  /** Border color when selected */
  selectedBorderColor?: string | null;
  /** Text color when selected */
  selectedTextColor?: string | null;
}

/** Payment method fee type enum */
export enum PaymentFeeType {
  None = 0,
  FixedAmount = 1,
  Percentage = 2,
}

/** Settings for a payment method within a provider */
export interface PaymentMethodSettingDto {
  /** Method alias (e.g., "cards", "applepay") */
  methodAlias: string;
  /** Current display name (overridden or default) */
  displayName: string;
  /** Original display name from provider */
  defaultDisplayName?: string;
  /** Custom display name override (null = use default) */
  displayNameOverride?: string | null;
  /** Icon identifier */
  icon?: string;
  /** Icon HTML/SVG */
  iconHtml?: string;
  /** Custom icon media key (Umbraco media GUID) */
  iconMediaKey?: string | null;
  /** Resolved URL for the custom icon media */
  iconMediaUrl?: string | null;
  /** Custom checkout style override */
  checkoutStyleOverride?: PaymentMethodCheckoutStyleDto | null;
  /** Method description */
  description?: string;
  /** Whether the method is enabled */
  isEnabled: boolean;
  /** Sort order for display */
  sortOrder: number;
  /** Whether this is an express checkout method */
  isExpressCheckout: boolean;
  /** Method type for deduplication */
  methodType?: PaymentMethodType;
  /** Regions where this method is available (null = global) */
  supportedRegions?: PaymentMethodRegionDto[];
  /** Payment processing fee type */
  feeType?: PaymentFeeType;
  /** Fee amount (fixed store-currency amount or percentage) */
  feeAmount?: number | null;
  /** Optional tax group applied to the payment fee */
  feeTaxGroupId?: string | null;
  /** Optional accounting/ERP SKU for the payment fee line item */
  feeSku?: string | null;
}

/** Request to update a payment method setting */
export interface UpdatePaymentMethodSettingDto {
  /** Whether the method is enabled */
  isEnabled?: boolean;
  /** Custom display name override. Set to empty string to clear and use provider default. */
  displayNameOverride?: string | null;
  /** Umbraco media key for custom checkout icon */
  iconMediaKey?: string | null;
  /** Whether to clear the icon (set IconMediaKey to null) */
  clearIcon?: boolean;
  /** Checkout style override */
  checkoutStyleOverride?: PaymentMethodCheckoutStyleDto | null;
  /** Whether to clear the checkout style (reset to provider defaults) */
  clearCheckoutStyle?: boolean;
  /** Payment processing fee type */
  feeType?: PaymentFeeType;
  /** Fee amount (fixed store-currency amount or percentage) */
  feeAmount?: number | null;
  /** Optional tax group applied to the payment fee */
  feeTaxGroupId?: string | null;
  /** Optional accounting/ERP SKU for the payment fee line item */
  feeSku?: string | null;
}

// ============================================
// Interactive Testing Types
// ============================================

/** Request to process a test payment */
export interface ProcessTestPaymentDto {
  /** The payment method alias */
  methodAlias?: string;
  /** Session ID from the payment session */
  sessionId?: string;
  /** Payment method token from the SDK */
  paymentMethodToken?: string;
  /** Form data for DirectForm integration types */
  formData?: Record<string, string>;
  /** Amount to charge */
  amount?: number;
  /** Optional ISO 4217 currency code */
  currencyCode?: string;
  /** Test invoice ID from the test session */
  testInvoiceId?: string;
}

/** Result from processing a payment */
export interface PaymentResultDto {
  /** Whether the payment was successful */
  success: boolean;
  /** Transaction ID from the provider */
  transactionId?: string;
  /** Amount that was charged */
  amount?: number;
  /** Error message if failed */
  errorMessage?: string;
  /** Error code from the provider */
  errorCode?: string;
}

// ============================================
// Express Checkout Types
// ============================================

/** Express checkout client configuration */
export interface ExpressCheckoutClientConfigDto {
  /** The provider alias (e.g., "stripe", "paypal", "braintree") */
  providerAlias: string;
  /** The method alias (e.g., "applepay", "googlepay", "paypal") */
  methodAlias: string;
  /** URL to load the provider's JavaScript SDK */
  sdkUrl?: string;
  /** Provider-specific configuration passed to the SDK initialization */
  sdkConfig: Record<string, unknown>;
  /** Optional URL to a custom JavaScript file for this provider's express checkout */
  customAdapterUrl?: string;
  /** CSS class(es) to apply to the button container */
  buttonContainerClass?: string;
  /** Whether this express checkout method is available in the current context */
  isAvailable: boolean;
  /** Message to display if the method is not available */
  unavailableMessage?: string;
}

// ============================================
// Webhook Testing Types
// ============================================

/** Webhook event template for simulation */
export interface WebhookEventTemplateDto {
  /** The provider-specific event type string */
  eventType: string;
  /** Human-readable display name */
  displayName: string;
  /** Description of what this event represents */
  description?: string;
  /** Category for UI grouping */
  category: "payment" | "refund" | "dispute" | "other";
}

/** Request to simulate a webhook event */
export interface SimulateWebhookDto {
  /** The provider-specific event type to simulate */
  eventType: string;
  /** Optional transaction ID (will be auto-generated if not provided) */
  transactionId?: string;
  /** Optional invoice ID for the simulated event */
  invoiceId?: string;
  /** Amount for the simulated event */
  amount?: number;
  /** Optional custom payload JSON (for advanced testing) */
  customPayload?: string;
}

/** Result from webhook simulation */
export interface WebhookSimulationResultDto {
  /** Whether the simulation was successful */
  success: boolean;
  /** Whether validation was skipped (test mode) */
  validationSkipped: boolean;
  /** Whether the webhook signature validation passed */
  validationPassed: boolean;
  /** The Merchello event type that was detected */
  eventTypeDetected?: string;
  /** The provider-specific event type string */
  providerEventType?: string;
  /** List of actions that were performed */
  actionsPerformed: string[];
  /** The payload that was sent to the provider */
  payload?: string;
  /** Error message if the simulation failed */
  errorMessage?: string;
  /** Transaction ID from the webhook result */
  transactionId?: string;
  /** Invoice ID from the webhook result */
  invoiceId?: string;
  /** Amount from the webhook result */
  amount?: number;
}

// ============================================
// Payment Link Types
// ============================================

/** Request to create a payment link for an invoice */
export interface CreatePaymentLinkDto {
  /** The invoice ID to create a payment link for */
  invoiceId: string;
  /** The payment provider alias to use (e.g., "stripe", "paypal") */
  providerAlias: string;
}

/** Payment link information */
export interface PaymentLinkInfoDto {
  /** The shareable payment URL */
  paymentUrl?: string;
  /** Provider alias that created this link */
  providerAlias?: string;
  /** Display name of the provider */
  providerDisplayName?: string;
  /** When the link was created (ISO 8601) */
  createdAt?: string;
  /** Username of the staff member who created the link */
  createdBy?: string;
  /** Amount locked into the payment link (in invoice currency) */
  amount?: number | null;
  /** Currency code locked into the payment link */
  currencyCode?: string | null;
  /** Whether the invoice has been paid */
  isPaid: boolean;
  /** Whether the invoice is cancelled */
  isCancelled?: boolean;
  /** Whether the invoice has been fully refunded */
  isRefunded?: boolean;
  /** Only money that staff could not match was refunded, so the customer can still pay */
  canBePaidAgain?: boolean;
  /** Whether the invoice has a lost chargeback */
  isChargedBack?: boolean;
  /** Whether current invoice balance differs from the amount locked into this link */
  isAmountStale?: boolean;
  /** Whether there is an active (unpaid, non-cancelled) payment link */
  hasActiveLink: boolean;
  /** Why no link can be made now */
  paymentHold?: PaymentLinkHoldDto | null;
  /** The links that could not be closed at the gateway. The customer can still pay with them. */
  stillLiveLinks?: LivePaymentLinkDto[];
}

/** Why an order must not be charged by a payment link */
export enum PaymentLinkHoldReason {
  /** A payment was started only just now */
  InProgress = 0,
  /** A payment has had no clear result for a while */
  Unconfirmed = 10,
  /** The gateway took money that does not fit the order */
  NeedsCheck = 20,
  /** A cancelled order of the same basket was paid */
  PaidElsewhere = 30,
}

/** A payment that may still come through, or already has */
export interface PaymentLinkHoldDto {
  /** Identifies the payments behind this hold */
  holdId: string;
  /** What is wrong */
  reason: PaymentLinkHoldReason;
  /** The payment provider of the payment */
  providerAlias?: string | null;
  /** The invoice number the payment belongs to */
  invoiceNumber?: string | null;
  /** The explanation in English */
  message: string;
  /** Whether staff may allow another payment */
  canAllowAnotherPayment: boolean;
}

/** A payment link that could not be closed at the gateway */
export interface LivePaymentLinkDto {
  /** The gateway's ID of the link */
  linkId: string;
  /** The name of the payment provider */
  providerName?: string | null;
  /** When closing it last failed (ISO 8601) */
  closeFailedUtc?: string | null;
}

/** Payment provider that supports payment links */
export interface PaymentLinkProviderDto {
  /** Provider alias */
  alias: string;
  /** Display name */
  displayName: string;
  /** Optional icon HTML/SVG */
  iconHtml?: string;
}
