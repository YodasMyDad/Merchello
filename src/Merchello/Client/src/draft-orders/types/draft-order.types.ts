import type { AddressDto } from "@orders/types/order.types.js";

export type DraftOrderStatus = "Open" | "LinkSent" | "Completed" | "Expired" | "Cancelled";

export interface DraftOrderLineItemDto {
  id: string;
  productId?: string | null;
  warehouseId?: string | null;
  sku?: string | null;
  name: string;
  quantity: number;
  unitPrice: number;
  cost: number;
  isTaxable: boolean;
  taxGroupId?: string | null;
  taxRate: number;
  lineItemType: number | string;
  lineTotal: number;
}

export interface DraftOrderListItemDto {
  id: string;
  draftNumber: string;
  status: DraftOrderStatus;
  statusLabel: string;
  statusCssClass: string;
  customerId?: string | null;
  customerName?: string | null;
  customerEmail?: string | null;
  currencyCode: string;
  currencySymbol: string;
  total: number;
  formattedTotal: string;
  itemCount: number;
  reserveInventory: boolean;
  paymentLinkExpiresAtUtc?: string | null;
  convertedInvoiceId?: string | null;
  dateCreated: string;
  dateUpdated: string;
}

export interface DraftTaxEstimateDto {
  message: string;
  rates?: string | null;
}

export interface DraftOrderDetailDto extends DraftOrderListItemDto {
  billingAddress?: AddressDto | null;
  shippingAddress?: AddressDto | null;
  shippingSameAsBilling: boolean;
  taxExempt: boolean;
  selectedShippingOptionId?: string | null;
  shippingName?: string | null;
  shippingAmount: number;
  discountAmount: number;
  discountDescription?: string | null;
  subTotal: number;
  tax: number;
  taxEstimate?: DraftTaxEstimateDto | null;
  reserveInventoryUntilUtc?: string | null;
  paymentLinkToken?: string | null;
  paymentLinkUrl?: string | null;
  paymentLinkLandingUrl?: string | null;
  purchaseOrder?: string | null;
  notes?: string | null;
  createdBy?: string | null;
  lineItems: DraftOrderLineItemDto[];
  warnings?: string[];
}

export interface DraftOrderPageDto {
  items: DraftOrderListItemDto[];
  pageIndex: number;
  totalItems: number;
  totalPages: number;
  hasPreviousPage?: boolean;
  hasNextPage?: boolean;
}

export interface CreateDraftOrderLineItemDto {
  id?: string | null;
  productId?: string | null;
  warehouseId?: string | null;
  sku?: string | null;
  name: string;
  quantity: number;
  unitPrice: number;
  cost?: number;
  isTaxable?: boolean;
  taxGroupId?: string | null;
  taxRate?: number;
}

export interface CreateDraftOrderDto {
  customerId?: string | null;
  customerEmail?: string | null;
  billingAddress?: Partial<AddressDto> | null;
  shippingAddress?: Partial<AddressDto> | null;
  shippingSameAsBilling?: boolean;
  currencyCode?: string | null;
  taxExempt?: boolean;
  selectedShippingOptionId?: string | null;
  shippingName?: string | null;
  shippingAmount?: number;
  discountAmount?: number;
  discountDescription?: string | null;
  reserveInventory?: boolean;
  reserveInventoryMinutes?: number | null;
  purchaseOrder?: string | null;
  notes?: string | null;
  lineItems: CreateDraftOrderLineItemDto[];
}

export interface GenerateDraftPaymentLinkDto {
  expiryMinutes?: number;
  customLandingUrl?: string | null;
}

export interface DraftPaymentLinkResultDto {
  draftOrderId: string;
  token: string;
  paymentLinkUrl: string;
  expiresAtUtc?: string | null;
  warnings?: string[];
}

export interface ConvertDraftOrderResultDto {
  invoiceId: string;
  invoiceNumber: string;
  total: number;
  warnings?: string[];
}

export interface ConvertDraftOrderDto {
  markAsPaid?: boolean;
  paymentProviderAlias?: string | null;
}
