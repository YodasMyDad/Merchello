import { describe, expect, it, vi } from "vitest";
import { manifests as aiManifests } from "@ai/manifest.js";
import { UAI_ENTITY_ADAPTER_EXTENSION_TYPE } from "@ai/types/uai-entity-adapter.types.js";
import { MerchelloProductAiEntityAdapter } from "@ai/adapters/product-entity.adapter.js";
import { MerchelloOrderAiEntityAdapter } from "@ai/adapters/order-entity.adapter.js";
import { MerchelloCustomerAiEntityAdapter } from "@ai/adapters/customer-entity.adapter.js";
import { MerchelloDiscountAiEntityAdapter } from "@ai/adapters/discount-entity.adapter.js";
import { MerchelloEmailAiEntityAdapter } from "@ai/adapters/email-entity.adapter.js";
import { MerchelloUpsellAiEntityAdapter } from "@ai/adapters/upsell-entity.adapter.js";
import { MerchelloReturnAiEntityAdapter } from "@ai/adapters/return-entity.adapter.js";
import { MerchelloSubscriptionAiEntityAdapter } from "@ai/adapters/subscription-entity.adapter.js";
import enLocalization from "@localization/en.js";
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

describe("Umbraco.AI frontend manifests and localization", () => {
  it("registers all 8 uaiEntityAdapter manifests with unique aliases", () => {
    expect(aiManifests).toHaveLength(8);

    const aliases = new Set(aiManifests.map((m) => m.alias));
    expect(aliases.size).toBe(8);

    for (const manifest of aiManifests) {
      expect(manifest.type).toBe(UAI_ENTITY_ADAPTER_EXTENSION_TYPE);
      expect(typeof manifest.api).toBe("function");
    }

    const entityTypes = aiManifests.map((m) => m.forEntityType);
    expect(entityTypes).toEqual([
      MERCHELLO_PRODUCTS_ENTITY_TYPE,
      MERCHELLO_ORDERS_ENTITY_TYPE,
      MERCHELLO_RETURNS_ENTITY_TYPE,
      MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
      MERCHELLO_CUSTOMERS_ENTITY_TYPE,
      MERCHELLO_DISCOUNTS_ENTITY_TYPE,
      MERCHELLO_EMAILS_ENTITY_TYPE,
      MERCHELLO_UPSELLS_ENTITY_TYPE,
    ]);
    expect(MerchelloReturnAiEntityAdapter).toBeDefined();
    expect(MerchelloSubscriptionAiEntityAdapter).toBeDefined();
  });

  it("provides Umbraco.AI camelCase tool scope localization keys for all 7 Merchello scopes", () => {
    const scopeSection = (enLocalization as Record<string, Record<string, string>>).uaiToolScope;
    expect(scopeSection).toBeDefined();

    // Umbraco.AI converts kebab-case scope IDs (e.g. "merchello-catalog-read") to camelCase
    const camelCaseScopeKeys = [
      "merchelloCatalogRead",
      "merchelloOrdersRead",
      "merchelloCustomersRead",
      "merchelloAnalyticsRead",
      "merchelloDiscountsRead",
      "merchelloSetupRead",
      "merchelloSetupStage",
    ];

    for (const key of camelCaseScopeKeys) {
      expect(scopeSection[`${key}Label`]).toBeTruthy();
      expect(scopeSection[`${key}Description`]).toBeTruthy();
    }

    // Ensure no legacy kebab-case keys remain
    for (const key of Object.keys(scopeSection)) {
      expect(key).not.toContain("-");
    }
  });
});

