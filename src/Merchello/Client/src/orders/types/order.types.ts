// Order and Payment types matching the API DTOs
import type { AddressDto } from "@shared/types/index.js";
export type { AddressDto };

// ============================================
// Payment Types
// ============================================

/** Payment type enum */
export enum PaymentType {
  Payment = 0,
  Refund = 10,
  PartialRefund = 20,
  Chargeback = 30,
}

/** Capture lifecycle status enum */
export enum PaymentCaptureStatus {
  Captured = 0,
  Authorized = 10,
  Voided = 20,
}

/** Invoice payment status enum */
export enum InvoicePaymentStatus {
  Unpaid = 0,
  AwaitingPayment = 10,
  Authorized = 15,
  PartiallyPaid = 20,
  Paid = 30,
  PartiallyRefunded = 40,
  Refunded = 50,
  ChargedBack = 60,
}

/** Payment record DTO */
export interface PaymentDto {
  id: string;
  invoiceId: string;
  amount: number;
  currencyCode: string;
  currencySymbol: string;
  amountInStoreCurrency?: number | null;
  settlementCurrencyCode?: string | null;
  settlementExchangeRate?: number | null;
  settlementAmount?: number | null;
  settlementExchangeRateSource?: string | null;
  paymentMethod?: string;
  paymentProviderAlias?: string;
  paymentType: PaymentType;
  transactionId?: string;
  description?: string;
  isPaymentSuccessful: boolean;
  refundReason?: string;
  parentPaymentId?: string;
  dateCreated: string;
  /** Fraud/risk score (0-100 scale). Higher = higher risk. */
  riskScore?: number | null;
  /** Source of the risk score (e.g., "stripe-radar", "signifyd") */
  riskScoreSource?: string | null;
  /** Risk level classification: "high", "medium", "low", "minimal", or null. Calculated by backend. */
  riskLevel?: string | null;
  /** Child refund payments (if any) */
  refunds?: PaymentDto[];
  /** Calculated refundable amount (original amount minus existing refunds and lost chargebacks) */
  refundableAmount: number;
  /** Staff have to answer a refund in the refund window, also when nothing is left to refund */
  hasUnconfirmedRefund?: boolean;
  /** Total amount already refunded on this payment (excludes lost chargebacks) */
  refundedAmount?: number;
  /** Total amount reversed via lost chargebacks on this payment (excludes merchant refunds) */
  chargedBackAmount?: number;
  /** Whether the payment can be refunded via the original provider */
  canRefundViaProvider: boolean;
  /** Reason why provider refund is not available (when canRefundViaProvider is false) */
  cannotRefundViaProviderReason?: string | null;
  /** Whether the provider supports partial refunds (when canRefundViaProvider is true) */
  supportsPartialRefunds: boolean;
  /** Capture lifecycle status */
  captureStatus?: PaymentCaptureStatus;
  /** Human-readable capture status label calculated by backend */
  captureStatusLabel?: string;
  /** Original authorized amount before capture */
  authorizedAmount?: number | null;
  /** UTC timestamp when captured */
  dateCapturedUtc?: string | null;
  /** Whether this authorized payment can be captured via its payment provider */
  canCaptureViaProvider?: boolean;
  /** Reason why provider capture is unavailable */
  cannotCaptureViaProviderReason?: string | null;
  /** Whether this authorized payment can be voided/released */
  canVoidAuthorization?: boolean;
  /** Whether this payment currently has an active dispute/chargeback */
  isDisputed?: boolean;
  /** Dispute status reported by the provider (e.g., "open", "won", "lost") */
  disputeStatus?: string | null;
  /** Dispute reason reported by the provider */
  disputeReason?: string | null;
  /** UTC timestamp when the dispute was opened or last updated */
  dateDisputedUtc?: string | null;
}

/** Invoice payment status response */
export interface PaymentStatusDto {
  invoiceId: string;
  currencyCode: string;
  currencySymbol: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  status: InvoicePaymentStatus;
  statusDisplay: string;
  /** CSS class for payment status badge styling */
  statusCssClass: string;
  invoiceTotal: number;
  invoiceTotalInStoreCurrency?: number | null;
  totalPaid: number;
  totalPaidInStoreCurrency?: number | null;
  totalAuthorized?: number;
  totalAuthorizedInStoreCurrency?: number | null;
  hasActiveDispute?: boolean;
  totalRefunded: number;
  totalRefundedInStoreCurrency?: number | null;
  totalChargedBack?: number;
  totalChargedBackInStoreCurrency?: number | null;
  netPayment: number;
  netPaymentInStoreCurrency?: number | null;
  balanceDue: number;
  balanceDueInStoreCurrency?: number | null;
  /** Amount overpaid beyond the invoice total (always >= 0). When > 0, indicates refund needed. */
  creditDue: number;
  /** Amount overpaid in store currency. */
  creditDueInStoreCurrency?: number | null;
  /** Maximum fraud/risk score across all payments (0-100 scale). */
  maxRiskScore?: number | null;
  /** Source of the maximum risk score. */
  maxRiskScoreSource?: string | null;
  /** Risk level classification: "high", "medium", "low", "minimal", or null. Calculated by backend. */
  riskLevel?: string | null;
  /**
   * Balance status classification: "Balanced", "Underpaid", "Overpaid".
   * Calculated by backend to avoid frontend logic duplication from comparing balanceDue values.
   */
  balanceStatus: string;
  /**
   * CSS class for balance status styling (e.g., "balanced", "underpaid", "overpaid").
   * Calculated by backend to avoid frontend logic duplication.
   */
  balanceStatusCssClass: string;
  /**
   * Display label for balance due row (e.g., "Balance Due", "Credit Due").
   * Calculated by backend to avoid frontend logic duplication.
   */
  balanceStatusLabel: string;
  /** Whether the invoice is cancelled */
  isCancelled?: boolean;
  /** Whether staff can record a payment for the order now, and it still owes money */
  canRecordPayment: boolean;
}

/** Request to record a manual/offline payment */
export interface RecordManualPaymentDto {
  /** Payment amount */
  amount: number;
  /** Payment method description (e.g., "Cash", "Check", "Bank Transfer") */
  paymentMethod: string;
  /** Optional payment reference (e.g., check number, wire reference) */
  reference?: string | null;
  /** Optional date payment was received (ISO date YYYY-MM-DD) */
  dateReceived?: string | null;
  /** Optional description/notes */
  description?: string;
  /** Optional idempotency key to prevent duplicate manual payments */
  idempotencyKey?: string | null;
}

/** Request to process a refund */
export interface ProcessRefundDto {
  /** Amount to refund. If null, refunds the full refundable amount. */
  amount?: number;
  /** Reason for the refund (required) */
  reason: string;
  /** If true, records a manual refund without calling the provider. */
  isManualRefund?: boolean;
  /** Optional idempotency key to prevent duplicate refunds */
  idempotencyKey?: string | null;
}

/** Request to capture an authorized payment */
export interface CapturePaymentDto {
  /** Optional amount to capture (null captures full authorized amount) */
  amount?: number | null;
  /** When true, marks the payment captured locally without calling the provider */
  isManualCapture?: boolean;
  /** Optional idempotency key */
  idempotencyKey?: string | null;
}

/** Request to void an authorized payment */
export interface VoidPaymentDto {
  /** Optional reason for voiding */
  reason?: string | null;
  /** When true, marks the authorization voided locally without calling the provider */
  isManualVoid?: boolean;
}

/** Request to manually resolve an open payment dispute or mark a lost chargeback as won on appeal */
export interface ResolvePaymentDisputeDto {
  /** Resolution outcome: "won" or "lost" */
  outcome: "won" | "lost";
  /** Optional chargeback amount in invoice currency when resolving as "lost" */
  amount?: number | null;
  /** Optional internal staff note/reason */
  reason?: string | null;
}

