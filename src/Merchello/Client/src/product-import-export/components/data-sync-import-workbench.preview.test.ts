import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({ strings: [...strings], values }),
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) customElements.define(tagName, target);
      return target;
    },
    property: () => (_proto: unknown, _key: string) => {},
    state: () => (_proto: unknown, _key: string) => {},
    query: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {},
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

const apiMocks = vi.hoisted(() => ({
  commitDataSyncSession: vi.fn(),
  getDataSyncSession: vi.fn(),
  updateDataSyncSession: vi.fn(),
  getDataSyncRun: vi.fn().mockResolvedValue({}),
  getWarehousesList: vi.fn().mockResolvedValue({ data: [] }),
  getTaxGroups: vi.fn().mockResolvedValue({ data: [] }),
  getDataSyncPresets: vi.fn().mockResolvedValue({ data: [] }),
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: apiMocks }));

vi.mock("@api/store-settings.js", () => ({
  getCurrencyCode: () => "GBP",
  getStoreSettings: vi.fn().mockResolvedValue({}),
  refreshStoreSettings: vi.fn().mockResolvedValue({}),
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
    hasAny(): boolean {
      return true;
    }
    hasAll(): boolean {
      return true;
    }
  },
}));

vi.mock("@product-import-export/contexts/product-import-export-workspace.context.js", () => ({
  MERCHELLO_DATA_SYNC_STUDIO_CONTEXT: "MerchelloDataSyncStudioContext",
}));

import { MerchelloDataSyncImportWorkbenchElement } from "@product-import-export/components/data-sync-import-workbench.element.js";
import {
  DataSyncEntityType,
  DataSyncMissingEmailPolicy,
  DataSyncRemovalKind,
  DataSyncSessionStatus,
  DataSyncTaxPriceMode,
  DataSyncUpdateMode,
  type DataSyncDryRunPreviewDto,
  type DataSyncRecordsToRemoveDto,
  type DataSyncValuesToClearDto,
} from "@product-import-export/types/data-sync.types.js";

interface WorkbenchRenderAccess {
  _session: unknown;
  _errorMessage: string | null;
  connectedCallback(): void;
  disconnectedCallback(): void;
  _commitImport(): Promise<void>;
  _updateSession(patch: unknown): Promise<void>;
  _renderStep4DryRun(): unknown;
  _renderEntityOptionsBox(session: unknown): unknown;
}

const FULL_HINT = "A blank cell clears the value, but only after you confirm it in step 4.";
const PATCH_HINT = "Blank cells and columns that are not in the file change nothing.";
const WARNINGS_HEADING = "Check before you import";

function textOf(value: unknown): string {
  if (value === null || value === undefined) return "";
  if (typeof value === "string" || typeof value === "number" || typeof value === "boolean") return String(value);
  if (Array.isArray(value)) return value.map(textOf).join(" ");
  if (typeof value === "object" && "strings" in value && "values" in value) {
    const template = value as { strings: string[]; values: unknown[] };
    return template.strings.map((part, index) => part + textOf(template.values[index])).join("");
  }
  return "";
}

function createPreview(entityType: DataSyncEntityType, warnings: string[]): DataSyncDryRunPreviewDto {
  return {
    entityType,
    willCreateCount: 0,
    willUpdateCount: 2,
    willSkipCount: 0,
    variantCount: 2,
    imagesToDownloadCount: 0,
    bodyHtmlImagesToLocalizeCount: 0,
    newProductTypes: [],
    newCollections: [],
    newTaxGroups: [],
    detectedLocations: [],
    sampleUrlPreviews: [],
    samplePricePreviews: [],
    storePricesIncludeTax: null,
    customerLinkRatePercent: null,
    autoCreateCustomerCount: 0,
    blankEmailCustomerCount: 0,
    productLineItemLinkRatePercent: null,
    skuMatchedLineItemCount: 0,
    legacyTitleMatchedLineItemCount: 0,
    unmatchedHistoricalLineItemCount: 0,
    detectedOrderTaxMode: null,
    taxInclusiveOrderCount: 0,
    taxExclusiveOrderCount: 0,
    untaxedOrderCount: 0,
    fxDriftOrderCount: 0,
    openUnfulfilledPaidOrders: [],
    orderNumberRange: null,
    warnings,
    valuesToClear: [],
    recordsToRemove: [],
    clearFingerprint: "nothing",
    historicalSafetyGuarantees: [],
  };
}

