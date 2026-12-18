using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using WasteSubmitRegPackagingApi.Obligations.Models;

namespace WasteSubmitRegPackagingApi.Obligations.Services;

/// <summary>
/// Calls epr-common-data-api and groups its flat rows into the nested submitter/producer shape this API serves:
/// <c>v1/pom/approved-submissions/{periodYear}</c> for every submitter, and
/// <c>v1/pom/approved-submissions/{periodYear}/organisation/{organisationId}</c> for one.
/// </summary>
/// <remarks>
/// The underlying stored procedure keeps only one obligation row per producer (no tie-break between multiple
/// real joiner/leaver events yet - see SUB-410's producer_id fix candidate), so every producer here gets at
/// most one <see cref="LeaverJoinerEvent"/>, not its full join/leave history. This will start returning more
/// than one once the fix candidate is validated and cut over.
///
/// <see cref="GetProducerMaterialTotalsAsync"/> never returns null (never 404s): epr-common-data-api only
/// knows about organisations that submitted, so it cannot tell "this organisation doesn't exist" apart from
/// "this organisation exists but has nothing approved this year". Flagged as an open gap in the SUB-410 plan.
///
/// Each answer is cached in memory for <see cref="CacheFor"/>, as Synapse refreshes hourly (SUB-491). The call to
/// epr-common-data-api can take up to 2 minutes in tst, longer than CDP's 60 second limit between services, so it
/// does not stop when the caller gives up: it finishes and fills the cache, and a later retry is answered from it.
/// Callers that arrive while it is still running wait for that same call rather than starting another, so a retry
/// that arrives before it finishes can be cut off too. The cache is per instance: a retry that reaches another
/// instance starts its own call.
/// </remarks>
public class CommonDataApiApprovedSubmissionsProvider(HttpClient httpClient, HybridCache cache) : IApprovedSubmissionsProvider
{
    /// <summary>How long an answer is cached.</summary>
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HybridCacheEntryOptions CacheOptions = new() { Expiration = CacheFor, LocalCacheExpiration = CacheFor };

    public async Task<ItemsResponse<ProducerPackaging>?> GetProducerMaterialTotalsAsync(
        int packagingYear,
        Guid submitterOrganisationId,
        CancellationToken cancellationToken) =>
        await GetCachedAsync(
            $"producer-material-totals:{packagingYear}:{submitterOrganisationId}",
            token => FetchProducerMaterialTotalsAsync(packagingYear, submitterOrganisationId, token),
            cancellationToken);

    public Task<ItemsResponse<ApprovedSubmission>> GetProducerMaterialTotalsBySubmitterAsync(
        int packagingYear,
        CancellationToken cancellationToken) =>
        GetCachedAsync(
            $"producer-material-totals-by-submitter:{packagingYear}",
            token => FetchProducerMaterialTotalsBySubmitterAsync(packagingYear, token),
            cancellationToken);

    private Task<T> GetCachedAsync<T>(string key, Func<CancellationToken, Task<T>> fetch, CancellationToken cancellationToken) =>
        // The fetch gets no cancellation from the caller, so it outlives a caller that gives up; the pipeline's
        // total timeout still ends it. WaitAsync lets the caller stop waiting without stopping the fetch.
        cache.GetOrCreateAsync(key, async token => await fetch(token), CacheOptions, cancellationToken: CancellationToken.None)
            .AsTask()
            .WaitAsync(cancellationToken);

    private async Task<ItemsResponse<ProducerPackaging>> FetchProducerMaterialTotalsAsync(
        int packagingYear,
        Guid submitterOrganisationId,
        CancellationToken cancellationToken)
    {
        var rows = await GetRowsAsync(
            $"v1/pom/approved-submissions/{packagingYear}/organisation/{submitterOrganisationId}",
            cancellationToken);

        var producers = rows
            .Where(row => row.SubmitterId == submitterOrganisationId)
            .GroupBy(row => row.OrganisationId)
            .Select(ToProducerPackaging)
            .ToList();

        return new ItemsResponse<ProducerPackaging> { Items = producers };
    }

    private async Task<ItemsResponse<ApprovedSubmission>> FetchProducerMaterialTotalsBySubmitterAsync(
        int packagingYear,
        CancellationToken cancellationToken)
    {
        var rows = await GetRowsAsync($"v1/pom/approved-submissions/{packagingYear}", cancellationToken);

        var submissions = rows
            .GroupBy(row => (row.SubmitterId, row.SubmitterType))
            .Select(submitterGroup => new ApprovedSubmission
            {
                SubmitterOrganisationId = submitterGroup.Key.SubmitterId,
                SubmitterType = submitterGroup.Key.SubmitterType,
                Producers = submitterGroup
                    .GroupBy(row => row.OrganisationId)
                    .Select(ToProducerPackaging)
                    .ToList()
            })
            .ToList();

        return new ItemsResponse<ApprovedSubmission> { Items = submissions };
    }

    private async Task<IReadOnlyList<ApprovedSubmissionWithObligationsRow>> GetRowsAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(path, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<List<ApprovedSubmissionWithObligationsRow>>(JsonOptions, cancellationToken) ?? [];
    }

    private static ProducerPackaging ToProducerPackaging(IGrouping<Guid, ApprovedSubmissionWithObligationsRow> producerGroup)
    {
        // Obligation fields are the same on every row for a producer, so any row's values do.
        var obligation = producerGroup.First();

        return new ProducerPackaging
        {
            ProducerOrganisationId = producerGroup.Key,
            Events = ToEvents(obligation),
            Materials = producerGroup
                .GroupBy(row => row.PackagingMaterial)
                .Select(materialGroup => new MaterialWeight
                {
                    MaterialCode = materialGroup.Key,
                    Kilograms = materialGroup.Sum(row => row.PackagingMaterialWeightKg)
                })
                .ToList()
        };
    }

    private static IReadOnlyList<LeaverJoinerEvent> ToEvents(ApprovedSubmissionWithObligationsRow obligation)
    {
        var mapped = LeaverJoinerCodeMapper.Map(obligation.LeaverCode);
        if (mapped is null)
        {
            return [];
        }

        var date = mapped.Action == EventAction.Joined ? obligation.JoinerDate : obligation.LeaverDate;
        if (date is null)
        {
            return [];
        }

        return [new LeaverJoinerEvent { Code = mapped.Code, Action = mapped.Action, Date = DateOnly.FromDateTime(date.Value) }];
    }
}