/** Request to preview a refund calculation */
export interface PreviewRefundRequestDto {
  /** Specific amount to preview refund for. If null, previews full refund. */
  amount?: number;
  /** Percentage of refundable amount (0-100). Takes precedence over amount if provided. */
  percentage?: number;
}

/** A refund that was sent to a payment gateway and got no clear answer */
export interface UnconfirmedRefundDto {
  id: string;
  /** The payment that may have been refunded */
  paymentId: string;
  providerAlias?: string | null;
  amount: number;
  formattedAmount?: string | null;
  /** When it was first sent */
  sentUtc: string;
  /** The gateway is being asked at this moment, so there is nothing to decide yet */
  isBeingSent: boolean;
  /** The gateway still recognises the same request, so it can be sent again without paying twice */
  canSendAgain: boolean;
  /** A return sent it, so the answer is recorded on the return */
  isReturnRefund: boolean;
  /** The current user started it and has a refund limit, so someone else has to state that it was not made */
  notRefundedNeedsColleague?: boolean;
}

/** Result of a refund preview calculation */
export interface RefundPreviewDto {
  /** The payment ID being previewed */
  paymentId: string;
  /** The total refundable amount for this payment */
  refundableAmount: number;
  /** The calculated refund amount based on request (amount or percentage) */
  requestedAmount: number;
  /** The currency code for the refund amounts */
  currencyCode: string;
  /** Whether the payment provider supports partial refunds */
  supportsPartialRefund: boolean;
  /** Whether the payment provider supports refunds at all */
  supportsRefund: boolean;
  /** The payment provider alias handling this payment */
  providerAlias?: string | null;
  /** Formatted refundable amount for display */
  formattedRefundableAmount?: string | null;
  /** Formatted requested amount for display */
  formattedRequestedAmount?: string | null;
  /** Requested refund amount converted to canonical store currency */
  requestedAmountInStoreCurrency?: number | null;
  /** Canonical store currency code */
  storeCurrencyCode?: string | null;
  /** Canonical store currency symbol */
  storeCurrencySymbol?: string | null;
  /** Current user's effective maximum refund amount in store currency (null when unlimited) */
  userMaxRefundAmount?: number | null;
  /** Whether the user's refund cap is enforced cumulatively per invoice */
  enforceRefundCapPerInvoice?: boolean;
  /** Existing refunded total on the invoice in store currency */
  existingRefundedInStoreCurrency?: number | null;
  /** True when the requested refund exceeds the current user's effective cap */
  isRefundLimitExceeded?: boolean;
  /** Human-readable reason when the refund cap is exceeded */
  refundLimitExceededReason?: string | null;
  /** Refunds of this order without a clear answer from the gateway: they count as refunded until staff answer */
  unconfirmedRefunds?: UnconfirmedRefundDto[];
  /** A return of this order whose refund may have been made, in words for staff */
  unconfirmedReturn?: string | null;
}

/** Custom event detail for payment-recorded event */
export interface PaymentRecordedDetail {
  invoiceId: string;
}

/** Custom event detail for refund-processed event */
export interface RefundProcessedDetail {
  invoiceId: string;
}

// ============================================
// Order Types
// ============================================

export interface OrderListItemDto {
  id: string;
  invoiceNumber: string;
  dateCreated: string;
  customerName: string;
  channel: string;
  /** Owning store ID (populated in multi-store mode) */
  storeId?: string | null;
  /** Owning store key (e.g., "default", "uk") */
  storeKey?: string | null;
  /** Owning store display name (e.g., "UK Flagship") */
  storeName?: string | null;
  /** Source type identifier (e.g., "web", "ucp", "api", "pos") */
  sourceType?: string | null;
  /** Source name/label for display (e.g., agent name, API key name) */
  sourceName?: string | null;
  currencyCode: string;
  currencySymbol: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  total: number;
  totalInStoreCurrency?: number | null;
  isMultiCurrency: boolean;
  paymentStatus: InvoicePaymentStatus;
  paymentStatusDisplay: string;
  paymentStatusCssClass: string;
  fulfillmentStatus: string;
  fulfillmentStatusCssClass: string;
  isCancelled: boolean;
  itemCount: number;
  deliveryStatus: string;
  /** Due date for payment (null = due immediately) */
  dueDate?: string | null;
  /** Whether this invoice is overdue (calculated from DueDate) */
  isOverdue?: boolean;
  /** Days until due (negative if overdue) */
  daysUntilDue?: number | null;
  /** Outstanding balance due on this invoice */
  balanceDue?: number;
  /** Outstanding balance due in store currency */
  balanceDueInStoreCurrency?: number | null;
  /** Maximum fraud/risk score across all payments (0-100 scale). */
  maxRiskScore?: number | null;
  /** Source of the maximum risk score. */
  maxRiskScoreSource?: string | null;
  /** Risk level: "high", "medium", "low", "minimal", or null. Backend-calculated. */
  riskLevel?: string | null;
  /** Whether the customer has exceeded their credit limit */
  creditLimitExceeded?: boolean;
  /** Optional merchant-defined custom order sub-status ID */
  customOrderStatusId?: string | null;
  /** Optional merchant-defined custom order sub-status alias */
  customOrderStatusAlias?: string | null;
  /** Optional merchant-defined custom order sub-status name */
  customOrderStatusName?: string | null;
  /** Optional merchant-defined custom order sub-status color hex */
  customOrderStatusColorHex?: string | null;
  /** Merchant tags assigned to this order/invoice */
  tags?: string[];
  /** Whether this order/invoice has been archived */
  isArchived?: boolean;
  /** UTC timestamp when this order/invoice was archived */
  archivedAtUtc?: string | null;
  /** Whether the customer marked this order as a gift */
  isGift?: boolean;
  /** Whether the customer attached an order note or delivery instructions */
  hasCustomerNote?: boolean;
}

/** Invoice source tracking for analytics and auditing */
export interface InvoiceSourceDto {
  /** Source type identifier (e.g., "web", "ucp", "api", "pos") */
  type: string;
  /** Human-readable display name for the source */
  displayName?: string | null;
  /** Unique identifier for the source instance (e.g., agent ID, API key ID) */
  sourceId?: string | null;
  /** Name/label for the source instance */
  sourceName?: string | null;
  /** Protocol version if applicable (e.g., UCP version) */
  protocolVersion?: string | null;
  /** Session/transaction ID from the source system */
  sessionId?: string | null;
}

