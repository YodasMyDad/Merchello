import { afterEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({ updateShipment: vi.fn() }));

vi.mock("@umbraco-cms/backoffice/external/lit", () => ({
  html: (strings: TemplateStringsArray, ...values: unknown[]) => ({ strings: [...strings], values }),
  css: () => "",
  nothing: null,
  customElement: (tagName: string) => (target: CustomElementConstructor) => {
    if (!customElements.get(tagName)) customElements.define(tagName, target);
    return target;
  },
  property: () => () => {},
  state: () => () => {},
}));

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: () => null, UmbLitElement: HTMLElement }));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UmbModalToken: class {},
  UmbModalBaseElement: class extends HTMLElement {
    data: unknown;
    modalContext = { setValue: vi.fn(), submit: vi.fn(), reject: vi.fn() };
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  },
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: apiMocks }));
vi.mock("@shared/components/load-error.element.js", () => ({}));
vi.mock("@shared/components/line-item-identity.element.js", () => ({}));

import { MerchelloApiKeyModalElement } from "@api-keys/modals/api-key-modal.element.js";
import { MerchelloShipmentEditModalElement } from "@orders/modals/shipment-edit-modal.element.js";
import { ShipmentStatus } from "@orders/types/order.types.js";

/** Everything a template shows, as one text. */
function textOf(template: unknown): string {
  if (Array.isArray(template)) return template.map(textOf).join(" ");
  if (template && typeof template === "object" && "strings" in template) {
    const { strings, values } = template as { strings: string[]; values: unknown[] };
    return strings.map((text, index) => `${text}${textOf(values[index])}`).join("");
  }
  return typeof template === "string" ? template : "";
}

interface ShipmentDialog {
  _actualDeliveryDate: string;
  _handleSave: () => Promise<void>;
}

describe("days in dialogs", () => {
  const timeZone = process.env.TZ;

  afterEach(() => {
    if (timeZone === undefined) {
      delete process.env.TZ;
    } else {
      process.env.TZ = timeZone;
    }
  });

  it.each(["Pacific/Auckland", "America/Los_Angeles", "Europe/London"])(
    "a delivery date is still the chosen day when the dialog opens again in %s",
    async (zone) => {
      process.env.TZ = zone;
      apiMocks.updateShipment.mockReset().mockResolvedValue({});
      const shipment = { id: "s", status: ShipmentStatus.Shipped, lineItems: [], actualDeliveryDate: null as string | null };
      const open = (): ShipmentDialog => {
        const modal = new MerchelloShipmentEditModalElement();
        Object.assign(modal, { data: { shipment } });
        modal.connectedCallback();
        return modal as unknown as ShipmentDialog;
      };

      const modal = open();
      modal._actualDeliveryDate = "2026-12-31";
      await modal._handleSave();
      const sent = (apiMocks.updateShipment.mock.calls[0] as [string, { actualDeliveryDate: string }])[1].actualDeliveryDate;
      expect(sent).toMatch(/^2026-12-31T.*Z$/); // The customer sees the day in UTC

      shipment.actualDeliveryDate = sent;
      expect(open()._actualDeliveryDate).toBe("2026-12-31");
    },
  );

  it("the expiry of an API key is the same day in the details as in the list", () => {
    process.env.TZ = "America/New_York";
    const modal = new MerchelloApiKeyModalElement();
    Object.assign(modal, {
      data: {
        readonly: true,
        permissions: [],
        apiKey: {
          name: "Tool", keyPrefix: "mk_1", permissions: [], allowedIpCidrs: [], rateLimitPerMinute: 60, statusLabel: "Active",
          statusCssClass: "positive", dateCreatedUtc: "2026-01-01T12:00:00Z", expiresAtUtc: "2026-12-31T00:00:00Z",
        },
      },
    });

    const text = textOf((modal as unknown as { render(): unknown }).render());
    expect(text).toContain("Dec 31, 2026");
    expect(text).not.toContain("Dec 30, 2026");
  });
});
