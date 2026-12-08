export type GiftCardStatus = "Inactive" | "Active" | "Depleted" | "Expired" | "Suspended" | "Cancelled";
export type GiftCardType = "Digital" | "Physical" | "StoreCredit";

export interface GiftCardTransactionDto {
  id: string;
  giftCardId: string;
  transactionType: string;
  amount: number;
  formattedAmount: string;
  balanceAfter: number;
  formattedBalanceAfter: string;
  invoiceId?: string | null;
  paymentId?: string | null;
  description?: string | null;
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
  formattedInitialBalance: string;
  formattedCurrentBalance: string;
  currencyCode: string;
  isReloadable: boolean;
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
  physicalCardNumber?: string | null;
  hasPin: boolean;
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
  generatePins?: boolean;
  batchNumber?: string | null;
  codePrefix?: string | null;
  expirationDate?: string | null;
}

export interface ReloadGiftCardDto {
  amount: number;
  description?: string | null;
}

export interface AdjustGiftCardBalanceDto {
  amount: number;
  reason: string;
}
