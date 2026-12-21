import { manifests as entrypoints } from "@entrypoints/manifest.js";
import { manifests as localization } from "@localization/manifest.js";
import { manifests as markets } from "@markets/manifest.js";
import { manifests as mcp } from "@mcp/manifest.js";
import { manifests as ai } from "@ai/manifest.js";
import { manifests as automate } from "@automate/manifest.js";
import { manifests as section } from "@section/manifest.js";
import { manifests as tree } from "@tree/manifest.js";
import { manifests as orders } from "@orders/manifest.js";
import { manifests as returns } from "@returns/manifest.js";
import { manifests as outstanding } from "@outstanding/manifest.js";
import { manifests as abandonedCheckouts } from "@abandoned-checkouts/manifest.js";
import { manifests as products } from "@products/manifest.js";
import { manifests as inventory } from "@inventory/manifest.js";
import { manifests as customers } from "@customers/manifest.js";
import { manifests as collections } from "@collections/manifest.js";
import { manifests as filters } from "@filters/manifest.js";
import { manifests as productTypes } from "@product-types/manifest.js";
import { manifests as productFeed } from "@product-feed/manifest.js";
import { manifests as productImportExport } from "@product-import-export/manifest.js";
import { manifests as providers } from "@providers/manifest.js";
import { manifests as developer } from "@developer/manifest.js";
import { manifests as reviews } from "@reviews/manifest.js";
import { manifests as search } from "@search/manifest.js";
import { manifests as analytics } from "@analytics/manifest.js";
import { manifests as discounts } from "@discounts/manifest.js";
import { manifests as draftOrders } from "@draft-orders/manifest.js";
import { manifests as giftCards } from "@gift-cards/manifest.js";
import { manifests as email } from "@email/manifest.js";
import { manifests as webhooks } from "@webhooks/manifest.js";
import { manifests as apiKeys } from "@api-keys/manifest.js";
import { manifests as auditTrail } from "@audit-trail/manifest.js";
import { manifests as notifications } from "@notifications/manifest.js";
import { manifests as tax } from "@tax/manifest.js";
import { manifests as suppliers } from "@suppliers/manifest.js";
import { manifests as warehouses } from "@warehouses/manifest.js";
import { manifests as shipping } from "@shipping/manifest.js";
import { manifests as paymentProviders } from "@payment-providers/manifest.js";
import { manifests as permissions } from "@permissions/manifest.js";
import { manifests as fulfilmentProviders } from "@fulfilment-providers/manifest.js";
import { manifests as healthChecks } from "@health-checks/manifest.js";
import { manifests as exchangeRateProviders } from "@exchange-rate-providers/manifest.js";
import { manifests as addressLookupProviders } from "@address-lookup-providers/manifest.js";
import { manifests as upsells } from "@upsells/manifest.js";
import { manifests as settings } from "@settings/manifest.js";
import { manifests as setup } from "@setup/manifest.js";
import { manifests as stores } from "@stores/manifest.js";
import { manifests as subscriptions } from "@subscriptions/manifest.js";
import { manifests as productPicker } from "@shared/product-picker/manifest.js";
import { manifests as collectionPickerPropertyEditor } from "@property-editors/collection-picker/manifest.js";
import { manifests as productTypePickerPropertyEditor } from "@property-editors/product-type-picker/manifest.js";
import { manifests as filterGroupPickerPropertyEditor } from "@property-editors/filter-group-picker/manifest.js";
import { manifests as filterValuePickerPropertyEditor } from "@property-editors/filter-value-picker/manifest.js";
import { manifests as productPickerPropertyEditor } from "@property-editors/product-picker/manifest.js";
import { manifests as googleShoppingCategoryPickerPropertyEditor } from "@property-editors/google-shopping-category-picker/manifest.js";
import { manifests as dropdownLayoutPropertyContext } from "@property-editors/dropdown-layout/manifest.js";

// Job of the bundle is to collate all the manifests from different parts of the extension and load other manifests
// We load this bundle from umbraco-package.json
export const manifests: Array<UmbExtensionManifest> = [
  ...entrypoints,
  ...localization,
  ...markets,
  ...mcp,
  ...ai,
  ...automate,
  ...section,
  ...tree,
  ...orders,
  ...returns,
  ...outstanding,
  ...abandonedCheckouts,
  ...products,
  ...inventory,
  ...customers,
  ...collections,
  ...filters,
  ...productTypes,
  ...productFeed,
  ...productImportExport,
  ...providers,
  ...developer,
  ...reviews,
  ...search,
  ...analytics,
  ...discounts,
  ...draftOrders,
  ...giftCards,
  ...email,
  ...webhooks,
  ...apiKeys,
  ...auditTrail,
  ...notifications,
  ...tax,
  ...suppliers,
  ...warehouses,
  ...shipping,
  ...paymentProviders,
  ...permissions,
  ...fulfilmentProviders,
  ...healthChecks,
  ...exchangeRateProviders,
  ...addressLookupProviders,
  ...upsells,
  ...settings,
  ...setup,
  ...stores,
  ...subscriptions,
  ...productPicker,
  ...collectionPickerPropertyEditor,
  ...productTypePickerPropertyEditor,
  ...filterGroupPickerPropertyEditor,
  ...filterValuePickerPropertyEditor,
  ...productPickerPropertyEditor,
  ...googleShoppingCategoryPickerPropertyEditor,
  ...dropdownLayoutPropertyContext,
];

export * from "@extensions/index.js";
