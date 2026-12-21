import {
  MERCHELLO_CUSTOMERS_ENTITY_TYPE,
  MERCHELLO_DISCOUNTS_ENTITY_TYPE,
  MERCHELLO_EMAILS_ENTITY_TYPE,
  MERCHELLO_ORDERS_ENTITY_TYPE,
  MERCHELLO_PRODUCTS_ENTITY_TYPE,
  MERCHELLO_RETURNS_ENTITY_TYPE,
  MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
  MERCHELLO_UPSELLS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";
import {
  UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
  type ManifestUaiEntityAdapter,
} from "@ai/types/uai-entity-adapter.types.js";

/**
 * Passive Umbraco.AI entity adapter registrations for Merchello workspaces.
 * Ignored when Umbraco.AI is not installed; discovered and lazy-loaded automatically
 * by Umbraco.AI's UaiEntityAdapterContext and Umbraco.AI.Prompt when installed.
 */
export const manifests: Array<ManifestUaiEntityAdapter> = [
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Product",
    name: "Merchello Product Entity Adapter",
    forEntityType: MERCHELLO_PRODUCTS_ENTITY_TYPE,
    api: () => import("@ai/adapters/product-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Order",
    name: "Merchello Order Entity Adapter",
    forEntityType: MERCHELLO_ORDERS_ENTITY_TYPE,
    api: () => import("@ai/adapters/order-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Return",
    name: "Merchello Return Entity Adapter",
    forEntityType: MERCHELLO_RETURNS_ENTITY_TYPE,
    api: () => import("@ai/adapters/return-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Subscription",
    name: "Merchello Subscription Entity Adapter",
    forEntityType: MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
    api: () => import("@ai/adapters/subscription-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Customer",
    name: "Merchello Customer Entity Adapter",
    forEntityType: MERCHELLO_CUSTOMERS_ENTITY_TYPE,
    api: () => import("@ai/adapters/customer-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Discount",
    name: "Merchello Discount Entity Adapter",
    forEntityType: MERCHELLO_DISCOUNTS_ENTITY_TYPE,
    api: () => import("@ai/adapters/discount-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Email",
    name: "Merchello Email Entity Adapter",
    forEntityType: MERCHELLO_EMAILS_ENTITY_TYPE,
    api: () => import("@ai/adapters/email-entity.adapter.js"),
  },
  {
    type: UAI_ENTITY_ADAPTER_EXTENSION_TYPE,
    alias: "Merchello.AI.EntityAdapter.Upsell",
    name: "Merchello Upsell Entity Adapter",
    forEntityType: MERCHELLO_UPSELLS_ENTITY_TYPE,
    api: () => import("@ai/adapters/upsell-entity.adapter.js"),
  },
];
