import type { AddressDto } from "@shared/types/index.js";

export interface WarehousePickupHoursEntryDto {
  /** Day of week (0 = Sunday .. 6 = Saturday) */
  dayOfWeek: number;
  isOpen: boolean;
  openTime?: string | null;
  closeTime?: string | null;
}

// Warehouse List DTO
export interface WarehouseListDto {
  id: string;
  name?: string;
  code?: string;
  supplierName?: string;
  supplierId?: string;
  serviceRegionCount: number;
  shippingOptionCount: number;
  allowLocalPickup?: boolean;
  addressSummary?: string;
  dateUpdated: string;
}

// Warehouse Detail DTO
export interface WarehouseDetailDto {
  id: string;
  name?: string;
  code?: string;
  supplierId?: string;
  supplierName?: string;
  /** Optional fulfilment provider override for this warehouse */
  fulfilmentProviderConfigurationId?: string;
  /** Display name of the fulfilment provider override (if set) */
  fulfilmentProviderName?: string;
  address: AddressDto;
  serviceRegions: ServiceRegionDto[];
  shippingOptionCount: number;
  allowLocalPickup?: boolean;
  pickupInstructions?: string | null;
  expectedReadyTimeLabel?: string | null;
  pickupOperatingHours?: WarehousePickupHoursEntryDto[];
  dateCreated: string;
  dateUpdated: string;
}

// Service Region DTO
export interface ServiceRegionDto {
  id: string;
  countryCode: string;
  regionCode?: string;
  isExcluded: boolean;
  regionDisplay?: string;
}

// Create/Update DTOs
export interface CreateWarehouseDto {
  name: string;
  code?: string;
  supplierId?: string;
  /** Optional fulfilment provider override for this warehouse */
  fulfilmentProviderConfigurationId?: string;
  address?: AddressDto;
  allowLocalPickup?: boolean;
  pickupInstructions?: string | null;
  expectedReadyTimeLabel?: string | null;
  pickupOperatingHours?: WarehousePickupHoursEntryDto[];
}

export interface UpdateWarehouseDto {
  name?: string;
  code?: string;
  supplierId?: string;
  shouldClearSupplierId?: boolean;
  /** Optional fulfilment provider override for this warehouse */
  fulfilmentProviderConfigurationId?: string;
  /** If true, clears the fulfilment provider override */
  shouldClearFulfilmentProviderId?: boolean;
  address?: AddressDto;
  allowLocalPickup?: boolean;
  pickupInstructions?: string | null;
  expectedReadyTimeLabel?: string | null;
  pickupOperatingHours?: WarehousePickupHoursEntryDto[];
}

export interface CreateServiceRegionDto {
  countryCode: string;
  regionCode?: string;
  isExcluded: boolean;
}

export interface CreateServiceRegionsBatchDto {
  countryCodes: string[];
  regionCode?: string;
  isExcluded: boolean;
  updateExisting: boolean;
}

export interface ServiceRegionsBatchResultDto {
  createdCount: number;
  updatedCount: number;
  skippedCount: number;
  regions: ServiceRegionDto[];
}

// Supplier DTO (used when selecting supplier for warehouses)
export interface SupplierDto {
  id: string;
  name: string;
  code?: string;
}

// NOTE: CreateSupplierDto is now in @suppliers/types.ts

// Locality DTOs (from backend ILocalityCatalog)
export interface CountryInfo {
  code: string;
  name: string;
}

export interface SubdivisionInfo {
  countryCode: string;
  regionCode: string;
  name: string;
}

import type { StockStatus } from "@products/types/product.types.js";

// Warehouse Shipping Options DTOs
export interface WarehouseShippingOptionsResultDto {
  canShipToDestination: boolean;
  message?: string | null;
  availableOptions: WarehouseShippingOptionDto[];
}

export interface WarehouseShippingOptionDto {
  id: string;
  name: string;
  providerKey: string;
  serviceType?: string | null;
  daysFrom: number;
  daysTo: number;
  isNextDay: boolean;
  estimatedCost?: number | null;
  isEstimate: boolean;
  deliveryTimeDescription: string;
}

