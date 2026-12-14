using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SharedKernel.Results;
using WasteSubmitRegPackaging.SubmissionPeriods.Contracts;
using WasteSubmitRegPackaging.SubmissionPeriods.Infrastructure;

namespace WasteSubmitRegPackaging.SubmissionPeriods.Application.Queries.GetPackagingSubmissionPeriodsForSubmitter;

/// <param name="ProducerSize">A direct producer's size, if known. Must be null for a compliance scheme.</param>
/// <param name="Name">Only the packaging submission period with this name, for example "January to June 2026". Null for all of them.</param>
internal sealed record GetPackagingSubmissionPeriodsForSubmitterQuery(
    SubmitterType SubmitterType,
    ProducerSize? ProducerSize = null,
    string? Name = null) : IQuery<IReadOnlyList<PackagingSubmissionPeriodTile>>;

/// <summary>
/// Returns the packaging submission periods one submitter can see now, newest year first, each with the data
/// collection periods that submitter can report in it:
/// <list type="bullet">
///   <item>a compliance scheme gets every data collection period, because it reports for large and small members;</item>
///   <item>a direct producer of known size gets only data collection periods for that size (a small producer: P0 only);</item>
///   <item>a direct producer of unknown size gets every data collection period.</item>
/// </list>
/// A submission period is visible from its <c>visible_from_date</c> and open from its <c>opening_date</c>, both UK
/// local time. A submission period left with no data collection periods for this submitter isn't returned, so a name
/// that isn't available to this submitter gives an empty list.
/// </summary>
internal sealed class GetPackagingSubmissionPeriodsForSubmitterHandler(SubmissionPeriodsDbContext dbContext, TimeProvider timeProvider)
    : IQueryHandler<GetPackagingSubmissionPeriodsForSubmitterQuery, IReadOnlyList<PackagingSubmissionPeriodTile>>
{
    private static readonly TimeZoneInfo s_ukTime = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    public async Task<Result<IReadOnlyList<PackagingSubmissionPeriodTile>>> HandleAsync(
        GetPackagingSubmissionPeriodsForSubmitterQuery query, CancellationToken cancellationToken)
    {
        if (query is { SubmitterType: SubmitterType.ComplianceScheme, ProducerSize: not null })
            return SubmissionPeriodsErrors.ProducerSizeNotForComplianceSchemes;

        // The stored times are UK local time (timestamp without time zone), so compare with UK local now. The
        // parameter's type is set explicitly, because EF would otherwise send a DateTime as timestamp with time zone.
        var now = timeProvider.GetUtcNow();
        var ukNow = TimeZoneInfo.ConvertTime(now, s_ukTime).DateTime;
        var ukNowParameter = new NpgsqlParameter("uk_now", NpgsqlDbType.Timestamp) { Value = ukNow };
        var producerSize = query.ProducerSize?.ToString();

        var periods = await dbContext.Database.SqlQuery<PackagingSubmissionPeriodRow>($"""
            SELECT s.id, s.name, s.year, s.visible_from_date, s.opening_date, s.deadline_date, s.registration_year
            FROM period_packaging_submission_period s
            WHERE s.visible_from_date <= {ukNowParameter}
              AND ({query.Name}::text IS NULL OR s.name = {query.Name})
            ORDER BY s.opening_date, s.name
            """).ToListAsync(cancellationToken);

        var dataCollectionPeriods = await dbContext.Database.SqlQuery<PackagingDataCollectionPeriodRow>($"""
            SELECT d.code, d.description, d.start_date, d.end_date, d.producer_size, d.submission_period_id
            FROM period_packaging_data_collection_period d
            WHERE {producerSize}::text IS NULL OR d.producer_size = {producerSize}
            ORDER BY d.start_date, d.end_date, d.code
            """).ToListAsync(cancellationToken);

        var tiles = PackagingSubmissionPeriodRow.ToSubmissionPeriods(periods, dataCollectionPeriods)
            .OrderByDescending(p => p.Year)
            .ThenBy(p => p.OpeningDate)
            .Select(p => new PackagingSubmissionPeriodTile(
                p.Id, p.Name, p.Year, p.OpeningDate, p.DeadlineDate, IsOpen: now >= p.OpeningDate, p.DataCollectionPeriods))
            .ToList();

        return tiles;
    }
}
