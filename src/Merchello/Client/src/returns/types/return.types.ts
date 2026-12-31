export enum ReturnStatus {
  Requested = 10,
  Pending = 20,
  Approved = 30,
  Rejected = 40,
  InTransit = 50,
  Received = 60,
  Processing = 70,
  Completed = 80,
  Cancelled = 90,
}

export enum ReturnType {
  Refund = 1,
  Exchange = 2,
  StoreCredit = 3,
}

export enum ReturnRefundPartStatus {
  Unconfirmed = 0,
  Refunded = 10,
  Failed = 20,
  /** No gateway can make it, and staff did not confirm yet that they paid it back by hand. */
  AwaitingManualPayment = 30,
}

export enum UnconfirmedRefundAction {
  SendAgain = 0,
  RecordAsRefunded = 10,
  TreatAsNotRefunded = 20,
}

export enum ReturnLineItemCondition {
  Unknown = 0,
  New = 1,
  LikeNew = 2,
  Used = 3,
  Damaged = 4,
  Defective = 5,
}

export interface ReturnListItemDto {
  id: string;
  storeId?: string | null;
  storeName?: string | null;
  invoiceId: string;
  invoiceNumber: string;
  customerId: string;
  customerName?: string | null;
  customerEmail?: string | null;
  rmaNumber: string;
  status: ReturnStatus;
  statusLabel: string;
  statusCssClass: string;
  returnType: ReturnType;
  returnTypeLabel: string;
  refundAmount: number;
  formattedRefundAmount: string;
  restockingFee: number;
  currencyCode: string;
  currencySymbol: string;
  itemCount: number;
  receivedItemCount: number;
  restockedItemCount: number;
  dateRequested: string;
  dateCompleted?: string | null;
}

export interface ReturnPageDto {
  items: ReturnListItemDto[];
  pageIndex: number;
  totalPages: number;
  totalItems: number;
  hasPreviousPage: boolean;
  hasNextPage: boolean;
}

export interface ReturnStatsDto {
  totalCount: number;
  requestedCount: number;
  approvedCount: number;
  inTransitCount: number;
  receivedCount: number;
  completedCount: number;
  rejectedCount: number;
  cancelledCount: number;
  openCount: number;
  totalRefundedInStoreCurrency: number;
  formattedTotalRefunded: string;
  totalRestockingFeesInStoreCurrency: number;
  formattedTotalRestockingFees: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
}

export interface ReturnCustomerGiftCardDto {
  id: string;
  maskedCode: string;
  currentBalance: number;
  formattedBalance: string;
  currencyCode: string;
  status: number;
  cardType: number;
  isReloadable: boolean;
}

export interface ReturnLineItemDto {
  id: string;
  originalLineItemId: string;
  productId?: string | null;
  warehouseId?: string | null;
  warehouseName?: string | null;
  sku?: string | null;
  name?: string | null;
  quantityRequested: number;
  quantityReceived: number;
  quantityRestocked: number;
  unitPrice: number;
  formattedUnitPrice: string;
  refundAmount: number;
  formattedRefundAmount: string;
  returnReasonId: string;
  returnReasonName?: string | null;
  customerComments?: string | null;
  condition: ReturnLineItemCondition;
  conditionLabel: string;
  shouldRestock: boolean;
  isOrderShipped?: boolean;
  canRestock: boolean;
}

export interface ReturnRefundablePaymentDto {
  paymentId: string;
  providerAlias?: string | null;
  paymentMethod?: string | null;
  transactionId?: string | null;
  originalAmount: number;
  refundableAmount: number;
  formattedRefundableAmount: string;
  currencyCode: string;
  supportsAutomaticRefund: boolean;
  supportsPartialRefunds: boolean;
  dateCreated: string;
}

export interface ReturnRefundDto {
  number: number;
  paymentId?: string | null;
  paymentMethod?: string | null;
  paymentTransactionId?: string | null;
  refundTransactionId?: string | null;
  amount: number;
  formattedAmount: string;
  status: ReturnRefundPartStatus;
  statusLabel: string;
  statusCssClass: string;
  dateSent: string;
  /** Whether an unconfirmed refund can be sent again without paying it twice. */
  canSendAgain?: boolean;
}