// Product Fulfillment Options DTOs
export interface ProductFulfillmentOptionsDto {
  /** Whether this product can be added to the order - consolidated backend decision */
  canAddToOrder: boolean;
  /** The warehouse that can fulfill this product (null if none available) */
  fulfillingWarehouse: FulfillmentWarehouseDto | null;
  /** Reason why the product cannot be added (null if canAddToOrder is true) */
  blockedReason: string | null;
  /** Whether stock is tracked and available */
  hasAvailableStock: boolean;
  /** Total available stock across all eligible warehouses */
  availableStock: number;
  /**
   * Aggregate stock status across all warehouses (InStock/LowStock/OutOfStock/Untracked).
   * Calculated by backend - frontend should use this instead of deriving from warehouse data.
   */
  aggregateStockStatus: StockStatus;
  /** Display label for aggregate stock status (backend source of truth) */
  aggregateStockStatusLabel: string;
  /** CSS class for aggregate stock status badge (backend source of truth) */
  aggregateStockStatusCssClass: string;
}

export interface FulfillmentWarehouseDto {
  /** Warehouse ID */
  id: string;
  /** Warehouse display name */
  name: string;
  /** Available stock at this warehouse */
  availableStock: number;
}

// Warehouse Products DTOs - now using centralized ProductListItemDto and ProductPageDto from @products/types
// The ProductListItemDto has an optional priorityOrder field that's populated when querying by warehouse

export interface AddProductsToWarehouseDto {
  productRootIds: string[];
}

export interface RemoveProductsFromWarehouseDto {
  productRootIds: string[];
}

// Warehouse Stock & Inventory Movement Ledger DTOs
export enum InventoryMovementType {
  ManualSet = 0,
  ManualAdjustment = 10,
  Reserved = 20,
  ReservationReleased = 30,
  Allocated = 40,
  AllocationReversed = 50,
  AllocationRestoredToReservation = 60,
  TransferOut = 70,
  TransferIn = 80,
  FulfilmentSync = 90,
}

export interface WarehouseInventoryItemDto {
  productId: string;
  productRootId: string;
  warehouseId?: string;
  warehouseName?: string | null;
  productName?: string | null;
  sku?: string | null;
  stock: number;
  reservedStock: number;
  availableStock: number;
  trackStock: boolean;
  reorderPoint?: number | null;
  reorderQuantity?: number | null;
  isLowStock: boolean;
  allowBackorder?: boolean;
  backorderLimit?: number | null;
  backorderedQuantity?: number;
  isPreOrder?: boolean;
  expectedReleaseDateUtc?: string | null;
  stockStatus?: string;
  stockStatusLabel?: string;
  stockStatusCssClass?: string;
}

export interface CrossLocationInventoryParams {
  warehouseId?: string;
  search?: string;
  stockStatus?: "all" | "in-stock" | "low-stock" | "out-of-stock" | "backorder-open" | "backordered" | "untracked";
  lowStockOnly?: boolean;
  page?: number;
  pageSize?: number;
}

export interface WarehouseInventoryPageDto {
  items: WarehouseInventoryItemDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

export interface InventoryMovementDto {
  id: string;
  productId: string;
  productRootId?: string | null;
  productName?: string | null;
  sku?: string | null;
  warehouseId: string;
  warehouseName?: string | null;
  movementType: InventoryMovementType;
  movementTypeLabel: string;
  quantityDelta: number;
  reservedDelta: number;
  stockBefore: number;
  stockAfter: number;
  reservedBefore: number;
  reservedAfter: number;
  reason?: string | null;
  referenceId?: string | null;
  referenceType?: string | null;
  actorName?: string | null;
  dateCreatedUtc: string;
}

export interface InventoryMovementPageDto {
  items: InventoryMovementDto[];
  page: number;
  pageSize: number;
  totalItems: number;
  totalPages: number;
}

export interface SetWarehouseStockDto {
  productId: string;
  stock: number;
  reorderPoint?: number | null;
  reorderQuantity?: number | null;
  reason?: string | null;
}

export interface AdjustWarehouseStockDto {
  productId: string;
  adjustment: number;
  reason?: string | null;
}

export interface TransferWarehouseStockDto {
  productId: string;
  fromWarehouseId: string;
  toWarehouseId: string;
  quantity: number;
  reason?: string | null;
}