function createSession(entityType: DataSyncEntityType, updateMode: DataSyncUpdateMode, warnings: string[]): unknown {
  return {
    id: "session-1",
    entityType,
    columnMappings: [],
    cellOverrides: [],
    fingerprint: "session-as-seen",
    options: { updateMode },
    validation: { errorCount: 0, warningCount: 0, issues: [] },
    dryRunPreview: createPreview(entityType, warnings),
  };
}

function render(session: unknown, method: "preview" | "options"): string {
  const element = new MerchelloDataSyncImportWorkbenchElement() as unknown as WorkbenchRenderAccess;
  element._session = session;
  return textOf(method === "preview" ? element._renderStep4DryRun() : element._renderEntityOptionsBox(session));
}

describe("import preview", () => {
  it("lists every warning before the import is confirmed", () => {
    const text = render(
      createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, [
        "Images are replaced by the list in the file.",
        "Rates for France will not be used.",
      ]),
      "preview",
    );

    expect(text).toContain(WARNINGS_HEADING);
    expect(text).toContain("Images are replaced by the list in the file.");
    expect(text).toContain("Rates for France will not be used.");
    expect(text.indexOf(WARNINGS_HEADING)).toBeLessThan(text.indexOf("Commit & Import"));
  });

  it("shows no warning box when there is nothing to warn about", () => {
    const text = render(createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, []), "preview");

    expect(text).not.toContain(WARNINGS_HEADING);
  });
});

describe("blank cell hint", () => {
  it.each([
    DataSyncEntityType.Products,
    DataSyncEntityType.Customers,
    DataSyncEntityType.Inventory,
    DataSyncEntityType.Reviews,
    DataSyncEntityType.Shipping,
  ])("says what a blank cell does for entity %s in both update modes", (entityType) => {
    const full = render(createSession(entityType, DataSyncUpdateMode.CreateAndUpdate, []), "options");
    const patch = render(createSession(entityType, DataSyncUpdateMode.PatchNonEmpty, []), "options");

    expect(full).toContain(FULL_HINT);
    expect(full).not.toContain(PATCH_HINT);
    expect(patch).toContain(PATCH_HINT);
    expect(patch).not.toContain(FULL_HINT);
  });

  it("is left out when existing records are not updated, and for orders", () => {
    const createOnly = render(createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateOnly, []), "options");
    const orders = render(createSession(DataSyncEntityType.Orders, DataSyncUpdateMode.CreateAndUpdate, []), "options");

    for (const text of [createOnly, orders]) {
      expect(text).not.toContain(FULL_HINT);
      expect(text).not.toContain(PATCH_HINT);
    }
  });
});

