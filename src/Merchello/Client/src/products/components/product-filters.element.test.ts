import { afterEach, beforeEach, describe, expect, it } from "vitest";
import type { ProductFilterGroupDto } from "@filters/types/filters.types.js";
import type {
  BatchFiltersChangeDetail,
  FiltersChangeDetail,
  MerchelloProductFiltersElement,
} from "@products/components/product-filters.element.js";
import "@products/components/product-filters.element.js";

const FILTER_GROUPS: ProductFilterGroupDto[] = [
  {
    id: "grp-1",
    name: "Material",
    sortOrder: 0,
    filters: [
      { id: "f-cotton", name: "Cotton", hexColour: null, image: null, sortOrder: 0, filterGroupId: "grp-1", productCount: 0 },
      { id: "f-wool", name: "Wool", hexColour: null, image: null, sortOrder: 1, filterGroupId: "grp-1", productCount: 0 },
      { id: "f-linen", name: "Linen", hexColour: null, image: null, sortOrder: 2, filterGroupId: "grp-1", productCount: 0 },
    ],
  },
];

type CheckboxLike = HTMLElement & {
  checked: boolean;
  indeterminate: boolean;
  disabled?: boolean;
};

function findCheckbox(el: MerchelloProductFiltersElement, label: string): CheckboxLike {
  const cb = el.shadowRoot?.querySelector<CheckboxLike>(`uui-checkbox[label="${label}"]`);
  expect(cb).not.toBeNull();
  return cb!;
}

/** Simulates a real browser checkbox interaction: mutates DOM checked/indeterminate then dispatches change. */
function simulateCheckboxToggle(cb: CheckboxLike): void {
  cb.checked = !cb.checked;
  cb.indeterminate = false;
  cb.dispatchEvent(new Event("change", { bubbles: true }));
}

