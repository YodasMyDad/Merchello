import {
  MERCHELLO_API_KEYS_ENTITY_TYPE,
  MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
  MERCHELLO_CONFIG_SYNC_ENTITY_TYPE,
  MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
  MERCHELLO_WEBHOOKS_ENTITY_TYPE,
} from "@tree/types/tree.types.js";
import {
  getApiKeysListHref,
  getAuditTrailHref,
  getConfigSyncHref,
  getNotificationsHref,
  getWebhooksListHref,
} from "@shared/utils/navigation.js";

export type DeveloperToolKey =
  | "webhooks"
  | "api-keys"
  | "config-sync"
  | "audit-trail"
  | "notifications";

export interface DeveloperToolDefinition {
  key: DeveloperToolKey;
  unique: string;
  entityType: string;
  labelKey: string;
  fallbackLabel: string;
  descriptionKey: string;
  fallbackDescription: string;
  icon: string;
  getHref: () => string;
}

export const DEVELOPER_TOOLS: readonly DeveloperToolDefinition[] = [
  {
    key: "webhooks",
    unique: "webhooks",
    entityType: MERCHELLO_WEBHOOKS_ENTITY_TYPE,
    labelKey: "merchello_webhooks",
    fallbackLabel: "Webhooks",
    descriptionKey: "merchelloDeveloper_webhooksDesc",
    fallbackDescription:
      "Subscribe external services to commerce events with HMAC signing, delivery logs, and replay controls.",
    icon: "icon-link",
    getHref: getWebhooksListHref,
  },
  {
    key: "api-keys",
    unique: "api-keys",
    entityType: MERCHELLO_API_KEYS_ENTITY_TYPE,
    labelKey: "merchello_apiKeys",
    fallbackLabel: "API Keys",
    descriptionKey: "merchelloDeveloper_apiKeysDesc",
    fallbackDescription:
      "Issue scoped machine-to-machine API keys for ERPs, headless storefronts, and automated integrations.",
    icon: "icon-key",
    getHref: getApiKeysListHref,
  },
  {
    key: "config-sync",
    unique: "config-sync",
    entityType: MERCHELLO_CONFIG_SYNC_ENTITY_TYPE,
    labelKey: "merchelloSettings_tabConfigSync",
    fallbackLabel: "Config Sync",
    descriptionKey: "merchelloDeveloper_configSyncDesc",
    fallbackDescription:
      "Export, diff, and import deterministic store configuration snapshots across environments without secrets or PII.",
    icon: "icon-sync",
    getHref: getConfigSyncHref,
  },
  {
    key: "audit-trail",
    unique: "audit-trail",
    entityType: MERCHELLO_AUDIT_TRAIL_ENTITY_TYPE,
    labelKey: "merchello_auditTrail",
    fallbackLabel: "Audit Trail",
    descriptionKey: "merchelloDeveloper_auditTrailDesc",
    fallbackDescription:
      "Inspect immutable compliance logs for order edits, refunds, customer privacy actions, and configuration changes.",
    icon: "icon-history",
    getHref: () => getAuditTrailHref(),
  },
  {
    key: "notifications",
    unique: "notifications",
    entityType: MERCHELLO_NOTIFICATIONS_ENTITY_TYPE,
    labelKey: "merchello_notificationHandlers",
    fallbackLabel: "Notification Handlers",
    descriptionKey: "merchelloDeveloper_notificationsDesc",
    fallbackDescription:
      "Browse discovered Merchello notification types, handler priorities, and execution pipelines.",
    icon: "icon-bell",
    getHref: getNotificationsHref,
  },
];

export const ALL_DEVELOPER_TOOL_ENTITY_TYPES: readonly string[] = DEVELOPER_TOOLS.map(
  (tool) => tool.entityType,
);
