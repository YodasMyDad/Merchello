type TranslateFn = (key: string, fallback: string, ...args: Array<string | number>) => string;

/**
 * Formats a recurring subscription billing cadence in natural, localized phrasing
 * (e.g. "Monthly", "Yearly", "Every 3 months", "Every 2 weeks") instead of raw
 * enum strings like "every 1 monthly".
 */
export function formatCheckoutRecurringCadence(
  interval: string | number | null | undefined,
  count: number | null | undefined,
  t: TranslateFn,
): string {
  const effectiveCount = Math.max(1, count ?? 1);
  const raw = String(interval ?? "Monthly").trim().toLowerCase();
  const unit =
    raw === "1" || raw === "daily" || raw === "day"
      ? "daily"
      : raw === "7" || raw === "weekly" || raw === "week"
        ? "weekly"
        : raw === "365" || raw === "yearly" || raw === "year"
          ? "yearly"
          : "monthly";

  if (effectiveCount <= 1) {
    switch (unit) {
      case "daily":
        return t("checkout.cadenceDaily", "Daily");
      case "weekly":
        return t("checkout.cadenceWeekly", "Weekly");
      case "yearly":
        return t("checkout.cadenceYearly", "Yearly");
      default:
        return t("checkout.cadenceMonthly", "Monthly");
    }
  }

  switch (unit) {
    case "daily":
      return t("checkout.cadenceEveryDays", "Every {0} days", effectiveCount);
    case "weekly":
      return t("checkout.cadenceEveryWeeks", "Every {0} weeks", effectiveCount);
    case "yearly":
      return t("checkout.cadenceEveryYears", "Every {0} years", effectiveCount);
    default:
      return t("checkout.cadenceEveryMonths", "Every {0} months", effectiveCount);
  }
}