describe("Phase 3: merchello-product-filters single-variant and multi-variant batch modes", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: () => {},
        setValidity: () => {},
        checkValidity: () => true,
        reportValidity: () => true,
        states: new Set(),
        form: null,
        labels: [],
        shadowRoot: null,
        validationMessage: "",
        validity: { valid: true },
        willValidate: false,
      }) as unknown as ElementInternals;
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    document.body.innerHTML = "";
  });

  it("emits filters-change via real DOM uui-checkbox events in single-variant mode", async () => {
    const el = document.createElement("merchello-product-filters") as MerchelloProductFiltersElement;
    el.filterGroups = FILTER_GROUPS;
    el.assignedFilterIds = ["f-cotton"];
    el.variantCount = 1;
    document.body.appendChild(el);
    await el.updateComplete;

    const events: FiltersChangeDetail[] = [];
    el.addEventListener("filters-change", (e) => {
      events.push((e as CustomEvent<FiltersChangeDetail>).detail);
    });

    const woolCb = findCheckbox(el, "Wool");
    expect(woolCb.checked).toBe(false);
    simulateCheckboxToggle(woolCb);
    await el.updateComplete;

    expect(events).toEqual([{ filterIds: ["f-cotton", "f-wool"] }]);
  });

  it("P1-01: keeps DOM checked/indeterminate in sync across real uui-checkbox 3-state clicks via Lit live()", async () => {
    const el = document.createElement("merchello-product-filters") as MerchelloProductFiltersElement;
    el.filterGroups = FILTER_GROUPS;
    el.variantCount = 3;
    // f-cotton on all 3 variants, f-wool on 1/3 (mixed), f-linen on 0/3
    el.filterVariantCounts = {
      "f-cotton": 3,
      "f-wool": 1,
    };
    el.pendingAddFilterIds = [];
    el.pendingRemoveFilterIds = [];
    document.body.appendChild(el);
    await el.updateComplete;

    const batchEvents: BatchFiltersChangeDetail[] = [];
    el.addEventListener("batch-filters-change", (e) => {
      const detail = (e as CustomEvent<BatchFiltersChangeDetail>).detail;
      batchEvents.push(detail);
      el.pendingAddFilterIds = detail.addFilterIds;
      el.pendingRemoveFilterIds = detail.removeFilterIds;
    });

    const cottonCb = findCheckbox(el, "Cotton");
    const woolCb = findCheckbox(el, "Wool");
    const linenCb = findCheckbox(el, "Linen");

    // Initial DOM state: Cotton checked, Wool mixed (unchecked + indeterminate), Linen unchecked
    expect(cottonCb.checked).toBe(true);
    expect(cottonCb.indeterminate).toBe(false);
    expect(woolCb.checked).toBe(false);
    expect(woolCb.indeterminate).toBe(true);
    expect(woolCb.getAttribute("aria-checked")).toBe("mixed");
    expect(linenCb.checked).toBe(false);
    expect(linenCb.indeterminate).toBe(false);

    // 1. Click Linen (0/3 -> Apply to all); untouched mixed f-wool stays absent from deltas
    simulateCheckboxToggle(linenCb);
    await el.updateComplete;
    expect(batchEvents[batchEvents.length - 1]).toEqual({ addFilterIds: ["f-linen"], removeFilterIds: [] });
    expect(linenCb.checked).toBe(true);
    expect(linenCb.indeterminate).toBe(false);

    // 2. Click Mixed Wool (Mixed -> Apply to all): even if browser flips checked false before change, live() forces checked=true!
    woolCb.checked = false;
    woolCb.indeterminate = false;
    woolCb.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;
    expect(batchEvents[batchEvents.length - 1]).toEqual({ addFilterIds: ["f-linen", "f-wool"], removeFilterIds: [] });
    expect(woolCb.checked).toBe(true);
    expect(woolCb.indeterminate).toBe(false);
    expect(woolCb.getAttribute("aria-checked")).toBe("true");
    expect(el.shadowRoot?.textContent).toContain("Apply to all");

    // 3. Click Wool again (Apply to all -> Remove from all)
    simulateCheckboxToggle(woolCb);
    await el.updateComplete;
    expect(batchEvents[batchEvents.length - 1]).toEqual({ addFilterIds: ["f-linen"], removeFilterIds: ["f-wool"] });
    expect(woolCb.checked).toBe(false);
    expect(woolCb.indeterminate).toBe(false);
    expect(el.shadowRoot?.textContent).toContain("Remove from all");

    // 4. Click Wool third time (Remove from all -> Restored Mixed)
    simulateCheckboxToggle(woolCb);
    await el.updateComplete;
    expect(batchEvents[batchEvents.length - 1]).toEqual({ addFilterIds: ["f-linen"], removeFilterIds: [] });
    expect(woolCb.checked).toBe(false);
    expect(woolCb.indeterminate).toBe(true);
    expect(woolCb.getAttribute("aria-checked")).toBe("mixed");

    // 5. Click Cotton (All -> Remove from all) then click real rendered Reset button
    simulateCheckboxToggle(cottonCb);
    await el.updateComplete;
    expect(batchEvents[batchEvents.length - 1]).toEqual({ addFilterIds: ["f-linen"], removeFilterIds: ["f-cotton"] });
    expect(cottonCb.checked).toBe(false);

    const cottonRow = cottonCb.closest(".filter-checkbox-item--multi");
    const resetBtn = cottonRow?.querySelector<HTMLElement & { click(): void | Promise<void> }>("uui-button[label='Reset']");
    expect(resetBtn).not.toBeNull();
    await resetBtn!.click();
    await el.updateComplete;

    expect(batchEvents[batchEvents.length - 1]).toEqual({ addFilterIds: ["f-linen"], removeFilterIds: [] });
    expect(cottonCb.checked).toBe(true);
    expect(cottonCb.indeterminate).toBe(false);
  });

  it("P2-02: disables checkboxes, hides Reset buttons, and blocks change events when readonly is true", async () => {
    const el = document.createElement("merchello-product-filters") as MerchelloProductFiltersElement;
    el.filterGroups = FILTER_GROUPS;
    el.variantCount = 3;
    el.filterVariantCounts = { "f-cotton": 3, "f-wool": 1 };
    el.pendingAddFilterIds = ["f-linen"];
    el.readonly = true;
    document.body.appendChild(el);
    await el.updateComplete;

    const events: BatchFiltersChangeDetail[] = [];
    el.addEventListener("batch-filters-change", (e) => {
      events.push((e as CustomEvent<BatchFiltersChangeDetail>).detail);
    });

    const woolCb = findCheckbox(el, "Wool");
    expect(woolCb.hasAttribute("disabled")).toBe(true);
    expect(el.shadowRoot?.querySelector("uui-button[label='Reset']")).toBeNull();

    simulateCheckboxToggle(woolCb);
    await el.updateComplete;
    expect(events).toHaveLength(0);
  });
});