export interface OrderDetailDto {
  id: string;
  customerId: string;
  invoiceNumber: string;
  dateCreated: string;
  channel: string;
  purchaseOrder: string | null;
  /** Source tracking information for analytics and auditing */
  source?: InvoiceSourceDto | null;
  currencyCode: string;
  currencySymbol: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  pricingExchangeRate?: number | null;
  pricingExchangeRateSource?: string | null;
  pricingExchangeRateTimestampUtc?: string | null;
  subTotal: number;
  /** Total discount amount (always positive) */
  discountTotal: number;
  /** Individual discount line items for display */
  discounts: DiscountLineItemDto[];
  shippingCost: number;
  paymentFee?: number | null;
  tax: number;
  /** Whether the tax is already part of the prices, so it does not come on top of the subtotal */
  pricesIncludeTax?: boolean;
  /** Added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off. */
  adjustmentsAfterTax?: number;
  total: number;
  subTotalInStoreCurrency?: number | null;
  discountTotalInStoreCurrency?: number | null;
  shippingCostInStoreCurrency?: number | null;
  paymentFeeInStoreCurrency?: number | null;
  taxInStoreCurrency?: number | null;
  adjustmentsAfterTaxInStoreCurrency?: number | null;
  totalInStoreCurrency?: number | null;
  amountPaid: number;
  totalRefunded?: number;
  totalChargedBack?: number;
  totalChargedBackInStoreCurrency?: number | null;
  hasActiveDispute?: boolean;
  balanceDue: number;
  amountPaidInStoreCurrency?: number | null;
  balanceDueInStoreCurrency?: number | null;
  /** Amount overpaid beyond invoice total (always >= 0). When > 0, refund recommended. */
  creditDue: number;
  /** Amount overpaid in store currency. */
  creditDueInStoreCurrency?: number | null;
  /**
   * Balance status classification: "Balanced", "Underpaid", "Overpaid".
   * Calculated by backend to avoid frontend logic duplication from comparing balanceDue values.
   */
  balanceStatus: string;
  /**
   * CSS class for balance status styling (e.g., "balanced", "underpaid", "overpaid").
   * Calculated by backend to avoid frontend logic duplication.
   */
  balanceStatusCssClass: string;
  /**
   * Display label for balance due row (e.g., "Balance Due", "Credit Due").
   * Calculated by backend to avoid frontend logic duplication.
   */
  balanceStatusLabel: string;
  /** Whether staff can record a payment for the order now, and it still owes money */
  canRecordPayment: boolean;
  paymentStatus: InvoicePaymentStatus;
  paymentStatusDisplay: string;
  paymentStatusCssClass: string;
  /** Maximum fraud/risk score across all payments (0-100 scale). */
  maxRiskScore?: number | null;
  /** Source of the maximum risk score. */
  maxRiskScoreSource?: string | null;
  /** Risk level: "high", "medium", "low", "minimal", or null. Backend-calculated. */
  riskLevel?: string | null;
  /** Gateway references of payments that were taken while the gateway was in test mode. */
  testModePaymentReferences?: string[];
  fulfillmentStatus: string;
  /**
   * CSS class for fulfillment status styling (e.g., "unfulfilled", "partial", "fulfilled").
   * Calculated by backend to avoid frontend logic duplication.
   */
  fulfillmentStatusCssClass: string;
  isCancelled: boolean;
  dateCancelled?: string | null;
  cancelledBy?: string | null;
  cancellationReason?: string | null;
  dueDate?: string | null;
  isOverdue?: boolean;
  daysUntilDue?: number | null;
  hasAccountTerms?: boolean;
  billingAddress: AddressDto | null;
  shippingAddress: AddressDto | null;
  orders: FulfillmentOrderDto[];
  notes: InvoiceNoteDto[];
  /**
   * Total number of items in the order (sum of line item quantities).
   * Calculated by backend to avoid frontend logic duplication.
   */
  itemCount: number;
  customerOrderCount: number;
  /**
   * Whether the invoice can be fulfilled (has unfulfilled items and is not cancelled).
   * Calculated by backend to avoid frontend logic duplication.
   */
  canFulfill: boolean;
  /** Whether the customer has exceeded their credit limit */
  creditLimitExceeded?: boolean;
  /** General-purpose extended data properties bound to Backoffice order property extensions */
  extendedData?: Record<string, unknown>;
  /** Server-only protected extended data keys rendered read-only in Backoffice */
  protectedExtendedData?: Record<string, string>;
  /** Merchant tags assigned to this order/invoice */
  tags?: string[];
  /** Whether this order/invoice has been archived */
  isArchived?: boolean;
  /** UTC timestamp when this order/invoice was archived */
  archivedAtUtc?: string | null;
  /** Optional customer order note captured at checkout */
  customerNote?: string | null;
  /** Optional delivery instructions captured at checkout */
  deliveryInstructions?: string | null;
  /** Whether the customer marked this order as a gift */
  isGift?: boolean;
  /** Optional gift message captured at checkout */
  giftMessage?: string | null;
  /** Whether this invoice currently has editable unfulfilled orders/line items (backend source of truth) */
  canEdit?: boolean;
  /** Outbound email delivery log entries associated with this invoice */
  emailDeliveries?: OrderEmailDeliveryDto[];
  /** Marketing attribution UTM source */
  utmSource?: string | null;
  /** Marketing attribution UTM medium */
  utmMedium?: string | null;
  /** Marketing attribution UTM campaign */
  utmCampaign?: string | null;
  /** Marketing attribution UTM term */
  utmTerm?: string | null;
  /** Marketing attribution UTM content */
  utmContent?: string | null;
  /** Ad-platform click identifier (gclid, fbclid, ttclid, epik, etc.) */
  clickId?: string | null;
  /** External referring site URL */
  referringSite?: string | null;
  /** Storefront landing page path */
  landingPage?: string | null;
}

export interface FulfillmentOrderDto {
  id: string;
  warehouseId?: string;
  warehouseName?: string | null;
  status: OrderStatus;
  /** Human-readable status label (e.g., "Pending", "Shipped"). Calculated by backend. */
  statusLabel: string;
  /** CSS class for status badge styling. Calculated by backend. */
  statusCssClass: string;
  lineItems: LineItemDto[];
  shipments: ShipmentDto[];
  fulfillmentType?: ShipmentType;
  isLocalPickup?: boolean;
  pickupAddressSummary?: string | null;
  pickupInstructions?: string | null;
  expectedReadyTimeLabel?: string | null;
  deliveryMethod: string;
  shippingCost: number;
  /** Whether this individual order can still be manually fulfilled */
  canFulfill?: boolean;

  // Fulfilment Provider Information

  /** Provider key (e.g., "shipbob", "shipmonk"). Null if manual fulfilment. */
  fulfilmentProviderKey: string | null;
  /** Provider display name (e.g., "ShipBob", "ShipMonk"). Null if manual fulfilment. */
  fulfilmentProviderName: string | null;
  /** 3PL's order reference (e.g., "SB-12345"). Null if not yet submitted or manual fulfilment. */
  fulfilmentProviderReference: string | null;
  /** Latest status reported by the 3PL provider. */
  fulfilmentProviderStatus?: string | null;
  /** When the 3PL status was last updated (ISO 8601). */
  fulfilmentStatusUpdatedAt?: string | null;
  /** When the order was submitted to the fulfilment provider (ISO 8601). */
  fulfilmentSubmittedAt: string | null;
  /** Error message if fulfilment submission failed. */
  fulfilmentErrorMessage: string | null;
  /** Number of fulfilment submission retry attempts. */
  fulfilmentRetryCount: number;
  /** Supplier Direct trigger mode ("OnPaid" | "ExplicitRelease"), null for non-Supplier Direct orders. */
  supplierDirectSubmissionTrigger: string | null;
  /** Whether this order can be explicitly released to Supplier Direct right now. */
  canReleaseSupplierDirect: boolean;
  /** Whether a failed fulfilment submission can be retried. */
  canRetryFulfilment?: boolean;
  /** Whether the provider may already have the order: staff must confirm that it does not before it is sent again. */
  fulfilmentNeedsConfirmation?: boolean;
  /** Optional merchant-defined custom order sub-status ID */
  customOrderStatusId?: string | null;
  /** Optional merchant-defined custom order sub-status alias */
  customOrderStatusAlias?: string | null;
  /** Optional merchant-defined custom order sub-status name */
  customOrderStatusName?: string | null;
  /** Optional merchant-defined custom order sub-status color hex */
  customOrderStatusColorHex?: string | null;
  /** The hold the order is on. Null when it is not on hold. */
  hold?: OrderHoldDto | null;
  /** Whether staff can put the order on hold. Also true while a hold that ends by itself is on it. */
  canPlaceHold?: boolean;
}

/** What put an order on hold. */
export type OrderHoldSource =
  | "Unknown"
  | "Staff"
  | "Dispute"
  | "LatePayment"
  | "FulfilmentProvider"
  | "PostPurchase"
  | "System";

