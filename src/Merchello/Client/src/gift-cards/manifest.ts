import { MERCHELLO_GIFT_CARDS_ENTITY_TYPE } from "@tree/types/tree.types.js";

export const manifests: Array<UmbExtensionManifest> = [
  {
    type: "workspace",
    kind: "routable",
    alias: "Merchello.GiftCards.Workspace",
    name: "Merchello Gift Cards Workspace",
    api: () => import("@gift-cards/contexts/gift-cards-workspace.context.js"),
    meta: {
      entityType: MERCHELLO_GIFT_CARDS_ENTITY_TYPE,
    },
  },
  {
    type: "workspaceView",
    alias: "Merchello.GiftCards.ListView",
    name: "Gift Cards List View",
    js: () => import("@gift-cards/components/gift-cards-list.element.js"),
    weight: 100,
    meta: {
      label: "#merchello_giftCards",
      pathname: "list",
      icon: "icon-gift",
    },
    conditions: [
      {
        alias: "Umb.Condition.WorkspaceAlias",
        match: "Merchello.GiftCards.Workspace",
      },
    ],
  },
];