describe("option lists", () => {
  // A select takes its value before its options exist, so the option itself has to say that it is the chosen one
  it.each([DataSyncUpdateMode.CreateAndUpdate, DataSyncUpdateMode.CreateOnly, DataSyncUpdateMode.PatchNonEmpty])(
    "marks update mode %s as selected on the first render",
    (updateMode) => {
      const text = render(createSession(DataSyncEntityType.Customers, updateMode, []), "options");

      for (const option of [DataSyncUpdateMode.CreateAndUpdate, DataSyncUpdateMode.CreateOnly, DataSyncUpdateMode.PatchNonEmpty]) {
        expect(text).toContain(`<option value=${option} ?selected=${option === updateMode}>`);
      }
    },
  );

  it("shows that prices are stored as they are when no price mode was chosen", () => {
    const session = createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, []) as {
      options: Record<string, unknown>;
    };
    session.options.taxPriceMode = DataSyncTaxPriceMode.AutoDetect;

    const text = render(session, "options");
    expect(text).toContain(`<option value=${DataSyncTaxPriceMode.AutoDetect} ?selected=true>Store prices as they are in the file`);
    expect(text).toContain(`<option value=${DataSyncTaxPriceMode.GrossIncludingTax} ?selected=false>Prices in the file include tax`);
    expect(text).toContain(`<option value=${DataSyncTaxPriceMode.NetExcludingTax} ?selected=false>Prices in the file exclude tax`);
    expect(text).not.toContain("opt-tax-rate");
  });

  it.each([DataSyncTaxPriceMode.GrossIncludingTax, DataSyncTaxPriceMode.NetExcludingTax])(
    "asks for the tax rate when prices may be converted (mode %s)",
    (taxPriceMode) => {
      const session = createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, []) as {
        options: Record<string, unknown>;
      };
      session.options.taxPriceMode = taxPriceMode;

      const text = render(session, "options");
      expect(text).toContain(`<option value=${taxPriceMode} ?selected=true>`);
      expect(text).toContain("opt-tax-rate");
    },
  );

  // The numbers are the ones of the server: 0 reports the row, 1 leaves it out, 2 makes up an address
  it.each([
    [0, DataSyncMissingEmailPolicy.FlagForReview],
    [1, DataSyncMissingEmailPolicy.Skip],
    [2, DataSyncMissingEmailPolicy.SynthesizePlaceholder],
  ])("marks answer %s of the server for customers without an e-mail address", (serverValue, policy) => {
    const session = createSession(DataSyncEntityType.Customers, DataSyncUpdateMode.CreateAndUpdate, []) as {
      options: Record<string, unknown>;
    };
    session.options.missingEmailPolicy = serverValue;

    const text = render(session, "options");
    expect(policy).toBe(serverValue);
    for (const value of [0, 1, 2]) {
      expect(text).toContain(`<option value=${value} ?selected=${value === serverValue}>`);
    }
    expect(text).toMatch(/<option value=2 \?selected=(true|false)>\s*Synthesi[sz]e/);
  });

  it("offers to say whether the prices of orders include tax, and works it out unless told", () => {
    const session = createSession(DataSyncEntityType.Orders, DataSyncUpdateMode.CreateOnly, []) as {
      options: Record<string, unknown>;
    };
    session.options.orderTaxMode = DataSyncTaxPriceMode.AutoDetect;

    const text = render(session, "options");
    expect(text).toContain("opt-order-tax-mode");
    expect(text).toContain(`<option value=${DataSyncTaxPriceMode.AutoDetect} ?selected=true>Work it out for each order`);
  });
});

describe("tax in the preview", () => {
  interface TaxSession {
    options: Record<string, unknown>;
    dryRunPreview: DataSyncDryRunPreviewDto;
  }

  it.each([
    [true, "Prices in this store include tax."],
    [false, "Prices in this store exclude tax."],
  ])("says what the prices of the store are, next to the prices after the import (including tax: %s)", (includesTax, hint) => {
    const session = createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, []) as TaxSession;
    session.options.taxPriceMode = DataSyncTaxPriceMode.GrossIncludingTax;
    session.dryRunPreview.storePricesIncludeTax = includesTax;
    session.dryRunPreview.samplePricePreviews = [{ sku: "MUG-1", sourcePrice: 12, storedNetPrice: 12, taxRatePercent: 0 }];

    expect(render(session, "options")).toContain(hint);
    const text = render(session, "preview");
    expect(text).toContain("Prices after the import");
    expect(text).toContain(hint);
    expect(text).toContain("MUG-1");
  });

  it("shows no price table when prices are stored as they are in the file", () => {
    const session = createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, []) as TaxSession;
    session.options.taxPriceMode = DataSyncTaxPriceMode.AutoDetect;
    session.dryRunPreview.samplePricePreviews = [{ sku: "MUG-1", sourcePrice: 12, storedNetPrice: 12, taxRatePercent: 0 }];

    expect(render(session, "preview")).not.toContain("Prices after the import");
  });

  it("counts the orders by how their tax was read", () => {
    const session = createSession(DataSyncEntityType.Orders, DataSyncUpdateMode.CreateOnly, []) as TaxSession;
    Object.assign(session.dryRunPreview, { orderNumberRange: "1001 - 1015", taxInclusiveOrderCount: 9, taxExclusiveOrderCount: 4, untaxedOrderCount: 2 });

    expect(render(session, "preview")).toContain("included in the prices of 9 order(s), added on top for 4, none for 2");
  });
});

