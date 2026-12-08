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
export type GiftCardType = 0 | 10 | 20 | "Digital" | "Physical" | "StoreCredit";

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
  code: string;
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

export interface ReloadGiftCardDto {
  amount: number;
  description?: string | null;
}

export interface AdjustGiftCardBalanceDto {
  deltaAmount: number;
  reason: string;
}
