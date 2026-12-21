import { describe, expect, it } from "vitest";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  manifests,
  MERCHELLO_MENU_CATALOG_ALIAS,
  MERCHELLO_MENU_LOGISTICS_ALIAS,
} from "@section/manifest.js";

interface PermissionCondition {
  alias: string;
  match?: string;
  matchAny?: string[];
}

interface SidebarManifest {
  type: string;
  kind?: string;
  alias: string;
  weight?: number;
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
  const menuSidebarApps = typedManifests.filter(
    (m) => m.type === "sectionSidebarApp" && m.kind === "menu",
  );
  const storeSwitcherApp = typedManifests.find(
    (m) => m.type === "sectionSidebarApp" && m.alias === "Merchello.SidebarApp.StoreSwitcher",
  );
  const menuItems = typedManifests.filter((m) => m.type === "menuItem");

  it("defines 4 grouped sidebar menus with non-empty menu items", () => {
    expect(menuSidebarApps).toHaveLength(4);
    for (const app of menuSidebarApps) {
      const menuAlias = app.meta?.menu;
      expect(menuAlias).toBeTruthy();
      const children = menuItems.filter((item) => item.meta?.menus?.includes(menuAlias!));
      expect(children.length).toBeGreaterThan(0);
    }
  });

  it("pins the Multi-Store Switcher sidebar app above menu groups and hides it on single-store installs", () => {
    expect(storeSwitcherApp).toBeDefined();
    expect(storeSwitcherApp?.weight).toBe(500);
    expect(storeSwitcherApp?.conditions).toEqual(
      expect.arrayContaining([
        expect.objectContaining({ alias: "Umb.Condition.SectionAlias", match: "Merchello.Section" }),
        expect.objectContaining({ alias: "Merchello.Condition.MultiStore" }),
      ]),
    );
  });

  it("gates every sidebar group on the exact union of its child menu items' permission verbs", () => {
    for (const app of menuSidebarApps) {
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

  it("orders Stores above Store Settings, Providers, Emails, and Developer tree in Configuration", () => {
    const storesItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Stores");
    const storeSettingsItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.StoreSettings");
    const providersItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Providers");
    const developerItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Developer");
    const ordersItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Orders");
    const analyticsItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Analytics");
    const productsItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Products");
    expect(storesItem).toBeDefined();
    expect(storeSettingsItem).toBeDefined();
    expect(providersItem).toBeDefined();
    expect(developerItem).toBeDefined();
    expect(ordersItem).toBeDefined();
    expect(analyticsItem).toBeDefined();
    expect(productsItem).toBeDefined();
    expect(storesItem!.weight!).toBeGreaterThan(storeSettingsItem!.weight!);
    expect(storeSettingsItem!.kind).toBe("tree");
    expect(providersItem!.kind).toBe("tree");
    expect(developerItem!.kind).toBe("tree");
    expect(ordersItem!.kind).toBe("tree");
    expect(analyticsItem!.kind).toBe("tree");
    expect(productsItem!.kind).toBe("tree");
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

  it("S13-03: grants Import & Export sidebar visibility for ordersRead and ordersWrite", () => {
    const importExportItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.ImportExport");
    expect(importExportItem).toBeDefined();
    const verbs = getPermissionVerbs(importExportItem?.conditions);
    expect(verbs.has(MERCHELLO_PERMISSIONS.ordersRead)).toBe(true);
    expect(verbs.has(MERCHELLO_PERMISSIONS.ordersWrite)).toBe(true);
  });

  it("Phase 8: places Products tree (including Inventory) in Catalog & Marketing without a StoreMode gate", () => {
    const productsItem = menuItems.find((m) => m.alias === "Merchello.MenuItem.Products");
    expect(productsItem).toBeDefined();
    expect(productsItem?.kind).toBe("tree");
    expect(productsItem?.meta?.menus).toContain(MERCHELLO_MENU_CATALOG_ALIAS);
    const storeModeCondition = productsItem?.conditions?.find(
      (c) => c.alias === "Merchello.Condition.StoreMode",
    );
    expect(storeModeCondition).toBeUndefined();
    const verbs = getPermissionVerbs(productsItem?.conditions);
    expect(verbs.has(MERCHELLO_PERMISSIONS.catalogRead)).toBe(true);
  });
});