describe("MerchelloProductAiEntityAdapter", () => {
  it("handles only active product workspaces (not list views or other entities)", () => {
    const adapter = new MerchelloProductAiEntityAdapter();

    expect(adapter.canHandle({
      getEntityType: () => MERCHELLO_PRODUCTS_ENTITY_TYPE,
      hasActiveProduct: () => true,
    })).toBe(true);

    expect(adapter.canHandle({
      getEntityType: () => MERCHELLO_PRODUCTS_ENTITY_TYPE,
      hasActiveProduct: () => false,
    })).toBe(false);

    expect(adapter.canHandle({
      getEntityType: () => MERCHELLO_ORDERS_ENTITY_TYPE,
      hasActiveProduct: () => true,
    })).toBe(false);
  });

  it("serializes TipTap description markup, SEO, single-variant fields, Element Type properties, options, and variants", async () => {
    const adapter = new MerchelloProductAiEntityAdapter();
    const ctx = {
      getEntityType: () => MERCHELLO_PRODUCTS_ENTITY_TYPE,
      getUnique: () => "prod-123",
      getIsNew: () => false,
      getName: () => "Mesh Office Chair",
      hasActiveProduct: () => true,
      getData: () => ({
        id: "prod-123",
        rootName: "Mesh Office Chair",
        description: JSON.stringify({ markup: "<p>Ergonomic lumbar support</p>", blocks: {} }),
        rootUrl: "mesh-office-chair",
        pageTitle: "Mesh Office Chair | Store",
        metaDescription: "Breathable ergonomic chair.",
        canonicalUrl: "",
        noIndex: false,
        shoppingFeedBrand: "Merchello",
        shoppingFeedCondition: "new",
        googleShoppingFeedCategory: "Furniture > Chairs",
        isDigitalProduct: false,
        productTypeName: "Furniture",
        taxGroupName: "Standard VAT",
        aggregateStockStatus: "InStock",
        elementTypeAlias: "furnitureDetails",
        productOptions: [
          {
            name: "Gift Wrap",
            alias: "giftWrap",
            isVariant: false,
            isMultiSelect: false,
            values: [{ name: "Premium Wrap", priceAdjustment: 5, skuSuffix: "GW" }],
          },
        ],
        variants: [
          {
            id: "var-1",
            name: "Default",
            sku: "CHAIR-001",
            price: 249.99,
            onSale: false,
            previousPrice: null,
            availableForPurchase: true,
            totalStock: 12,
            totalReservedStock: 2,
            stockStatus: "InStock",
            default: true,
          },
        ],
      }),
      getElementType: () => ({
        alias: "furnitureDetails",
        name: "Furniture Details",
        properties: [
          {
            alias: "material",
            name: "Material",
            propertyEditorUiAlias: "Umb.PropertyEditorUi.TextBox",
          },
        ],
      }),
      getElementPropertyValues: () => ({ material: "Recycled Mesh" }),
    };

    const serialized = await adapter.serializeForLlm(ctx);

    expect(serialized.entityType).toBe(MERCHELLO_PRODUCTS_ENTITY_TYPE);
    expect(serialized.unique).toBe("prod-123");
    expect(serialized.name).toBe("Mesh Office Chair");

    const data = serialized.data as Record<string, unknown>;
    expect(data.contentType).toBe("furnitureDetails");

    const properties = data.properties as Array<{ alias: string; value: unknown }>;
    expect(properties.find((p) => p.alias === "description")?.value).toBe("<p>Ergonomic lumbar support</p>");
    expect(properties.find((p) => p.alias === "sku")?.value).toBe("CHAIR-001");
    expect(properties.find((p) => p.alias === "price")?.value).toBe(249.99);
    expect(properties.find((p) => p.alias === "material")?.value).toBe("Recycled Mesh");
  });

  it("delegates staged edits and save to workspace handlers", async () => {
    const adapter = new MerchelloProductAiEntityAdapter();
    const applyFieldChange = vi.fn().mockResolvedValue({ success: true });
    const requestSubmit = vi.fn().mockResolvedValue(undefined);
    const ctx = { applyFieldChange, requestSubmit };

    const editResult = await adapter.applyValueChange(ctx, {
      path: "metaDescription",
      value: "Updated SEO copy",
    });
    expect(editResult).toEqual({ success: true });
    expect(applyFieldChange).toHaveBeenCalledWith("metaDescription", "Updated SEO copy");

    const saveResult = await adapter.save(ctx);
    expect(saveResult).toEqual({ success: true });
    expect(requestSubmit).toHaveBeenCalledOnce();

    const failingSave = await adapter.save({
      requestSubmit: vi.fn().mockRejectedValue(new Error("Validation failed")),
    });
    expect(failingSave).toEqual({ success: false, error: "Validation failed" });
  });
});