export interface UnconfirmedRefundDecisionDto {
  number: number;
  action: UnconfirmedRefundAction;
}

export interface ReturnDetailDto {
  id: string;
  storeId?: string | null;
  storeName?: string | null;
  invoiceId: string;
  invoiceNumber: string;
  orderId?: string | null;
  customerId: string;
  customerName?: string | null;
  customerEmail?: string | null;
  rmaNumber: string;
  status: ReturnStatus;
  statusLabel: string;
  statusCssClass: string;
  returnType: ReturnType;
  returnTypeLabel: string;
  customerNotes: string;
  staffNotes?: string | null;
  approvedBy?: string | null;
  rejectionReason?: string | null;
  cancellationReason?: string | null;
  carrier?: string | null;
  trackingNumber?: string | null;
  refundAmount: number;
  formattedRefundAmount: string;
  restockingFee: number;
  formattedRestockingFee: string;
  currencyCode: string;
  currencySymbol: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  pricingExchangeRate?: number | null;
  refundAmountInStoreCurrency?: number | null;
  formattedRefundAmountInStoreCurrency?: string | null;
  pricesIncludeTax: boolean;
  refundPaymentId?: string | null;
  refundTransactionId?: string | null;
  giftCardId?: string | null;
  giftCardMaskedCode?: string | null;
  exchangeInvoiceId?: string | null;
  exchangeInvoiceNumber?: string | null;
  defaultRestockingFeePercentage?: number;
  autoRestockResellableByDefault?: boolean;
  remainingUnsettledInvoiceAmount?: number;
  formattedRemainingUnsettledInvoiceAmount?: string;
  itemCount: number;
  dateRequested: string;
  dateApproved?: string | null;
  dateRejected?: string | null;
  dateInTransit?: string | null;
  dateReceived?: string | null;
  dateCompleted?: string | null;
  dateCancelled?: string | null;
  canApprove: boolean;
  canReject: boolean;
  canMarkInTransit: boolean;
  canReceive: boolean;
  canRestock: boolean;
  canRefund: boolean;
  canCancel: boolean;
  lineItems: ReturnLineItemDto[];
  refundablePayments: ReturnRefundablePaymentDto[];
  customerStoreCreditCards?: ReturnCustomerGiftCardDto[];
  refunds?: ReturnRefundDto[];
  refundedAmount?: number;
  formattedRefundedAmount?: string;
  openRefundAmount?: number;
  formattedOpenRefundAmount?: string;
  hasUnconfirmedRefund?: boolean;
  manualAmountDue?: number;
  formattedManualAmountDue?: string;
  refundedElsewhereAmount?: number;
  formattedRefundedElsewhereAmount?: string;
  warnings?: string[];
}

export interface ReturnReasonDto {
  id: string;
  name: string;
  description?: string | null;
  requiresCustomerComment: boolean;
  isActive: boolean;
  sortOrder: number;
  dateCreated: string;
}

export interface ReturnLineItemEligibilityDto {
  lineItemId: string;
  orderId?: string | null;
  productId?: string | null;
  warehouseId?: string | null;
  sku?: string | null;
  name: string;
  quantityOrdered: number;
  quantityAlreadyReturned: number;
  quantityReturnable: number;
  unitPrice: number;
  effectiveRefundableUnitAmount: number;
  formattedEffectiveRefundableUnitAmount: string;
  isOrderShipped?: boolean;
  isEligible: boolean;
  ineligibleReason?: string | null;
}

export interface ReturnEligibilityDto {
  invoiceId: string;
  invoiceNumber: string;
  isEligible: boolean;
  ineligibleReason?: string | null;
  currencyCode: string;
  currencySymbol: string;
  pricesIncludeTax: boolean;
  remainingRefundablePaymentAmount: number;
  formattedRemainingRefundablePaymentAmount: string;
  remainingUnsettledInvoiceAmount?: number;
  formattedRemainingUnsettledInvoiceAmount?: string;
  selfServiceEnabled?: boolean;
  returnWindowDays?: number;
  allowedReturnTypes?: ReturnType[];
  lineItems: ReturnLineItemEligibilityDto[];
}

