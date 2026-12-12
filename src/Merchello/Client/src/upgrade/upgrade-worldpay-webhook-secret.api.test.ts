import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi, setApiConfig } from "@api/merchello-api.js";
import type { FixWorldPayWebhookSecretDto } from "@upgrade/types/upgrade.types.js";

function jsonResponse(payload: unknown): Response {
  return new Response(JSON.stringify(payload), { status: 200, headers: { "content-type": "application/json" } });
}

describe("C-08: fixUpgradeWorldPayWebhookSecret mirrors FixWorldPayWebhookSecretDto", () => {
  let fetchMock: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    fetchMock = vi.fn().mockResolvedValue(jsonResponse(true));
    vi.stubGlobal("fetch", fetchMock);
    setApiConfig({ token: undefined, baseUrl: "", credentials: "same-origin" });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  function sentBody(): Record<string, unknown> {
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toContain("upgrade/providers/worldpay-webhook-secret");
    expect(init.method).toBe("POST");
    return JSON.parse(String(init.body)) as Record<string, unknown>;
  }

  it("sends providerSettingId when a specific WorldPay configuration is targeted", async () => {
    const request: FixWorldPayWebhookSecretDto = {
      webhookSecret: "whsec_test",
      providerSettingId: "6f9619ff-8b86-d011-b42d-00cf4fc964ff",
    };

    const result = await MerchelloApi.fixUpgradeWorldPayWebhookSecret(request);

    expect(result.error).toBeUndefined();
    expect(sentBody()).toEqual({
      webhookSecret: "whsec_test",
      providerSettingId: "6f9619ff-8b86-d011-b42d-00cf4fc964ff",
    });
  });

  it("omits providerSettingId when the active store scope selects the configuration", async () => {
    await MerchelloApi.fixUpgradeWorldPayWebhookSecret({ webhookSecret: "whsec_test" });

    expect(sentBody()).toEqual({ webhookSecret: "whsec_test" });
  });
});
