import { describe, expect, it } from "vitest";
import { manifests, MERCHELLO_MENU_LOGISTICS_ALIAS } from "@section/manifest.js";

interface PermissionCondition {
  alias: string;
  match?: string;
  matchAny?: string[];
}

interface SidebarManifest {
  type: string;
  alias: string;
  meta?: { menu?: string; label?: string; menus?: string[]; icon?: string; entityType?: string };
  conditions?: PermissionCondition[];
}

function getPermissionVerbs(conditions: PermissionCondition[] | undefined): Set<string> {
  const verbs = new Set<string>();
  for (const condition of conditions ?? []) {
    if (condition.alias !== "Merchello.Condition.Permission") continue;
    if (condition.match) verbs.add(condition.match);
    for (const v of condition.matchAny ?? []) {
      verbs.add(v);
    }
  }
  return verbs;
}

describe("section grouped sidebar RBAC invariants", () => {
  const typedManifests = manifests as unknown as SidebarManifest[];
  const sidebarApps = typedManifests.filter((m) => m.type === "sectionSidebarApp");
  const menuItems = typedManifests.filter((m) => m.type === "menuItem");

  it("defines 4 grouped sidebar menus with non-empty menu items", () => {
    expect(sidebarApps).toHaveLength(4);
    for (const app of sidebarApps) {
      const menuAlias = app.meta?.menu;
      expect(menuAlias).toBeTruthy();
      const children = menuItems.filter((item) => item.meta?.menus?.includes(menuAlias!));
      expect(children.length).toBeGreaterThan(0);
    }
  });

  it("gates every sidebar group on the exact union of its child menu items' permission verbs", () => {
    for (const app of sidebarApps) {
      const menuAlias = app.meta!.menu!;
      const groupVerbs = getPermissionVerbs(app.conditions);
      const children = menuItems.filter((item) => item.meta?.menus?.includes(menuAlias));

      const childUnionVerbs = new Set<string>();
      for (const child of children) {
        const childVerbs = getPermissionVerbs(child.conditions);
        expect(childVerbs.size, `${child.alias} must declare a permission condition`).toBeGreaterThan(0);
        childVerbs.forEach((v) => childUnionVerbs.add(v));
      }

      expect([...groupVerbs].sort(), `Sidebar group ${app.alias} permissions must equal child union`).toEqual(
        [...childUnionVerbs].sort(),
      );
    }
  });

  it("uses unique icons across all sidebar menu items", () => {
    const icons = menuItems.map((item) => item.meta?.icon).filter(Boolean);
    expect(new Set(icons).size).toBe(icons.length);
  });

  it("gates every Logistics item on Merchello.Condition.StoreMode", () => {
    const logisticsItems = menuItems.filter((item) =>
      item.meta?.menus?.includes(MERCHELLO_MENU_LOGISTICS_ALIAS),
    );
    expect(logisticsItems.length).toBe(3);

    for (const item of logisticsItems) {
      const storeModeCondition = item.conditions?.find(
        (c) => c.alias === "Merchello.Condition.StoreMode",
      );
      expect(storeModeCondition?.match).toMatch(/^(simple|advanced)$/);
    }
  });
});
