// Customer address DTO
export interface CustomerAddressDto {
  id: string;
  customerId: string;
  label: string | null;
  addressType: number;
  addressTypeLabel: string;
  isDefault: boolean;
  name: string | null;
  company: string | null;
  addressOne: string | null;
  addressTwo: string | null;
  townCity: string | null;
  countyState: string | null;
  countyStateCode: string | null;
  postalCode: string | null;
  country: string | null;
  countryCode: string | null;
  phone: string | null;
  dateCreated: string;
  dateUpdated: string;
}

// Customer list item DTO
export interface CustomerListItemDto {
  id: string;
  email: string;
  firstName: string | null;
  lastName: string | null;
  phone: string | null;
  notes: string | null;
  taxExempt: boolean;
  taxExemptionNumber: string | null;
  memberKey: string | null;
  dateCreated: string;
  orderCount: number;
  tags: string[];
  isFlagged: boolean;
  acceptsMarketing: boolean;
  /** Whether this customer can order on account with payment terms */
  hasAccountTerms: boolean;
  /** Payment terms in days (e.g., 30 for Net 30) */
  paymentTermsDays: number | null;
  /** Optional credit limit for the customer */
  creditLimit: number | null;
}

// Paginated response for customer list
export interface CustomerPageDto {
  items: CustomerListItemDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

// Query parameters for customer list
export interface CustomerListParams {
  search?: string;
  page?: number;
  pageSize?: number;
}

// Update customer DTO
export interface UpdateCustomerDto {
  email?: string | null;
  firstName?: string | null;
  lastName?: string | null;
  phone?: string | null;
  notes?: string | null;
  taxExempt?: boolean;
  taxExemptionNumber?: string | null;
  clearTaxExemptionNumber?: boolean;
  memberKey?: string | null;
  clearMemberKey?: boolean;
  tags?: string[];
  isFlagged?: boolean;
  acceptsMarketing?: boolean;
  /** Whether this customer can order on account with payment terms */
  hasAccountTerms?: boolean;
  /** Payment terms in days (e.g., 30 for Net 30) */
  paymentTermsDays?: number | null;
  /** When true, clears the PaymentTermsDays */
  clearPaymentTermsDays?: boolean;
  /** Credit limit for the customer */
  creditLimit?: number | null;
  /** When true, clears the CreditLimit */
  clearCreditLimit?: boolean;
}
