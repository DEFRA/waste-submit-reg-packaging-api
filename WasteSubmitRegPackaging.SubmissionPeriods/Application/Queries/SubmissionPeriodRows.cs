using WasteSubmitRegPackaging.SubmissionPeriods.Contracts;

namespace WasteSubmitRegPackaging.SubmissionPeriods.Application.Queries;

// One row class per table, named after it: period_x_y is XYRow. Each has every column, so any query on the table can
// use it, and SQL columns map to the properties by the snake_case convention. The contract records are built from
// these rows; the rows never leave the module.

/// <summary>
/// A row of <c>period_registration_submission_period</c>: when one kind of registrant can register for a year. The
/// same row as epr-payment-service's <c>[Lookup].[SubmissionPeriod]</c>. The dates are timestamptz.
/// </summary>
internal sealed class RegistrationSubmissionPeriodRow
{
    public int Id { get; init; }
    public string WindowType { get; init; } = "";
    public int RegistrationYear { get; init; }
    public DateTimeOffset OpeningDate { get; init; }
    public DateTimeOffset DeadlineDate { get; init; }
    public DateTimeOffset ClosingDate { get; init; }

    public RegistrationSubmissionPeriod ToContract() =>
        new(Id, WindowType, RegistrationYear, OpeningDate, DeadlineDate, ClosingDate);
}

/// <summary>
/// A row of <c>period_packaging_submission_period</c>: when packaging data is submitted. The times are timestamp
/// without time zone (UK time, as in today's config), so they're DateTime. They leave the module with the UK offset
/// for that date, so a caller is never left to guess the time zone.
/// </summary>
internal sealed class PackagingSubmissionPeriodRow
{
    private static readonly TimeZoneInfo s_ukTime = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    /// <summary>A stored UK local time with its offset: +00:00 in winter, +01:00 in summer.</summary>
    public static DateTimeOffset InUkTime(DateTime ukLocal)
    {
        var unspecified = DateTime.SpecifyKind(ukLocal, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, s_ukTime.GetUtcOffset(unspecified));
    }

    public int Id { get; init; }
    public string Name { get; init; } = "";
    public int Year { get; init; }
    public DateTime VisibleFromDate { get; init; }
    public DateTime OpeningDate { get; init; }
    public DateTime DeadlineDate { get; init; }
    public int RegistrationYear { get; init; }

    /// <summary>
    /// Pairs submission periods with their data collection periods, keeping the order of both. A submission period
    /// with no data collection periods in <paramref name="dataCollectionPeriods"/> is left out.
    /// </summary>
    public static IReadOnlyList<PackagingSubmissionPeriod> ToSubmissionPeriods(
        IEnumerable<PackagingSubmissionPeriodRow> periods, IEnumerable<PackagingDataCollectionPeriodRow> dataCollectionPeriods)
    {
        var bySubmissionPeriod = dataCollectionPeriods.ToLookup(d => d.SubmissionPeriodId);

        return periods
            .Where(p => bySubmissionPeriod.Contains(p.Id))
            .Select(p => new PackagingSubmissionPeriod(
                p.Id, p.Name, p.Year, InUkTime(p.OpeningDate), InUkTime(p.VisibleFromDate), InUkTime(p.DeadlineDate),
                p.RegistrationYear,
                bySubmissionPeriod[p.Id].Select(d => d.ToDataCollectionPeriod()).ToList()))
            .ToList();
    }
}

/// <summary>
/// A row of <c>period_packaging_data_collection_period</c>: what the data covers and who reports it, and the submission period
/// that accepts it.
/// </summary>
internal sealed class PackagingDataCollectionPeriodRow
{
    public string Code { get; init; } = "";
    public string Description { get; init; } = "";
    public DateOnly StartDate { get; init; }
    public DateOnly EndDate { get; init; }
    public string ProducerSize { get; init; } = "";
    public int SubmissionPeriodId { get; init; }

    /// <summary>The short code is the part after the year: 2026-H1 is H1.</summary>
    public PackagingDataCollectionPeriod ToDataCollectionPeriod() => new(
        Code,
        Code[(Code.IndexOf('-') + 1)..],
        Description,
        StartDate,
        EndDate,
        Enum.Parse<ProducerSize>(ProducerSize));
}