/** What makes releasing an order risky. */
export type OrderHoldWarning =
  | "OpenDispute"
  | "NotFullyPaid"
  | "Refunded"
  | "MissingStock"
  | "PendingPostPurchaseCharge"
  | "PostPurchaseItemMissing";

export interface OrderHoldDto {
  /** Identifies this hold. Send it back when releasing. */
  version: string;
  source: OrderHoldSource;
  placedByName?: string | null;
  placedAtUtc?: string | null;
  reason?: string | null;
  /** The status the order returns to when it is released. */
  releaseStatus: OrderStatus;
  releaseStatusLabel: string;
  /** Whether releasing the order sends it to its fulfilment provider at once. */
  submitsToFulfilmentProvider: boolean;
  warnings: OrderHoldWarning[];
}

export interface PlaceOrderHoldDto {
  reason: string;
}

export interface ReleaseOrderHoldDto {
  holdVersion: string;
  acknowledgedWarnings: OrderHoldWarning[];
  reason: string;
}

export interface OrderHoldResultDto {
  orderId: string;
  status: OrderStatus;
  statusLabel: string;
}

export interface CustomOrderStatusDto {
  id: string;
  alias: string;
  name: string;
  colorHex: string;
  mappedOrderStatus: OrderStatus;
  mappedOrderStatusLabel: string;
  sortOrder: number;
  isActive: boolean;
  triggerEmailTopic?: string | null;
  triggerWebhookTopic?: string | null;
  dateCreated: string;
  dateUpdated: string;
  /** Only after an assignment with syncMappedOrderStatus: the order was on hold, so only the label changed. */
  orderStayedOnHold?: boolean | null;
}

export interface CreateCustomOrderStatusDto {
  alias: string;
  name: string;
  colorHex: string;
  mappedOrderStatus: OrderStatus;
  sortOrder: number;
  isActive: boolean;
  triggerEmailTopic?: string | null;
  triggerWebhookTopic?: string | null;
}

export type UpdateCustomOrderStatusDto = CreateCustomOrderStatusDto;

export interface AssignCustomOrderStatusDto {
  customOrderStatusId?: string | null;
  customOrderStatusAlias?: string | null;
  reason?: string | null;
  syncMappedOrderStatus?: boolean;
  /** The order status staff saw. The order status is not changed when it is another one by now. */
  expectedOrderStatus?: OrderStatus;
}

export enum DocumentTemplateType {
  Print = 0,
  Export = 1,
}

export enum DocumentEntityType {
  Invoice = 0,
  Order = 1,
  Shipment = 2,
}

export enum DocumentOutputFormat {
  Pdf = 0,
  Html = 1,
  Csv = 2,
  Xml = 3,
  Json = 4,
}

export enum PdfPageSize {
  A4 = 0,
  Letter = 1,
  Legal = 2,
}

export interface DocumentTemplatePdfSettingsDto {
  paperSize: PdfPageSize;
  showLogo: boolean;
  logoMediaKey?: string | null;
  documentTitle?: string | null;
  customHeaderText?: string | null;
  taxRegistrationNumber?: string | null;
  showTaxRegistrationNumber: boolean;
  showStatusStamp: boolean;
  bankDetails?: string | null;
  customFooterText?: string | null;
  accentColorHex?: string | null;
  showSkuColumn: boolean;
  showQuantityColumn: boolean;
  showUnitPriceColumn: boolean;
  showLineTotalColumn: boolean;
  showTaxColumn: boolean;
  showAddresses: boolean;
  showOrderMeta: boolean;
  showTotals: boolean;
}

export interface DocumentTemplateDto {
  id: string;
  alias: string;
  name: string;
  description?: string | null;
  templateType: DocumentTemplateType;
  entityType: DocumentEntityType;
  outputFormat: DocumentOutputFormat;
  viewPath?: string | null;
  templateContent?: string | null;
  pdfSettings?: DocumentTemplatePdfSettingsDto | null;
  isBuiltIn: boolean;
  isCustomized?: boolean;
  isDefault: boolean;
  isEnabled: boolean;
  sortOrder: number;
  dateCreated: string;
  dateUpdated: string;
}

export interface CreateDocumentTemplateDto {
  alias: string;
  name: string;
  description?: string | null;
  templateType: DocumentTemplateType;
  entityType: DocumentEntityType;
  outputFormat: DocumentOutputFormat;
  viewPath?: string | null;
  templateContent?: string | null;
  pdfSettings?: DocumentTemplatePdfSettingsDto | null;
  isDefault: boolean;
  isEnabled: boolean;
  sortOrder: number;
}

export type UpdateDocumentTemplateDto = CreateDocumentTemplateDto;

export interface PreviewDocumentTemplateDto {
  alias?: string | null;
  name?: string | null;
  templateType: DocumentTemplateType;
  entityType: DocumentEntityType;
  outputFormat: DocumentOutputFormat;
  viewPath?: string | null;
  templateContent?: string | null;
  pdfSettings?: DocumentTemplatePdfSettingsDto | null;
  hidePrices?: boolean;
}

export interface DocumentTemplateTokenDto {
  token: string;
  label: string;
  category: string;
  description: string;
  isBlock: boolean;
}

export interface BatchPrintOrdersDto {
  invoiceIds: string[];
  templateId?: string | null;
  templateAlias?: string | null;
  hidePrices?: boolean;
}

export interface BatchExportOrdersDto {
  invoiceIds: string[];
  templateId?: string | null;
  templateAlias?: string | null;
  formatOverride?: DocumentOutputFormat | null;
}

/** Selected product option for display (e.g., Color: Grey) */
export interface SelectedOptionDto {
  optionName: string;
  valueName: string;
}

export interface LineItemDto {
  id: string;
  sku: string | null;
  /** Variant name (e.g., "S-Grey"). For display, prefer productRootName with selectedOptions. */
  name: string | null;
  /** Root product name (e.g., "Premium V-Neck") */
  productRootName: string;
  /** Selected options for this variant (e.g., Color: Grey, Size: S) */
  selectedOptions: SelectedOptionDto[];
  quantity: number;
  amount: number;
  originalAmount: number | null;
  imageUrl: string | null;
  /** Backend-calculated total for this line item */
  calculatedTotal: number;
  /** The line item type (e.g., "Product", "Custom", "Addon"). */
  lineItemType: string;
  /** Child add-on line items linked to this parent product/custom item. */
  childLineItems: LineItemDto[];
  /** The parent line item SKU if this is a child add-on item. */
  parentLineItemSku: string | null;
  /** The parent line item ID if this is a child add-on item. */
  parentLineItemId: string | null;
  /** Whether this line item represents an add-on (non-variant option value). */
  isAddon: boolean;
}

export interface ShipmentDto {
  id: string;
  shipmentType?: ShipmentType;
  isLocalPickup?: boolean;
  status: number;
  statusLabel: string;
  statusCssClass: string;
  trackingNumber: string | null;
  trackingUrl: string | null;
  carrier: string | null;
  shippedDate: string | null;
  actualDeliveryDate: string | null;
  readyForPickupDate?: string | null;
  pickedUpDate?: string | null;
  pickedUpBy?: string | null;
  pickupConfirmedByUser?: string | null;
}

export interface InvoiceNoteDto {
  date: string;
  text: string;
  authorId: string | null;
  author: string | null;
  isVisibleToCustomer: boolean;
}

/** Request to add a note to an invoice */
export interface AddInvoiceNoteDto {
  text: string;
  isVisibleToCustomer: boolean;
}

