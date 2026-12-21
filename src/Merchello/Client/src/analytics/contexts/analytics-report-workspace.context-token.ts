import { UmbContextToken, type UmbContextMinimal } from "@umbraco-cms/backoffice/context-api";
import type { AnalyticsReportDefinition } from "@analytics/types/analytics-report.types.js";

export interface MerchelloAnalyticsReportWorkspaceContextApi extends UmbContextMinimal {
  readonly report: AnalyticsReportDefinition;
}

export const MERCHELLO_ANALYTICS_REPORT_WORKSPACE_CONTEXT =
  new UmbContextToken<MerchelloAnalyticsReportWorkspaceContextApi>(
    "MerchelloAnalyticsReportWorkspaceContext",
  );
