import { localizeTerm } from "@localization/utils/localize.js";

export type GiftCardStatus =
  | 0
  | 10
  | 20
  | 30
  | 40
  | 50
  | "Inactive"
  | "Active"
  | "Depleted"
  | "Expired"
  | "Suspended"
  | "Cancelled";

export type GiftCardStatusName = "Inactive" | "Active" | "Depleted" | "Expired" | "Suspended" | "Cancelled";
export type GiftCardType = 1 | 2 | 3 | "Digital" | "Physical" | "StoreCredit";
export type GiftCardTypeName = "Digital" | "Physical" | "StoreCredit";

export function normalizeGiftCardType(cardType: GiftCardType | number | string | null | undefined): GiftCardTypeName {
  if (typeof cardType === "number") {
    switch (cardType) {
      case 2:
        return "Physical";
      case 3:
        return "StoreCredit";
      default:
        return "Digital";
    }
  }
  const s = String(cardType ?? "").trim().toLowerCase();
  switch (s) {
    case "2":
    case "physical":
      return "Physical";
    case "3":
    case "storecredit":
    case "store_credit":
    case "store-credit":
      return "StoreCredit";
    default:
      return "Digital";
  }
}

export function localizeGiftCardType(
  host: object | undefined,
  cardType: GiftCardType | number | string | null | undefined,
): string {
  switch (normalizeGiftCardType(cardType)) {
    case "Physical":
      return localizeTerm(host, "merchelloGiftCards_typePhysical", "Gift Card (Physical)");
    case "StoreCredit":
      return localizeTerm(host, "merchelloGiftCards_typeStoreCredit", "Store Credit");
    default:
      return localizeTerm(host, "merchelloGiftCards_typeDigital", "Gift Card (Digital)");
  }
}

export function normalizeGiftCardStatus(status: GiftCardStatus | number | string | null | undefined): GiftCardStatusName {
  if (typeof status === "number") {
    switch (status) {
      case 0:
        return "Inactive";
      case 10:
        return "Active";
      case 20:
        return "Depleted";
      case 30:
        return "Expired";
      case 40:
        return "Suspended";
      case 50:
        return "Cancelled";
      default:
        return "Inactive";
    }
  }
  const s = String(status ?? "").trim();
  switch (s) {
    case "0":
    case "Inactive":
      return "Inactive";
    case "10":
    case "Active":
      return "Active";
    case "20":
    case "Depleted":
      return "Depleted";
    case "30":
    case "Expired":
      return "Expired";
    case "40":
    case "Suspended":
      return "Suspended";
    case "50":
    case "Cancelled":
      return "Cancelled";
    default:
      return "Inactive";
  }
}

export function localizeGiftCardTransactionType(
  host: object | undefined,
  transactionType: number | string | null | undefined,
  fallbackLabel?: string,
): string {
  const normalized = String(transactionType ?? "").trim().toLowerCase();
  const normalizedLabel = (fallbackLabel ?? "").trim().toLowerCase();
  const key = normalized || normalizedLabel;

  switch (key) {
    case "1":
    case "activation":
      return localizeTerm(host, "merchelloGiftCards_txActivation", "Activation");
    case "2":
    case "redemption":
      return localizeTerm(host, "merchelloGiftCards_txRedemption", "Redemption");
    case "3":
    case "reload":
      return localizeTerm(host, "merchelloGiftCards_txReload", "Reload");
    case "4":
    case "refund":
      return localizeTerm(host, "merchelloGiftCards_txRefund", "Refund");
    case "5":
    case "adjustment":
      return localizeTerm(host, "merchelloGiftCards_txAdjustment", "Adjustment");
    case "6":
    case "expiration":
      return localizeTerm(host, "merchelloGiftCards_txExpiration", "Expiration");
    case "7":
    case "transfer":
      return localizeTerm(host, "merchelloGiftCards_txTransfer", "Transfer");
    case "8":
    case "cancellation":
      return localizeTerm(host, "merchelloGiftCards_txCancellation", "Cancellation");
    default:
      return fallbackLabel || String(transactionType ?? "");
  }
}

export interface GiftCardTransactionDto {
  id: string;
  giftCardId: string;
  transactionType: number | string;
  transactionTypeLabel?: string;
  amount: number;
  balanceAfter: number;
  invoiceId?: string | null;
  paymentId?: string | null;
  returnId?: string | null;
  description?: string | null;
  transactionReference?: string | null;
  performedBy?: string | null;
  dateCreated: string;
}

export interface GiftCardListItemDto {
  id: string;
  /** The full code. Only present in the answer that issued the card. */
  code?: string | null;
  maskedCode: string;
  cardType: GiftCardType;
  status: GiftCardStatus;
  statusLabel: string;
  statusCssClass: string;
  initialBalance: number;
  currentBalance: number;
  currencyCode: string;
  isReloadable: boolean;
  hasPin: boolean;
  recipientEmail?: string | null;
  recipientName?: string | null;
  batchNumber?: string | null;
  activationDate?: string | null;
  expirationDate?: string | null;
  dateCreated: string;
}

export interface GiftCardDetailDto extends GiftCardListItemDto {
  purchasedByCustomerId?: string | null;
  issuedToCustomerId?: string | null;
  personalMessage?: string | null;
  sourceInvoiceId?: string | null;
  sourceLineItemId?: string | null;
  physicalCardNumber?: string | null;
  dateUpdated?: string;
  generatedPin?: string | null;
  transactions: GiftCardTransactionDto[];
}

export interface GiftCardCodeDto {
  code: string;
  physicalCardNumber?: string | null;
}

export interface GiftCardQueryDto {
  status?: number | string;
  cardType?: number | string;
  search?: string;
  batchNumber?: string;
  customerId?: string;
  page?: number;
  pageSize?: number;
}

export interface GiftCardPageDto {
  items: GiftCardListItemDto[];
  pageIndex: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage?: boolean;
  hasNextPage?: boolean;
}

export interface CreateGiftCardDto {
  initialBalance: number;
  currencyCode?: string | null;
  cardType?: GiftCardType;
  isReloadable?: boolean;
  activateImmediately?: boolean;
  generatePin?: boolean;
  issuedToCustomerId?: string | null;
  recipientEmail?: string | null;
  recipientName?: string | null;
  personalMessage?: string | null;
  expirationDate?: string | null;
  codePrefix?: string | null;
}

export interface BulkGenerateGiftCardsDto {
  count: number;
  initialBalance: number;
  currencyCode?: string | null;
  cardType?: GiftCardType;
  isReloadable?: boolean;
  activateImmediately?: boolean;
  generatePin?: boolean;
  batchNumber?: string | null;
  codePrefix?: string | null;
  expirationDate?: string | null;
}

export interface BulkGenerateGiftCardsResultDto {
  batchNumber: string;
  generatedCount: number;
  giftCards: GiftCardDetailDto[];
}

/** A gift card that was bought and paid for, was not issued by itself, and can be issued by staff. */
export interface WaitingGiftCardDto {
  lineItemId: string;
  issuanceIndex: number;
  name?: string | null;
  amount: number;
  currencyCode: string;
  /** The refund that may have been for this card. Empty when the card could not be saved. */
  unclearRefundAmount?: number | null;
}

export interface IssueWaitingGiftCardDto {
  lineItemId: string;
  issuanceIndex: number;
}

export interface ReloadGiftCardDto {
  amount: number;
  description?: string | null;
}

export interface AdjustGiftCardBalanceDto {
  deltaAmount: number;
  reason: string;
}