export interface OrderPageDto {
  items: OrderListItemDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

export interface OrderStatsDto {
  ordersToday: number;
  itemsOrderedToday: number;
  ordersFulfilledToday: number;
  /** Total outstanding value across all unpaid invoices */
  totalOutstandingValue: number;
  /** Number of outstanding (unpaid) invoices */
  outstandingInvoiceCount: number;
  /** Number of overdue invoices */
  overdueInvoiceCount: number;
  /** Currency code for the outstanding values */
  currencyCode: string;
}

export interface DashboardStatsDto {
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  ordersThisMonth: number;
  ordersChangePercent: number;
  revenueThisMonth: number;
  revenueChangePercent: number;
  productCount: number;
  productCountChange: number;
  customerCount: number;
  customerCountChange: number;
}

export interface OrderListParams {
  page?: number;
  pageSize?: number;
  status?: string;
  paymentStatus?: string;
  fulfillmentStatus?: string;
  cancellationStatus?: string;
  archivedStatus?: "active" | "archived" | "all";
  dateFrom?: string;
  dateTo?: string;
  customOrderStatusId?: string;
  channel?: string;
  sourceType?: string;
  warehouseId?: string;
  paymentProvider?: string;
  currency?: string;
  tag?: string;
  search?: string;
  sortBy?: string;
  sortDir?: string;
}

// ============================================
// Order Ops Cockpit Types (Tags, Archive, Bulk, Email, Duplicate)
// ============================================

export interface OrderEmailDeliveryDto {
  id: string;
  topic: string;
  subject: string;
  recipients: string;
  status: string;
  statusLabel: string;
  statusCssClass: string;
  errorMessage?: string | null;
  dateCreated: string;
  dateSent?: string | null;
  attemptNumber: number;
}

export interface OrderFilterWarehouseOptionDto {
  id: string;
  name: string;
}

export interface OrderFilterCustomStatusOptionDto {
  id: string;
  alias: string;
  name: string;
  colorHex: string;
}

export interface OrderFilterProviderOptionDto {
  alias: string;
  displayName: string;
}

export interface OrderFilterOptionsDto {
  channels: string[];
  sourceTypes: string[];
  currencies: string[];
  tags: string[];
  warehouses: OrderFilterWarehouseOptionDto[];
  customOrderStatuses: OrderFilterCustomStatusOptionDto[];
  paymentProviders: OrderFilterProviderOptionDto[];
}

export type ResendOrderEmailType = "orderConfirmation" | "invoice" | "shippingConfirmation";

export interface ResendOrderEmailDto {
  emailType: ResendOrderEmailType;
  shipmentId?: string | null;
  recipientEmail?: string | null;
}

export interface ResendOrderEmailResultDto {
  topic: string;
  queuedCount: number;
  deliveredCount: number;
  deliveries: OrderEmailDeliveryDto[];
}

export interface DuplicateOrderResultDto {
  draftOrderId: string;
  draftNumber: string;
  lineItemCount: number;
  warnings: string[];
}

export interface BulkOrderTagsDto {
  invoiceIds: string[];
  addTags: string[];
  removeTags: string[];
}

export interface BulkOrderArchiveDto {
  invoiceIds: string[];
  isArchived: boolean;
}

export interface BulkOrderFulfillDto {
  invoiceIds: string[];
  carrier?: string | null;
  markAsShipped?: boolean;
}

export interface BulkOrderCaptureDto {
  invoiceIds: string[];
}

export interface BulkOrderCustomStatusDto {
  invoiceIds: string[];
  customOrderStatusId?: string | null;
  syncMappedOrderStatus?: boolean;
}

export interface BulkOrderCancelDto {
  invoiceIds: string[];
  reason: string;
}

export interface BulkOrderActionItemResultDto {
  invoiceId: string;
  invoiceNumber?: string | null;
  succeeded: boolean;
  skipped: boolean;
  message?: string | null;
  stayedOnHold?: boolean;
}

export interface BulkOrderActionResultDto {
  requestedCount: number;
  succeededCount: number;
  skippedCount: number;
  failedCount: number;
  /** How many of the succeeded ones only got the custom status, because an order is on hold. */
  stayedOnHoldCount?: number;
  items: BulkOrderActionItemResultDto[];
}

export enum OrderStatus {
  Pending = 0,
  AwaitingStock = 10,
  ReadyToFulfill = 20,
  Processing = 30,
  PartiallyShipped = 40,
  Shipped = 50,
  Completed = 60,
  Cancelled = 70,
  OnHold = 80,
  FulfilmentFailed = 90,
}

// Entity types for workspace routing
export const MERCHELLO_ORDERS_ENTITY_TYPE = "merchello-orders";

// ============================================
// Fulfillment Types
// ============================================

/** Shipment fulfillment type enum matching backend */
export enum ShipmentType {
  Parcel = 0,
  LocalPickup = 10,
}

/** Request to create a new shipment */
export interface CreateShipmentDto {
  /** Line items to include in shipment. Key: LineItemId, Value: Quantity */
  lineItems: Record<string, number>;
  /** Carrier name (e.g., "UPS", "FedEx", "DHL") */
  carrier?: string;
  /** Tracking number for the shipment */
  trackingNumber?: string;
  /** URL to track the shipment */
  trackingUrl?: string;
  /** When true, immediately marks the created shipment as Shipped (or ReadyForPickup for local pickup). */
  markAsShipped?: boolean;
  /** When true on a local pickup order, immediately marks the created shipment as ReadyForPickup. */
  markAsReadyForPickup?: boolean;
}

/** Request to update shipment tracking info */
export interface UpdateShipmentDto {
  carrier?: string;
  trackingNumber?: string;
  trackingUrl?: string;
  actualDeliveryDate?: string;
  clearActualDeliveryDate?: boolean;
}

/** Shipment status enum values matching backend */
export enum ShipmentStatus {
  Preparing = 0,
  Shipped = 10,
  ReadyForPickup = 15,
  Delivered = 20,
  PickedUp = 25,
  Cancelled = 30,
}

/** Request to update shipment status */
export interface UpdateShipmentStatusDto {
  newStatus: ShipmentStatus;
  carrier?: string;
  trackingNumber?: string;
  trackingUrl?: string;
  pickedUpBy?: string;
}

/** Result returned when explicitly releasing an order to Supplier Direct fulfilment. */
export interface ReleaseFulfillmentResultDto {
  orderId: string;
  released: boolean;
  alreadyReleased: boolean;
  message: string;
  fulfilmentProviderReference?: string | null;
}

/** Result returned when retrying a failed fulfilment submission. */
export interface RetryFulfillmentResultDto {
  orderId: string;
  submitted: boolean;
  alreadySubmitted: boolean;
  message: string;
  fulfilmentProviderReference?: string | null;
}

/** Summary of fulfillment state for the entire invoice (used in fulfillment dialog) */
export interface FulfillmentSummaryDto {
  invoiceId: string;
  invoiceNumber: string;
  overallStatus: "Unfulfilled" | "Processing" | "Partial" | "Fulfilled";
  overallStatusCssClass: string;
  orders: OrderFulfillmentDto[];
}

/** Add-on attached to a shippable fulfillment line item */
export interface FulfillmentAddonDto {
  id: string;
  name: string;
  sku?: string | null;
  quantity: number;
}

/** Order fulfillment state showing shipped vs unshipped items */
export interface OrderFulfillmentDto {
  orderId: string;
  warehouseId: string;
  warehouseName: string;
  status: OrderStatus;
  statusLabel?: string;
  statusCssClass?: string;
  isCancelled?: boolean;
  fulfillmentType?: ShipmentType;
  isLocalPickup?: boolean;
  pickupAddressSummary?: string | null;
  pickupInstructions?: string | null;
  expectedReadyTimeLabel?: string | null;
  deliveryMethod: string;
  fulfilmentProviderKey?: string | null;
  fulfilmentProviderName?: string | null;
  fulfilmentProviderReference?: string | null;
  lineItems: FulfillmentLineItemDto[];
  shipments: ShipmentDetailDto[];
}

/** Line item with fulfillment quantities */
export interface FulfillmentLineItemDto {
  id: string;
  sku: string | null;
  /** Variant name (e.g., "S-Grey"). For display, prefer productRootName with selectedOptions. */
  name: string | null;
  /** Root product name (e.g., "Premium V-Neck") */
  productRootName: string;
  /** Selected options for this variant (e.g., Color: Grey, Size: S) */
  selectedOptions: SelectedOptionDto[];
  orderedQuantity: number;
  shippedQuantity: number;
  preparingQuantity: number;
  remainingQuantity: number;
  imageUrl: string | null;
  amount: number;
  addons?: FulfillmentAddonDto[];
}

/** Full shipment details for display */
export interface ShipmentDetailDto {
  id: string;
  orderId: string;
  invoiceId?: string | null;
  invoiceNumber?: string | null;
  /** Current status of the shipment */
  status: ShipmentStatus;
  /** Whether this shipment is a standard parcel or local pickup */
  shipmentType?: ShipmentType;
  /** True when this shipment is Click & Collect local pickup */
  isLocalPickup?: boolean;
  /** Human-readable status label (e.g., "Preparing", "Shipped", "Ready for Pickup", "Picked Up") */
  statusLabel: string;
  /** CSS class for status badge styling */
  statusCssClass: string;
  carrier: string | null;
  trackingNumber: string | null;
  trackingUrl: string | null;
  dateCreated: string;
  /** Date the shipment was handed to the carrier */
  shippedDate: string | null;
  actualDeliveryDate: string | null;
  readyForPickupDate?: string | null;
  pickedUpDate?: string | null;
  pickedUpBy?: string | null;
  pickupConfirmedByUser?: string | null;
  lineItems: ShipmentLineItemDto[];
  /** Whether the shipment can be marked as shipped (parcel shipment in Preparing status) */
  canMarkAsShipped: boolean;
  /** Whether the shipment can be marked as delivered (parcel shipment in Shipped status) */
  canMarkAsDelivered: boolean;
  /** Whether a local pickup shipment can be marked ready for pickup */
  canMarkAsReadyForPickup?: boolean;
  /** Whether a local pickup shipment can be confirmed as picked up */
  canMarkAsPickedUp?: boolean;
  /** Whether the shipment can be cancelled (not in terminal state) */
  canCancel: boolean;
}

/** Lookup details for a single warehouse-level fulfillment order */
export interface FulfillmentOrderLookupDto {
  id: string;
  invoiceId: string;
  invoiceNumber: string;
  customerName: string;
  customerEmail: string | null;
  warehouseId: string;
  warehouseName: string | null;
  status: number;
  statusLabel: string;
  statusCssClass: string;
  customOrderStatusAlias: string | null;
  customOrderStatusName: string | null;
  itemCount: number;
  shippingCost: number;
  currencyCode: string;
  dateCreated: string;
}

/** Line item within a shipment */
export interface ShipmentLineItemDto {
  id: string;
  lineItemId: string;
  sku: string | null;
  /** Variant name (e.g., "S-Grey"). For display, prefer productRootName with selectedOptions. */
  name: string | null;
  /** Root product name (e.g., "Premium V-Neck") */
  productRootName: string;
  /** Selected options for this variant (e.g., Color: Grey, Size: S) */
  selectedOptions: SelectedOptionDto[];
  quantity: number;
  imageUrl: string | null;
}

/** For tracking items being added to a new shipment in the UI */
export interface PendingShipmentItem {
  lineItemId: string;
  name: string;
  sku: string | null;
  quantity: number;
  maxQuantity: number;
  imageUrl: string | null;
}

// ============================================
// Export Types
// ============================================

/** Request to export orders within a date range */
export interface ExportOrderDto {
  fromDate: string;
  toDate: string;
}

/** Order export item for CSV generation */
export interface OrderExportItemDto {
  invoiceNumber: string;
  invoiceDate: string;
  paymentStatus: string;
  billingName: string;
  /** Whether the tax is already part of the subtotal, so it does not come on top */
  pricesIncludeTax: boolean;
  subTotal: number;
  discount: number;
  paymentFee: number;
  tax: number;
  shipping: number;
  /** Added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off. */
  adjustmentsAfterTax: number;
  total: number;
  currencyCode: string;
  storeCurrencyCode: string;
  subTotalInStoreCurrency: number | null;
  discountInStoreCurrency: number | null;
  paymentFeeInStoreCurrency: number | null;
  taxInStoreCurrency: number | null;
  shippingInStoreCurrency: number | null;
  adjustmentsAfterTaxInStoreCurrency: number | null;
  totalInStoreCurrency: number | null;
}

// ============================================
// Invoice Edit Types
// ============================================

/** Discount value type enum (matches C# JsonStringEnumConverter serialization) */
export enum DiscountValueType {
  FixedAmount = "FixedAmount",
  Percentage = "Percentage",
  Free = "Free",
}

/** Invoice data for editing */
export interface InvoiceForEditDto {
  id: string;
  invoiceNumber: string;
  fulfillmentStatus: string;
  /**
   * CSS class for fulfillment status styling (e.g., "unfulfilled", "partial", "fulfilled").
   * Calculated by backend to avoid frontend logic duplication.
   */
  fulfillmentStatusCssClass: string;
  canEdit: boolean;
  cannotEditReason: string | null;
  currencySymbol: string;
  currencyCode: string;
  storeCurrencyCode?: string;
  storeCurrencySymbol?: string;
  pricingExchangeRate?: number | null;
  totalInStoreCurrency?: number | null;
  orders: OrderForEditDto[];
  /** Order-level discounts (coupons, etc.) - can be viewed and removed */
  orderDiscounts: DiscountLineItemDto[];
  /** Shipping address country code (for region validation when adding products) */
  shippingCountryCode: string | null;
  /** Shipping address region/state code (for region validation when adding products) */
  shippingRegion: string | null;
  /** Subtotal before discounts (products + custom items) */
  subTotal: number;
  /** Total discount amount (always positive) */
  discountTotal: number;
  /** Subtotal after discounts (SubTotal - DiscountTotal) */
  adjustedSubTotal: number;
  /** Subtotal in the terms of the shown line prices. Differs from subTotal when tax was taken out of the prices. */
  shownSubTotal: number;
  /** Discount that goes with shownSubTotal (always positive) */
  shownDiscountTotal: number;
  /** shownSubTotal less shownDiscountTotal */
  shownAdjustedSubTotal: number;
  /** The shipping and payment fee that make the summary rows add up to the total. */
  shownShippingTotal: number;
  shownPaymentFee: number;
  /** What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off. */
  adjustmentsAfterTax: number;
  /** Total shipping cost across all orders */
  shippingTotal: number;
  /** Tax amount */
  tax: number;
  /** Grand total */
  total: number;
  /** Current payment status code */
  paymentStatus?: string;
  /** Human-readable payment status label */
  paymentStatusDisplay?: string;
  /** Net amount already paid */
  amountPaid?: number;
  /** Current balance due */
  balanceDue?: number;
  /** Current overpayment credit due */
  creditDue?: number;
  /** Whether invoice is already tax-exempt */
  isTaxExempt?: boolean;
  /** Whether invoice uses tax-inclusive (gross) catalog pricing */
  pricesIncludeTax?: boolean;
}

/** Order data for editing */
export interface OrderForEditDto {
  id: string;
  status: string;
  canEdit?: boolean;
  hasShipments?: boolean;
  cannotEditReason?: string | null;
  shippingCost: number;
  shippingMethodName: string | null;
  lineItems: LineItemForEditDto[];
}

/** Line item data for editing */
export interface LineItemForEditDto {
  id: string;
  orderId: string;
  sku: string | null;
  /** Variant name (e.g., "S-Grey"). For display, prefer productRootName with selectedOptions. */
  name: string | null;
  /** Root product name (e.g., "Premium V-Neck") */
  productRootName: string;
  /** Selected options for this variant (e.g., Color: Grey, Size: S) */
  selectedOptions: SelectedOptionDto[];
  productId: string | null;
  quantity: number;
  /** The stored price, which edits and discounts work with */
  amount: number;
  /** The price to show, so that the lines add up to the subtotal shown */
  shownAmount: number;
  originalAmount: number | null;
  imageUrl: string | null;
  isTaxable: boolean;
  taxRate: number;
  lineItemType: string;
  /** Whether stock is tracked for this product */
  isStockTracked: boolean;
  /** Available stock (current - reserved) for quantity increase validation */
  availableStock: number | null;
  discounts: DiscountLineItemDto[];
  /** Child add-on line items linked to this parent product */
  childLineItems: LineItemForEditDto[];
  /** The parent line item SKU if this is a child add-on item */
  parentLineItemSku: string | null;
  /** Whether this line item represents an add-on (non-variant option value) */
  isAddon: boolean;
  /** Number of units already shipped/delivered on non-cancelled shipments */
  shippedQuantity?: number;
  /** Number of unfulfilled units remaining on this line item */
  unfulfilledQuantity?: number;
  /** Minimum editable quantity (at least shippedQuantity when partially shipped, otherwise 1) */
  minQuantity?: number;
  /** Whether this line item can be edited */
  canEdit?: boolean;
  /** Whether this line item can be completely removed */
  canRemove?: boolean;
  /** Whether discounts can be added/removed on this line item */
  canEditDiscount?: boolean;
}

/** Discount line item */
export interface DiscountLineItemDto {
  id: string;
  name: string | null;
  /** The calculated discount amount (always positive) */
  amount: number;
  /** The original discount value type (FixedAmount, Percentage, or Free) */
  type: DiscountValueType;
  /** The original discount value (e.g., 10 for £10 off or 10%) */
  value: number;
  reason: string | null;
  isVisibleToCustomer: boolean;
}

/** Request to edit an invoice */
export interface EditInvoiceDto {
  lineItems: EditLineItemDto[];
  removedLineItems: RemoveLineItemDto[];
  /** IDs of order-level discounts to remove (coupons, etc.) */
  removedOrderDiscounts: string[];
  customItems: AddCustomItemDto[];
  /** Products to add (with optional add-ons) */
  productsToAdd?: AddProductToOrderDto[];
  /** Order-level discounts to add (not tied to specific line items) */
  orderDiscounts?: LineItemDiscountDto[];
  /** Promotional discount codes to apply via checkout discount logic */
  orderDiscountCodes?: string[];
  orderShippingUpdates: OrderShippingUpdateDto[];
  editReason: string | null;
  /** If true, removes tax from all line items (VAT exemption) */
  shouldRemoveTax: boolean;
}

/** Request to add a product (variant) to an order, with optional add-on selections */
export interface AddProductToOrderDto {
  /** The product variant ID */
  productId: string;
  /** Quantity to add */
  quantity: number;
  /** The warehouse that will fulfill this product */
  warehouseId: string;
  /** The shipping option for this product */
  shippingOptionId: string;
  /**
   * Optional selection key (supports dynamic providers).
   * Format: "so:{guid}" or "dyn:{provider}:{serviceCode}".
   */
  selectionKey?: string | null;
  /** Selected add-on options (non-variant product options) */
  addons: OrderAddonDto[];
}

/** A selected add-on option value for a product */
export interface OrderAddonDto {
  /** The option ID (ProductOption.Id) */
  optionId: string;
  /** The option value ID (ProductOptionValue.Id) */
  optionValueId: string;
  /** Display name for the add-on (e.g., "Gift Wrap: Premium") */
  name: string;
  /** Price adjustment to add to the base product price */
  priceAdjustment: number;
  /** Cost adjustment for this add-on (for profit calculations) */
  costAdjustment: number;
  /** SKU suffix to append to the parent product SKU */
  skuSuffix: string | null;
  weightKg?: number | null;
  lengthCm?: number | null;
  widthCm?: number | null;
  heightCm?: number | null;
}

/** A custom add-on attached to a custom line item */
export interface CustomItemAddonDto {
  /** Add-on key/name (e.g., "Drawers") */
  key: string;
  /** Add-on value (e.g., "Left side") */
  value: string;
  /** Price adjustment per unit to add to the parent custom item */
  priceAdjustment: number;
  /** Cost adjustment per unit for profit calculations */
  costAdjustment: number;
  /** Optional SKU suffix to append to the parent SKU */
  skuSuffix: string | null;
}

/** Line item removal with return-to-stock option */
export interface RemoveLineItemDto {
  id: string;
  /** Whether to return the item to available stock (default: true). False for damaged/faulty items. */
  shouldReturnToStock: boolean;
}

/** Per-order shipping cost update */
export interface OrderShippingUpdateDto {
  orderId: string;
  shippingCost: number;
}

/** Edit details for an existing line item */
export interface EditLineItemDto {
  id: string;
  quantity: number | null;
  /** When quantity decreased, whether to return reduced qty to stock. Default: true. */
  shouldReturnToStock: boolean;
  discount: LineItemDiscountDto | null;
  /** Explicit flag indicating an existing discount on this line item should be removed. */
  shouldRemoveDiscount?: boolean;
}

/** Discount to apply to a line item */
export interface LineItemDiscountDto {
  /** Display label shown in order summaries and discount rows */
  displayName: string | null;
  type: DiscountValueType;
  value: number;
  reason: string | null;
  isVisibleToCustomer: boolean;
}


/** Custom item to add to the invoice */
export interface AddCustomItemDto {
  name: string;
  /** SKU for the custom item */
  sku: string;
  /** Unit price (selling price) */
  price: number;
  /** Unit cost (for profit/loss calculations) */
  cost: number;
  quantity: number;
  /** Tax group ID. If null/undefined, item is not taxable */
  taxGroupId: string | null;
  isPhysicalProduct: boolean;
  /** Warehouse ID for physical products */
  warehouseId?: string | null;
  /** Shipping option ID for physical products (null means no shipping) */
  shippingOptionId?: string | null;
  /** Optional custom add-ons attached to this item */
  addons: CustomItemAddonDto[];
}

/** Product variant result used by custom item autocomplete in order edit */
export interface OrderProductAutocompleteDto {
  /** Variant ID */
  id: string;
  /** Product root ID */
  productRootId: string;
  /** Product root name */
  rootName: string;
  /** Variant name */
  name: string;
  /** Variant SKU */
  sku: string | null;
  /** Variant price */
  price: number;
  /** Variant cost of goods */
  cost: number;
  /** Product root tax group ID */
  taxGroupId: string | null;
  /** Whether this item should be treated as physical in order edit */
  isPhysicalProduct: boolean;
  /** Variant image URL (falls back to root image) */
  imageUrl: string | null;
}

/** Tax group data for dropdowns */
export interface TaxGroupDto {
  id: string;
  name: string;
  taxPercentage: number;
}

/** Response after editing an invoice */
export interface EditInvoiceResultDto {
  isSuccessful: boolean;
  errorMessage: string | null;
  /** Warning messages (stock issues, etc.) - edit succeeded but user should be notified */
  warnings: string[];
}

// ============================================
// Preview Edit Types (Single Source of Truth)
// ============================================

/**
 * Result of previewing invoice edit calculations.
 * All calculations are performed server-side - this is the single source of truth.
 */
export interface PreviewEditResultDto {
  currencyCode: string;
  currencySymbol: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  pricingExchangeRate?: number | null;
  /** Subtotal before discounts (products + custom items) */
  subTotal: number;
  /** Total discount amount (always positive) */
  discountTotal: number;
  /** Subtotal after discounts (SubTotal - DiscountTotal) */
  adjustedSubTotal: number;
  /** Subtotal in the terms of the shown line prices. Differs from subTotal when tax was taken out of the prices. */
  shownSubTotal: number;
  /** Discount that goes with shownSubTotal (always positive) */
  shownDiscountTotal: number;
  /** shownSubTotal less shownDiscountTotal */
  shownAdjustedSubTotal: number;
  /** The shipping and payment fee that make the summary rows add up to the total. */
  shownShippingTotal: number;
  shownPaymentFee: number;
  /** What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off. */
  adjustmentsAfterTax: number;
  /** Total shipping cost across all orders */
  shippingTotal: number;
  /** Tax amount calculated on discounted amounts */
  tax: number;
  /** The tax provider gave no answer: the edit cannot be saved until it does, and the total can then be another one. */
  isTaxEstimated?: boolean;
  /** Whether the tax is already part of the prices, so it does not come on top of the subtotal */
  pricesIncludeTax?: boolean;
  /** Grand total (AdjustedSubTotal + Tax + ShippingTotal) */
  total: number;
  totalInStoreCurrency?: number | null;
  /** Net amount already paid */
  amountPaid?: number;
  /** Projected remaining balance due */
  balanceDue?: number;
  /** Projected overpayment credit due */
  creditDue?: number;
  /** Per-line-item calculated totals for display */
  lineItems: LineItemPreviewDto[];
  /** What the edit does to each discount that is already on the invoice. An older server does not send it. */
  discounts?: DiscountPreviewDto[] | null;
  /** Validation warnings (e.g., discount exceeds item value) */
  warnings: string[];
}

/** What a discount that is already on the invoice becomes when the previewed edit is saved */
export interface DiscountPreviewDto {
  id: string;
  /** Amount after the edit (always positive), in the invoice currency */
  amount: number;
  /** Percentage or fixed amount after the edit */
  value: number;
  /** amount in the terms of the shown line prices */
  shownAmount: number;
  /** value in the terms of the shown line prices. A percentage stays the same. */
  shownValue: number;
  /** Whether saving the edit takes this discount off the invoice */
  isRemoved: boolean;
}

/** Calculated values for a single line item */
export interface LineItemPreviewDto {
  /** Line item ID */
  id: string;
  /** Calculated total for this line item (amount * quantity - discount) */
  calculatedTotal: number;
  /** Discounted unit price (original price - per-unit discount) */
  discountedUnitPrice: number;
  /** Unit price to show, so that the lines add up to the subtotal shown */
  shownUnitPrice: number;
  /** calculatedTotal in the same terms as shownUnitPrice */
  shownTotal: number;
  /** discountedUnitPrice in the same terms as shownUnitPrice */
  shownDiscountedUnitPrice: number;
  /** Calculated discount amount for this line item */
  discountAmount: number;
  /** Tax amount for this line item */
  taxAmount: number;
  /**
   * Whether the requested quantity increase exceeds available stock.
   * Calculated by backend based on current stock levels and tracking settings.
   * Frontend should use this instead of local stock validation logic.
   */
  hasInsufficientStock: boolean;
  /**
   * Whether a discount can be added to this line item.
   * Backend determines this based on business rules (e.g., original discount was removed).
   * Frontend should use this instead of local canModifyDiscount logic.
   */
  canAddDiscount: boolean;
}

// ============================================
// Discount Preview Types
// ============================================

/** Request DTO for previewing discount calculation on a line item */
export interface PreviewDiscountRequestDto {
  /** Unit price of the line item */
  lineItemPrice: number;
  /** Quantity of items */
  quantity: number;
  /** Type of discount (FixedAmount or Percentage) */
  discountType: DiscountValueType;
  /** Discount value (amount for fixed, percentage for percentage type) */
  discountValue: number;
  /** Currency code for proper rounding (e.g., "GBP", "USD", "JPY"). If not provided, defaults to store currency. */
  currencyCode?: string;
}

/** Result DTO for discount preview calculation */
export interface PreviewDiscountResultDto {
  /** Line total before discount (price * quantity) */
  lineTotal: number;
  /** Calculated discount amount (always positive) */
  discountAmount: number;
  /** Total after discount applied */
  discountedTotal: number;
}

// ============================================
// Create Order Types
// ============================================

/** Request to create a manual order from the admin backoffice */
export interface CreateManualOrderDto {
  /** Billing address for the order (required) */
  billingAddress: AddressDto;
  /** Shipping address for the order. If null, billing address is used. */
  shippingAddress?: AddressDto | null;
  /** Custom items to add to the order */
  customItems: AddCustomItemDto[];
}

/** Result DTO returned after creating a manual order */
export interface CreateManualOrderResultDto {
  /** Whether the manual order was created successfully */
  isSuccessful: boolean;
  /** The ID of the created invoice (if successful) */
  invoiceId?: string;
  /** The invoice number of the created order (if successful) */
  invoiceNumber?: string;
  /** Error message if creation failed */
  errorMessage?: string;
}

/** Result DTO for customer lookup, containing customer info and their past shipping addresses */
export interface CustomerLookupResultDto {
  /** Customer ID if this is a registered customer, null for guests */
  customerId: string | null;
  /** Customer name from billing address */
  name: string;
  /** Customer email from billing address */
  email: string;
  /** Customer phone from billing address */
  phone?: string;
  /** The most recent billing address for this customer */
  billingAddress: AddressDto;
  /** De-duplicated list of past shipping addresses from this customer's orders */
  pastShippingAddresses: AddressDto[];
  /** Whether the customer has account terms enabled */
  hasAccountTerms: boolean;
  /** Optional credit limit for account customers */
  creditLimit: number | null;
}

// ============================================
// Order Table Column Types
// ============================================

/**
 * Available columns for the order table component.
 * 'invoiceNumber' is always shown regardless of configuration.
 */
export type OrderColumnKey =
  | "select" // Checkbox for multi-select
  | "invoiceNumber" // Order/invoice number (always shown)
  | "store" // Store badge (shown in All Stores aggregate mode)
  | "date" // Date created
  | "customer" // Customer name
  | "channel" // Sales channel
  | "total" // Order total
  | "paymentStatus" // Payment status badge
  | "fulfillmentStatus" // Fulfillment status badge
  | "itemCount"; // Number of items

/** Column header labels */
export const ORDER_COLUMN_LABELS: Record<OrderColumnKey, string> = {
  select: "",
  invoiceNumber: "Order",
  store: "Store",
  date: "Date",
  customer: "Customer",
  channel: "Channel",
  total: "Total",
  paymentStatus: "Payment",
  fulfillmentStatus: "Fulfillment",
  itemCount: "Items",
};

/** Default columns for a full order list */
export const DEFAULT_ORDER_COLUMNS: OrderColumnKey[] = [
  "invoiceNumber",
  "date",
  "customer",
  "total",
  "paymentStatus",
  "fulfillmentStatus",
];

/** Compact columns for modals/previews */
export const COMPACT_ORDER_COLUMNS: OrderColumnKey[] = [
  "invoiceNumber",
  "date",
  "total",
  "paymentStatus",
  "fulfillmentStatus",
  "itemCount",
];

// ============================================
// Order Table Event Types
// ============================================

/** Event detail for order click */
export interface OrderClickEventDetail {
  orderId: string;
  order: OrderListItemDto;
}

/** Event detail for selection change */
export interface OrderSelectionChangeEventDetail {
  selectedIds: string[];
}

/** Supported sort columns for orders list */
export type OrderSortBy = "date" | "total" | "customer" | "invoiceNumber";

/** Sort direction */
export type OrderSortDir = "asc" | "desc";

/** Event detail for table sort change */
export interface OrderSortChangeEventDetail {
  sortBy: OrderSortBy;
  sortDir: OrderSortDir;
}
