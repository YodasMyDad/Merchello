import { getChecklistTargetHref } from "@shared/utils/navigation.js";
import type {
  PermissionPreset,
  UpgradeCategory,
  UpgradeCheckItemDto,
  UpgradeStatusDto,
} from "@upgrade/types/upgrade.types.js";

export type UpgradeWizardStep = 1 | 2 | 3 | 4;

export interface UpgradeStepMeta {
  step: UpgradeWizardStep;
  category: UpgradeCategory;
  title: string;
  shortTitle: string;
  subtitle: string;
}

export interface UpgradeStepIssueSummary {
  blockerCount: number;
  warningCount: number;
  actionCount: number;
  passedCount: number;
  totalCount: number;
  allPassed: boolean;
}

export const UPGRADE_WIZARD_STEPS: ReadonlyArray<UpgradeStepMeta> = [
  {
    step: 1,
    category: "permissions",
    title: "Permissions & Mode",
    shortTitle: "Access",
    subtitle: "Grant Merchello section access to non-Admin groups and confirm Store Mode.",
  },
  {
    step: 2,
    category: "settings",
    title: "Settings, Secrets & Invoices",
    shortTitle: "Data",
    subtitle: "Import v1 appsettings, encrypt legacy secrets, and handle pre-upgrade unpaid invoices.",
  },
  {
    step: 3,
    category: "security",
    title: "Security & Providers",
    shortTitle: "Security",
    subtitle: "Configure fail-closed secrets, SFTP host keys, payment providers, and webhooks.",
  },
  {
    step: 4,
    category: "views",
    title: "Views, Extensions & Finish",
    shortTitle: "Views",
    subtitle: "Review custom checkout/email overrides, custom providers, and finish upgrading.",
  },
];

export const PERMISSION_PRESET_OPTIONS: ReadonlyArray<{
  value: PermissionPreset;
  name: string;
  description: string;
}> = [
  {
    value: "full",
    name: "Full Merchello Access (v1 Parity)",
    description: "Grants all 18 Merchello capability verbs matching unrestricted v1 behavior.",
  },
  {
    value: "store-manager",
    name: "Store Manager",
    description: "Manage catalog, orders, fulfilment, discounts, customers, and view reports/settings.",
  },
  {
    value: "catalog-editor",
    name: "Catalog & Merchandising Editor",
    description: "Create and edit products, filters, collections, and discounts.",
  },
  {
    value: "order-fulfilment",
    name: "Order Fulfilment",
    description: "View and fulfil orders, manage shipments, and look up customer/catalog details.",
  },
  {
    value: "read-only",
    name: "Read-Only Analyst",
    description: "View catalog, orders, discounts, customers, reports, and store settings without write access.",
  },
];

export function getStepCategory(step: UpgradeWizardStep): UpgradeCategory {
  const match = UPGRADE_WIZARD_STEPS.find((s) => s.step === step);
  return match ? match.category : "permissions";
}

export function getChecksForStep(
  checks: ReadonlyArray<UpgradeCheckItemDto>,
  step: UpgradeWizardStep,
): UpgradeCheckItemDto[] {
  const category = getStepCategory(step);
  return checks.filter((c) => c.category === category);
}

export function getStepIssueSummary(
  checks: ReadonlyArray<UpgradeCheckItemDto>,
  step: UpgradeWizardStep,
): UpgradeStepIssueSummary {
  const stepChecks = getChecksForStep(checks, step);
  const blockerCount = stepChecks.filter((c) => c.severity === "blocker").length;
  const warningCount = stepChecks.filter((c) => c.severity === "warning").length;
  const actionCount = stepChecks.filter((c) => c.status !== "passed").length;
  const passedCount = stepChecks.filter((c) => c.status === "passed").length;

  return {
    blockerCount,
    warningCount,
    actionCount,
    passedCount,
    totalCount: stepChecks.length,
    allPassed: stepChecks.length > 0 && actionCount === 0,
  };
}

export function calculateReadinessPercent(status: UpgradeStatusDto | null | undefined): number {
  if (!status || status.totalChecks <= 0) {
    return 100;
  }

  return Math.max(0, Math.min(100, Math.round((status.passedCount / status.totalChecks) * 100)));
}

export function getPermissionPresetDescription(preset: PermissionPreset): string {
  const match = PERMISSION_PRESET_OPTIONS.find((p) => p.value === preset);
  return match?.description ?? "";
}

export function getUpgradeActionHref(target: string | null | undefined): string {
  if (!target) {
    return getChecklistTargetHref("overview");
  }

  return getChecklistTargetHref(target);
}

export function getUpgradeDocsUrl(anchor?: string | null): string {
  const base = "https://yodasmydad.github.io/Merchello/getting-started/upgrading/";
  if (!anchor) {
    return base;
  }

  return anchor.startsWith("#") ? `${base}${anchor}` : `${base}#${anchor}`;
}