describe("confirmation to clear existing values", () => {
  const VALUES: DataSyncValuesToClearDto[] = [{ column: "Vendor", count: 1200 }, { column: "SEO Title", count: 3 }];
  let element: WorkbenchRenderAccess | null = null;

  afterEach(() => {
    element?.disconnectedCallback();
    vi.clearAllMocks();
  });

  function sessionWith(
    values: DataSyncValuesToClearDto[],
    removals: DataSyncRecordsToRemoveDto[] = [],
    fingerprint = "seen",
  ): unknown {
    const session = createSession(DataSyncEntityType.Products, DataSyncUpdateMode.CreateAndUpdate, []) as {
      dryRunPreview: DataSyncDryRunPreviewDto;
    };
    session.dryRunPreview.valuesToClear = values;
    session.dryRunPreview.recordsToRemove = removals;
    session.dryRunPreview.clearFingerprint = fingerprint;
    return session;
  }

  function open(values: DataSyncValuesToClearDto[], removals: DataSyncRecordsToRemoveDto[] = []): WorkbenchRenderAccess {
    const workbench = new MerchelloDataSyncImportWorkbenchElement() as unknown as WorkbenchRenderAccess;
    workbench.connectedCallback();
    workbench._session = sessionWith(values, removals);
    element = workbench;
    return workbench;
  }

  function checkbox(workbench: WorkbenchRenderAccess): { checked: boolean; toggle(checked: boolean): void } {
    const find = (value: unknown): { strings: string[]; values: unknown[] } | null => {
      if (Array.isArray(value)) return value.map(find).find((found) => found !== null) ?? null;
      if (value === null || typeof value !== "object" || !("strings" in value) || !("values" in value)) return null;
      const template = value as { strings: string[]; values: unknown[] };
      return find(template.values) ?? (template.strings.join("").includes("<uui-checkbox") ? template : null);
    };
    const template = find(workbench._renderStep4DryRun());
    if (!template) throw new Error("There is no checkbox");
    const valueAfter = (text: string): unknown => template.values[template.strings.findIndex((part) => part.endsWith(text))];
    return {
      checked: valueAfter(".checked=") as boolean,
      toggle: (checked) => (valueAfter("@change=") as (event: unknown) => void)({ target: { checked } }),
    };
  }

  it("shows the total and every column, says that Revert cannot restore them, and is not ticked", () => {
    const workbench = open(VALUES);
    const text = textOf(workbench._renderStep4DryRun());

    expect(text).toContain("Clear 1,203 values");
    expect(text).toContain("Vendor: 1,200");
    expect(text).toContain("SEO Title: 3");
    expect(text).toContain("Revert cannot restore what was cleared or removed");
    expect(text.indexOf("Clear 1,203")).toBeLessThan(text.indexOf("Commit & Import"));
    expect(checkbox(workbench).checked).toBe(false);
  });

  it.each<[string, DataSyncValuesToClearDto[], DataSyncRecordsToRemoveDto[]]>([
    ["Clear 12 values and remove 3 variants", [{ column: "Vendor", count: 12 }], [{ kind: DataSyncRemovalKind.Variant, count: 3 }]],
    ["Clear 1 value and remove 1 variant", [{ column: "Vendor", count: 1 }], [{ kind: DataSyncRemovalKind.Variant, count: 1 }]],
    ["Remove 2 pictures", [], [{ kind: DataSyncRemovalKind.Picture, count: 2 }]],
    ["Remove 4 rates, 1 excluded region", [], [
      { kind: DataSyncRemovalKind.Rate, count: 4 },
      { kind: DataSyncRemovalKind.ExcludedRegion, count: 1 },
    ]],
  ])("counts values and records separately: %s", (label, values, removals) => {
    const workbench = open(values, removals);

    expect(textOf(workbench._renderStep4DryRun())).toContain(label);
    expect(checkbox(workbench).checked).toBe(false);
  });

  it("asks nothing when nothing would be cleared, also for a preview of an older version", () => {
    const workbench = open([]);
    expect(textOf(workbench._renderStep4DryRun())).not.toContain("uui-checkbox");

    const old = (workbench._session as { dryRunPreview: Partial<DataSyncDryRunPreviewDto> }).dryRunPreview;
    delete old.valuesToClear;
    delete old.recordsToRemove;
    delete old.clearFingerprint;
    expect(textOf(workbench._renderStep4DryRun())).not.toContain("uui-checkbox");
  });

  it("only sends the confirmation, with the fingerprint of the list on the screen, when the box is ticked", async () => {
    apiMocks.commitDataSyncSession.mockResolvedValue({ data: { id: "run-1" } });

    await open(VALUES)._commitImport();
    expect(apiMocks.commitDataSyncSession).toHaveBeenLastCalledWith("session-1", { clearBlankValues: false, clearFingerprint: null, sessionFingerprint: "session-as-seen" });
    element?.disconnectedCallback();

    const workbench = open(VALUES);
    checkbox(workbench).toggle(true);
    expect(checkbox(workbench).checked).toBe(true);
    await workbench._commitImport();
    expect(apiMocks.commitDataSyncSession).toHaveBeenLastCalledWith("session-1", { clearBlankValues: true, clearFingerprint: "seen", sessionFingerprint: "session-as-seen" });
  });

  it("has to be ticked again when the preview changes", () => {
    const workbench = open(VALUES);
    checkbox(workbench).toggle(true);

    workbench._session = sessionWith([{ column: "Vendor", count: 1300 }]);

    expect(checkbox(workbench).checked).toBe(false);
  });

  it("shows the new preview when the server refuses the confirmation, and sends its fingerprint after a new tick", async () => {
    apiMocks.commitDataSyncSession.mockResolvedValue({ error: new Error("More values would be cleared") });
    apiMocks.getDataSyncSession.mockResolvedValue({ data: sessionWith([{ column: "Tags", count: 9 }], [], "renewed") });
    const workbench = open(VALUES);
    const alert = document.createElement("div");
    alert.className = "alert-danger";
    alert.scrollIntoView = vi.fn();
    (workbench as unknown as HTMLElement).attachShadow({ mode: "open" }).append(alert);
    checkbox(workbench).toggle(true);

    await workbench._commitImport();

    expect(workbench._errorMessage).toBe("More values would be cleared");
    // The button is at the end of a long page, and the message at its start
    expect(alert.scrollIntoView).toHaveBeenCalledOnce();
    expect(textOf(workbench._renderStep4DryRun())).toContain("Tags: 9");
    expect(checkbox(workbench).checked).toBe(false);

    checkbox(workbench).toggle(true);
    await workbench._commitImport();
    expect(apiMocks.commitDataSyncSession).toHaveBeenLastCalledWith("session-1", { clearBlankValues: true, clearFingerprint: "renewed", sessionFingerprint: "session-as-seen" });
  });

  it("shows the session as it is now, and starts nothing, when someone changed it since it was opened", async () => {
    const changed = sessionWith([]) as Record<string, unknown>;
    changed.fingerprint = "changed";
    changed.status = DataSyncSessionStatus.Validated;
    apiMocks.commitDataSyncSession.mockResolvedValue({ error: new Error("Refused"), statusCode: 409 });
    apiMocks.getDataSyncSession.mockResolvedValue({ data: changed });
    const workbench = open([]);
    (workbench as unknown as HTMLElement).attachShadow({ mode: "open" });

    await workbench._commitImport();

    expect(workbench._errorMessage).toContain("Someone else changed this import");
    expect(workbench._session).toBe(changed);

    await workbench._commitImport();
    expect(apiMocks.commitDataSyncSession).toHaveBeenLastCalledWith("session-1", {
      clearBlankValues: false,
      clearFingerprint: null,
      sessionFingerprint: "changed",
    });
  });

  it("says so when an own change brings changes of someone else to the screen", async () => {
    const workbench = open([]);
    const returned = sessionWith([]) as Record<string, unknown>;
    apiMocks.updateDataSyncSession.mockResolvedValue({ data: returned });
    await workbench._updateSession({ options: {} });
    expect(workbench._errorMessage).toBeNull();

    returned.cellOverrides = [];
    apiMocks.updateDataSyncSession.mockResolvedValue({
      data: { ...returned, cellOverrides: [{ rowNumber: 2, columnName: "Variant Price", value: "1" }] },
    });
    await workbench._updateSession({ options: {} });
    expect(workbench._errorMessage).toContain("Someone else changed this import");
  });
});
