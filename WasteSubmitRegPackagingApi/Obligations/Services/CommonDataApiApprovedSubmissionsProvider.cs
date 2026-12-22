using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// Answers are cached by the HttpClient, as epr-common-data-api's cache headers say (SUB-491): see
/// <see cref="WasteSubmitRegPackagingApi.Utils.Http.HttpClientBuilderExtensions.AddHttpCaching"/>. The call to
/// epr-common-data-api is never cancelled when the caller gives up, so its answer still reaches the cache.
/// </remarks>
public class CommonDataApiApprovedSubmissionsProvider(HttpClient httpClient) : IApprovedSubmissionsProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ItemsResponse<ProducerPackaging>?> GetProducerMaterialTotalsAsync(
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

    public async Task<ItemsResponse<ApprovedSubmission>> GetProducerMaterialTotalsBySubmitterAsync(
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
        // The call is never given the caller's token, so it is never cancelled when the caller gives up: it finishes
        // and its answer is cached for the caller's retry (SUB-491). The client's own timeouts still end it.
        var call = httpClient.GetAsync(path, CancellationToken.None);
        using var response = await WaitForAsync(call, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<List<ApprovedSubmissionWithObligationsRow>>(JsonOptions, cancellationToken) ?? [];
    }

    /// <summary>
    /// Waits for <paramref name="call"/> until the caller gives up, without cancelling it. If the caller gives up, the
    /// response is disposed when it arrives, as nobody will read it.
    /// </summary>
    private static async Task<HttpResponseMessage> WaitForAsync(Task<HttpResponseMessage> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = call.ContinueWith(
                static finished =>
                {
                    if (finished.IsCompletedSuccessfully)
                    {
                        finished.Result.Dispose();
                    }
                    else
                    {
                        // Observed, so a failed call nobody waited for is not reported as an unobserved exception.
                        _ = finished.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            throw;
        }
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