export interface CreateReturnLineItemDto {
  originalLineItemId: string;
  quantityRequested: number;
  returnReasonId: string;
  customerComments?: string | null;
}

export interface CreateReturnRequestDto {
  orderId?: string | null;
  returnType: ReturnType;
  customerNotes?: string | null;
  staffNotes?: string | null;
  autoApprove?: boolean;
  lineItems: CreateReturnLineItemDto[];
}

export interface ApproveReturnDto {
  carrier?: string | null;
  trackingNumber?: string | null;
  staffNotes?: string | null;
  returnType?: ReturnType | null;
}

export interface RejectReturnDto {
  rejectionReason: string;
  staffNotes?: string | null;
}

export interface MarkReturnInTransitDto {
  carrier?: string | null;
  trackingNumber?: string | null;
  staffNotes?: string | null;
}

export interface ReceiveReturnLineItemDto {
  returnLineItemId: string;
  quantityReceived: number;
  condition: ReturnLineItemCondition;
  shouldRestock: boolean;
}

export interface ReceiveReturnDto {
  lineItems: ReceiveReturnLineItemDto[];
  staffNotes?: string | null;
  autoRestock?: boolean;
}

export interface ReturnRefundPreviewPartDto {
  paymentId: string;
  paymentMethod?: string | null;
  paymentTransactionId?: string | null;
  amount: number;
  formattedAmount: string;
  isManual: boolean;
}

export interface ReturnRefundPreviewDto {
  automaticAmount: number;
  formattedAutomaticAmount: string;
  manualAmount: number;
  formattedManualAmount: string;
  parts: ReturnRefundPreviewPartDto[];
}

export interface ProcessReturnRefundDto {
  paymentId?: string | null;
  restockingFee?: number | null;
  overrideRefundAmount?: number | null;
  isManualRefund?: boolean;
  manualAmountPaid?: number | null;
  reason?: string | null;
  returnTypeOverride?: ReturnType | null;
  giftCardId?: string | null;
  exchangeInvoiceId?: string | null;
  staffNotes?: string | null;
  unconfirmedRefunds?: UnconfirmedRefundDecisionDto[];
}

export interface RestockReturnLineItemDto {
  returnLineItemId: string;
  quantityToRestock: number;
  warehouseId?: string | null;
}

export interface RestockReturnItemsDto {
  lineItems?: RestockReturnLineItemDto[];
}

export interface CancelReturnDto {
  reason: string;
  /** The numbers of the unconfirmed refunds that staff checked at the gateway: they were not made. */
  refundsNotMade?: number[];
}

export interface CreateReturnReasonDto {
  name: string;
  description?: string | null;
  requiresCustomerComment: boolean;
  isActive: boolean;
  sortOrder: number;
}

export interface UpdateReturnReasonDto {
  name: string;
  description?: string | null;
  requiresCustomerComment: boolean;
  isActive: boolean;
  sortOrder: number;
}

export interface ReturnQueryParams {
  status?: ReturnStatus;
  statuses?: ReturnStatus[];
  returnType?: ReturnType;
  search?: string;
  invoiceId?: string;
  customerId?: string;
  sortBy?: string;
  sortDirection?: "asc" | "desc";
  page?: number;
  pageSize?: number;
}

/**
 * The condition to offer first when a returned item arrives. The seeded return reasons for damaged and
 * faulty items (`ReturnFactory.DefaultReasonDefinitions`) carry no code, so their name decides.
 */
export function getExpectedReturnCondition(returnReasonName?: string | null): ReturnLineItemCondition {
  const reason = (returnReasonName ?? "").toLowerCase();
  if (/defect|fault/.test(reason)) return ReturnLineItemCondition.Defective;
  if (reason.includes("damaged")) return ReturnLineItemCondition.Damaged;
  return ReturnLineItemCondition.New;
}

export function isConditionResellable(condition: ReturnLineItemCondition): boolean {
  return (
    condition === ReturnLineItemCondition.New ||
    condition === ReturnLineItemCondition.LikeNew ||
    condition === ReturnLineItemCondition.Used
  );
}
