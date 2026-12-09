import { getChecklistTargetHref } from "@shared/utils/navigation.js";
import { lookupLocalizedTerm } from "@localization/utils/localize.js";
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

export const UPGRADE_STEP_LOCALIZATION_KEYS: Readonly<
  Record<UpgradeWizardStep, { titleKey: string; shortTitleKey: string; subtitleKey: string }>
> = {
  1: {
    titleKey: "merchelloUpgrade_step1Title",
    shortTitleKey: "merchelloUpgrade_step1ShortTitle",
    subtitleKey: "merchelloUpgrade_step1Subtitle",
  },
  2: {
    titleKey: "merchelloUpgrade_step2Title",
    shortTitleKey: "merchelloUpgrade_step2ShortTitle",
    subtitleKey: "merchelloUpgrade_step2Subtitle",
  },
  3: {
    titleKey: "merchelloUpgrade_step3Title",
    shortTitleKey: "merchelloUpgrade_step3ShortTitle",
    subtitleKey: "merchelloUpgrade_step3Subtitle",
  },
  4: {
    titleKey: "merchelloUpgrade_step4Title",
    shortTitleKey: "merchelloUpgrade_step4ShortTitle",
    subtitleKey: "merchelloUpgrade_step4Subtitle",
  },
};

export const PERMISSION_PRESET_LOCALIZATION_KEYS: Readonly<
  Record<PermissionPreset, { nameKey: string; descriptionKey: string }>
> = {
  full: {
    nameKey: "merchelloUpgrade_presetFullName",
    descriptionKey: "merchelloUpgrade_presetFullDesc",
  },
  "store-manager": {
    nameKey: "merchelloUpgrade_presetStoreManagerName",
    descriptionKey: "merchelloUpgrade_presetStoreManagerDesc",
  },
  "catalog-editor": {
    nameKey: "merchelloUpgrade_presetCatalogEditorName",
    descriptionKey: "merchelloUpgrade_presetCatalogEditorDesc",
  },
  "order-fulfilment": {
    nameKey: "merchelloUpgrade_presetOrderFulfilmentName",
    descriptionKey: "merchelloUpgrade_presetOrderFulfilmentDesc",
  },
  "read-only": {
    nameKey: "merchelloUpgrade_presetReadOnlyName",
    descriptionKey: "merchelloUpgrade_presetReadOnlyDesc",
  },
};

export const PERMISSION_PRESET_OPTIONS: ReadonlyArray<{
  value: PermissionPreset;
  name: string;
  description: string;
}> = [
  {
    value: "full",
    name: "Full Merchello Access (v1 Parity)",
    description: "Grants all 18 Merchello capability verbs matching unrestricted v1 behaviour.",
  },
  {
    value: "store-manager",
    name: "Store Manager",
    description: "Manage catalogue, orders, fulfilment, discounts, customers, and view reports/settings.",
  },
  {
    value: "catalog-editor",
    name: "Catalogue & Merchandising Editor",
    description: "Create and edit products, filters, collections, and discounts.",
  },
  {
    value: "order-fulfilment",
    name: "Order Fulfilment",
    description: "View and fulfil orders, manage shipments, and look up customer/catalogue details.",
  },
  {
    value: "read-only",
    name: "Read-Only Analyst",
    description: "View catalogue, orders, discounts, customers, reports, and store settings without write access.",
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
  const keys = PERMISSION_PRESET_LOCALIZATION_KEYS[preset];
  const match = PERMISSION_PRESET_OPTIONS.find((p) => p.value === preset);
  const fallback = match?.description ?? "";
  return keys ? (lookupLocalizedTerm(keys.descriptionKey) ?? fallback) : fallback;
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
