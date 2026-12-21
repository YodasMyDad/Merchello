import { beforeEach, describe, expect, it, vi } from "vitest";

const { getCommerceApiKeys, getCommerceApiKeyPermissions, rotateCommerceApiKey, revokeCommerceApiKey } = vi.hoisted(() => ({
  getCommerceApiKeys: vi.fn(),
  getCommerceApiKeyPermissions: vi.fn(),
  rotateCommerceApiKey: vi.fn(),
  revokeCommerceApiKey: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getCommerceApiKeys,
    getCommerceApiKeyPermissions,
    rotateCommerceApiKey,
    revokeCommerceApiKey,
    deleteCommerceApiKey: vi.fn().mockResolvedValue({}),
  },
}));

vi.mock("@api-keys/modals/api-key-modal.token.js", () => ({
  MERCHELLO_API_KEY_MODAL: Symbol("MERCHELLO_API_KEY_MODAL"),
}));

vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));

import { MerchelloApiKeysListElement } from "@api-keys/components/api-keys-list.element.js";
import type { CommerceApiKeyDto } from "@api-keys/types/api-keys.types.js";

function makeKey(overrides: Partial<CommerceApiKeyDto> = {}): CommerceApiKeyDto {
  return {
    id: "key-1",
    storeId: null,
    storeName: null,
    name: "ERP Order Sync",
    description: "Syncs orders nightly",
    keyPrefix: "mk_live_abcd1234",
    permissions: ["Merchello.Orders.Read"],
    rateLimitPerMinute: 120,
    allowedIpCidrs: [],
    expiresAtUtc: null,
    lastUsedAtUtc: null,
    isRevoked: false,
    revokedAtUtc: null,
    revokedByUserName: null,
    createdByUserName: "Admin",
    isActive: true,
    isExpired: false,
    statusLabel: "Active",
    statusCssClass: "badge-positive",
    dateCreatedUtc: "2026-12-19T00:00:00Z",
    dateUpdatedUtc: "2026-12-19T00:00:00Z",
    ...overrides,
  };
}

describe("api keys list element", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getCommerceApiKeys.mockResolvedValue({ data: { items: [], totalCount: 0 } });
    getCommerceApiKeyPermissions.mockResolvedValue({ data: [] });
  });

  it("filters API keys by status tab and search query", () => {
    const element = new MerchelloApiKeysListElement();
    const activeKey = makeKey({ id: "k1", name: "ERP Sync", keyPrefix: "mk_live_1111aaaa", isActive: true });
    const revokedKey = makeKey({
      id: "k2",
      name: "Old Warehouse",
      keyPrefix: "mk_live_2222bbbb",
      isActive: false,
      isRevoked: true,
      statusLabel: "Revoked",
      statusCssClass: "badge-danger",
    });

    (element as unknown as { _keys: CommerceApiKeyDto[] })._keys = [activeKey, revokedKey];

    (element as unknown as { _activeTab: string })._activeTab = "active";
    expect((element as unknown as { _getFilteredKeys(): CommerceApiKeyDto[] })._getFilteredKeys()).toEqual([activeKey]);

    (element as unknown as { _activeTab: string })._activeTab = "inactive";
    expect((element as unknown as { _getFilteredKeys(): CommerceApiKeyDto[] })._getFilteredKeys()).toEqual([revokedKey]);

    (element as unknown as { _activeTab: string })._activeTab = "all";
    (element as unknown as { _searchTerm: string })._searchTerm = "2222bbbb";
    expect((element as unknown as { _getFilteredKeys(): CommerceApiKeyDto[] })._getFilteredKeys()).toEqual([revokedKey]);
  });

  it("loads keys and assignable permissions on connect", async () => {
    const key = makeKey();
    getCommerceApiKeys.mockResolvedValue({ data: { items: [key], totalCount: 1 } });
    getCommerceApiKeyPermissions.mockResolvedValue({
      data: [{ verb: "Merchello.Orders.Read", group: "Orders", label: "View Orders", description: "View orders" }],
    });

    const element = new MerchelloApiKeysListElement();
    element.connectedCallback();
    await (element as unknown as { _loadData(): Promise<void> })._loadData();

    expect((element as unknown as { _keys: CommerceApiKeyDto[] })._keys).toHaveLength(1);
    expect((element as unknown as { _assignablePermissions: unknown[] })._assignablePermissions).toHaveLength(1);
  });

  it("clears revealed plaintext secret when switching stores", () => {
    const element = new MerchelloApiKeysListElement();
    element.connectedCallback();
    (element as unknown as { _revealedResult: unknown })._revealedResult = {
      apiKey: makeKey(),
      plaintextKey: "mk_live_secret_value",
    };

    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect((element as unknown as { _revealedResult: unknown })._revealedResult).toBeNull();
    element.disconnectedCallback();
  });
});
