import { describe, expect, it } from "vitest";
import {
  calculateReadinessPercent,
  getChecksForStep,
  getPermissionPresetDescription,
  getStepIssueSummary,
  getUpgradeActionHref,
  getUpgradeDocsUrl,
} from "@upgrade/utils/upgrade-helpers.js";
import type { UpgradeCheckItemDto, UpgradeStatusDto } from "@upgrade/types/upgrade.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";

function createCheck(overrides: Partial<UpgradeCheckItemDto>): UpgradeCheckItemDto {
  return {
    key: "test-check",
    category: "permissions",
    title: "Test Check",
    description: "Description",
    severity: "passed",
    status: "passed",
    canAutoFix: false,
    autoFixAction: null,
    affectedCount: 0,
    affectedItems: [],
    guidanceSteps: [],
    codeSnippet: null,
    actionLabel: null,
    actionTarget: null,
    docAnchor: null,
    ...overrides,
  };
}

describe("upgrade-helpers", () => {
  it("filters checks by wizard step category", () => {
    const checks: UpgradeCheckItemDto[] = [
      createCheck({ key: "a", category: "permissions" }),
      createCheck({ key: "b", category: "settings" }),
      createCheck({ key: "c", category: "security" }),
      createCheck({ key: "d", category: "views" }),
    ];

    expect(getChecksForStep(checks, 1).map((c) => c.key)).toEqual(["a"]);
    expect(getChecksForStep(checks, 2).map((c) => c.key)).toEqual(["b"]);
    expect(getChecksForStep(checks, 3).map((c) => c.key)).toEqual(["c"]);
    expect(getChecksForStep(checks, 4).map((c) => c.key)).toEqual(["d"]);
  });

  it("summarizes step blockers, warnings, and passed status accurately", () => {
    const checks: UpgradeCheckItemDto[] = [
      createCheck({ key: "s1", category: "security", severity: "blocker", status: "action_required" }),
      createCheck({ key: "s2", category: "security", severity: "warning", status: "manual_review" }),
      createCheck({ key: "s3", category: "security", severity: "passed", status: "passed" }),
    ];

    const summary = getStepIssueSummary(checks, 3);
    expect(summary.blockerCount).toBe(1);
    expect(summary.warningCount).toBe(1);
    expect(summary.actionCount).toBe(2);
    expect(summary.passedCount).toBe(1);
    expect(summary.allPassed).toBe(false);
  });

  it("calculates readiness percentage clamped between 0 and 100", () => {
    const status: UpgradeStatusDto = {
      isV1UpgradeDetected: true,
      sourceVersionLabel: "v1.0.x",
      targetVersionLabel: "2.3.0",
      detectedUtc: null,
      upgradeCompleted: false,
      completedUtc: null,
      upgradeDismissed: false,
      legacyUnpaidInvoiceExpirationPaused: false,
      blockerCount: 2,
      warningCount: 2,
      autoFixableCount: 2,
      passedCount: 12,
      totalChecks: 16,
      shouldShowUpgradeWizard: true,
      shouldShowUpgradeBanner: false,
    };

    expect(calculateReadinessPercent(status)).toBe(75);
    expect(calculateReadinessPercent(null)).toBe(100);
  });

  it("resolves preset descriptions, workspace hrefs, and docs URLs", () => {
    expect(getPermissionPresetDescription("full")).toContain(`all ${Object.keys(MERCHELLO_PERMISSIONS).length} Merchello`);
    expect(getUpgradeActionHref("suppliers")).toBe("section/merchello/workspace/merchello-suppliers/edit/suppliers");
    expect(getUpgradeActionHref("webhooks")).toBe("section/merchello/workspace/merchello-webhooks/edit/webhooks");
    expect(getUpgradeDocsUrl("#1-backoffice-signalr-authorization-policy")).toBe(
      "https://yodasmydad.github.io/Merchello/getting-started/upgrading/#1-backoffice-signalr-authorization-policy",
    );
  });
});