describe("MerchelloOrder, Customer, Discount, Email, and Upsell AI adapters", () => {
  it("serializes active order context cleanly without payment secrets", async () => {
    const adapter = new MerchelloOrderAiEntityAdapter();
    const ctx = {
      getEntityType: () => MERCHELLO_ORDERS_ENTITY_TYPE,
      getUnique: () => "inv-1",
      getName: () => "INV-0001",
      hasActiveOrder: () => true,
      getData: () => ({
        id: "inv-1",
        invoiceNumber: "INV-0001",
        purchaseOrder: "PO-999",
        currencyCode: "GBP",
        paymentStatusDisplay: "Paid",
        total: 120,
        amountPaid: 120,
        totalRefunded: 20,
        creditDue: 0,
        dueDate: "2026-05-01T00:00:00Z",
        isOverdue: false,
        creditLimitExceeded: false,
        billingAddress: { name: "Grace Hopper", country: "United Kingdom" },
        shippingAddress: { name: "Grace Hopper", country: "United Kingdom" },
        orders: [
          {
            id: "ord-1",
            warehouseName: "London Hub",
            fulfilmentProviderName: "ShipBob",
            status: "Shipped",
            statusLabel: "Shipped",
            customOrderStatusAlias: "awaiting-engraving",
            customOrderStatusName: "Awaiting Engraving",
            shippingCost: 10,
            deliveryMethod: "Express",
            lineItems: [
              {
                name: "Desk Lamp",
                productRootName: "Desk Lamp",
                sku: "LAMP-1",
                quantity: 2,
                amount: 55,
                calculatedTotal: 110,
                lineItemType: "Product",
                selectedOptions: [{ optionName: "Finish", valueName: "Brass" }],
                childLineItems: [{ name: "Gift Wrap", sku: "GW-1", quantity: 1, amount: 5 }],
              },
            ],
            shipments: [{ id: "ship-1" }],
          },
        ],
        notes: [],
      }),
    };

    expect(adapter.canHandle(ctx)).toBe(true);
    const serialized = await adapter.serializeForLlm(ctx);
    const data = serialized.data as Record<string, unknown>;
    expect(data.invoiceNumber).toBe("INV-0001");
    expect(data.purchaseOrder).toBe("PO-999");
    expect(data.amountPaid).toBe(120);
    expect(data.totalRefunded).toBe(20);
    expect(data.customerName).toBe("Grace Hopper");
    const orders = data.orders as Array<Record<string, unknown>>;
    expect(orders.length).toBe(1);
    expect(orders[0].warehouseName).toBe("London Hub");
    expect(orders[0].fulfilmentProviderName).toBe("ShipBob");
    expect(orders[0].customOrderStatusAlias).toBe("awaiting-engraving");
    expect(orders[0].customOrderStatusName).toBe("Awaiting Engraving");

    const unloadedSerialized = await adapter.serializeForLlm({
      getEntityType: () => MERCHELLO_ORDERS_ENTITY_TYPE,
      getUnique: () => "inv-loading",
      getName: () => "Order",
      hasActiveOrder: () => true,
      getData: () => undefined,
    });
    expect((unloadedSerialized.data as Record<string, unknown>).isLoaded).toBe(false);
  });

  it("handles and serializes customer segment, discount, email, and upsell workspaces", async () => {
    const customerAdapter = new MerchelloCustomerAiEntityAdapter();
    const customerCtx = {
      getEntityType: () => MERCHELLO_CUSTOMERS_ENTITY_TYPE,
      getUnique: () => "seg-1",
      getIsNew: () => false,
      getName: () => "VIP Buyers",
      hasActiveSegment: () => true,
      getData: () => ({ id: "seg-1", name: "VIP Buyers", description: "High LTV customers", memberCount: 42 }),
    };
    expect(customerAdapter.canHandle(customerCtx)).toBe(true);
    expect((await customerAdapter.serializeForLlm(customerCtx)).name).toBe("VIP Buyers");

    const customerDetailCtx = {
      getEntityType: () => MERCHELLO_CUSTOMERS_ENTITY_TYPE,
      getUnique: () => "cust-42",
      getIsNew: () => false,
      getName: () => "Ada Lovelace",
      hasActiveCustomer: () => true,
      hasActiveSegment: () => false,
      getCustomerData: () => ({
        id: "cust-42",
        email: "ada@example.com",
        firstName: "Ada",
        lastName: "Lovelace",
        orderCount: 4,
        totalSpend: 520,
        averageOrderValue: 130,
        currencyCode: "GBP",
        tags: ["VIP"],
        isFlagged: false,
        acceptsMarketing: true,
        taxExempt: false,
        hasAccountTerms: true,
        paymentTermsDays: 30,
        totalStoreCreditBalance: 25,
        totalGiftCardBalance: 50,
        segments: [{ id: "seg-1", name: "VIP Buyers", segmentType: "Automated" }],
        addresses: [],
        savedPaymentMethods: [],
        subscriptions: [],
        abandonedCheckouts: [],
      }),
    };
    expect(customerAdapter.canHandle(customerDetailCtx)).toBe(true);
    const serializedCustomer = await customerAdapter.serializeForLlm(customerDetailCtx);
    expect(serializedCustomer.unique).toBe("cust-42");
    expect(serializedCustomer.name).toBe("Ada Lovelace");
    expect((serializedCustomer.data as Record<string, unknown>).totalSpend).toBe(520);
    expect((serializedCustomer.data as Record<string, unknown>).tags).toEqual(["VIP"]);

    const discountAdapter = new MerchelloDiscountAiEntityAdapter();
    const discountApply = vi.fn().mockResolvedValue({ success: true });
    const discountSave = vi.fn().mockResolvedValue(undefined);
    const discountCtx = {
      getEntityType: () => MERCHELLO_DISCOUNTS_ENTITY_TYPE,
      getUnique: () => "disc-1",
      getIsNew: () => false,
      getName: () => "Summer 15",
      hasActiveDiscount: () => true,
      getData: () => ({ id: "disc-1", name: "Summer 15", code: "SUMMER15", value: 15 }),
      applyFieldChange: discountApply,
      requestSubmit: discountSave,
    };
    expect(discountAdapter.canHandle(discountCtx)).toBe(true);
    expect((await discountAdapter.serializeForLlm(discountCtx)).unique).toBe("disc-1");
    expect(await discountAdapter.applyValueChange(discountCtx, { path: "code", value: "SAVE15" })).toEqual({ success: true });
    expect(await discountAdapter.save(discountCtx)).toEqual({ success: true });

    const emailAdapter = new MerchelloEmailAiEntityAdapter();
    const emailCtx = {
      getEntityType: () => MERCHELLO_EMAILS_ENTITY_TYPE,
      getUnique: () => "email-1",
      getIsNew: () => false,
      getName: () => "Order Confirmed",
      hasActiveEmail: () => true,
      getData: () => ({
        id: "email-1",
        name: "Order Confirmed",
        subjectExpression: "Thanks {{invoice.invoiceNumber}}",
        replyToExpression: "support@example.com",
        ccExpression: "ops@example.com",
        bccExpression: "archive@example.com",
        attachmentAliases: ["invoice-pdf"],
      }),
      applyFieldChange: vi.fn().mockResolvedValue({ success: true }),
      requestSubmit: vi.fn().mockResolvedValue(undefined),
    };
    expect(emailAdapter.canHandle(emailCtx)).toBe(true);
    const emailSerialized = await emailAdapter.serializeForLlm(emailCtx);
    expect(emailSerialized.unique).toBe("email-1");
    const emailData = emailSerialized.data as Record<string, unknown>;
    expect(emailData.attachmentAliases).toEqual(["invoice-pdf"]);
    const emailProps = emailData.properties as Array<{ alias: string; value: unknown }>;
    expect(emailProps.find((p) => p.alias === "replyToExpression")?.value).toBe("support@example.com");
    expect(emailProps.find((p) => p.alias === "ccExpression")?.value).toBe("ops@example.com");
    expect(emailProps.find((p) => p.alias === "bccExpression")?.value).toBe("archive@example.com");
    expect(await emailAdapter.applyValueChange(emailCtx, { path: "subjectExpression", value: "Your order is confirmed" })).toEqual({ success: true });

    const upsellAdapter = new MerchelloUpsellAiEntityAdapter();
    const upsellCtx = {
      getEntityType: () => MERCHELLO_UPSELLS_ENTITY_TYPE,
      getUnique: () => "upsell-1",
      getIsNew: () => false,
      getName: () => "Checkout Add-On",
      hasActiveUpsell: () => true,
      getData: () => ({ id: "upsell-1", name: "Checkout Add-On", heading: "Complete the set" }),
      applyFieldChange: vi.fn().mockResolvedValue({ success: true }),
      requestSubmit: vi.fn().mockResolvedValue(undefined),
    };
    expect(upsellAdapter.canHandle(upsellCtx)).toBe(true);
    expect((await upsellAdapter.serializeForLlm(upsellCtx)).unique).toBe("upsell-1");
    expect(await upsellAdapter.save(upsellCtx)).toEqual({ success: true });
  });
});
