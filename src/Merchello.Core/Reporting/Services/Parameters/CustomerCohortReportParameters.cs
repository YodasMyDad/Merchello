namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Customer LTV &amp; Cohort Retention report.
/// </summary>
public class CustomerCohortReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public int MaxCohortMonths { get; init; } = 12;
}
