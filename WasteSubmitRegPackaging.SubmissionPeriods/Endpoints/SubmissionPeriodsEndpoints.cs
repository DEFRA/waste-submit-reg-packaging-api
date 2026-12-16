using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;
using WasteSubmitRegPackaging.SharedKernel.Messaging;
using WasteSubmitRegPackaging.SubmissionPeriods.Application.Queries.GetPackagingSubmissionPeriods;
using WasteSubmitRegPackaging.SubmissionPeriods.Application.Queries.GetPackagingSubmissionPeriodsForSubmitter;
using WasteSubmitRegPackaging.SubmissionPeriods.Application.Queries.GetRegistrationSubmissionPeriods;
using WasteSubmitRegPackaging.SubmissionPeriods.Contracts;

namespace WasteSubmitRegPackaging.SubmissionPeriods.Endpoints;

/// <summary>
/// Read-only endpoints for frontends and other services. There are no user headers: the periods are the same
/// for everyone, so the <c>read</c> scope is enough. A frontend says who is submitting in the query string.
/// Every list is returned as <c>{ "items": [...] }</c>, so paging can be added later without breaking callers.
/// Successful responses may be cached for 5 minutes, so a caller that caches can see a newly visible or opened period
/// up to 5 minutes late.
/// </summary>
internal static class SubmissionPeriodsEndpoints
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    public static void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/submission-periods").WithTags("Submission periods").RequireAuthorization(ModulePolicies.Read)
            .AddEndpointFilter(async (context, next) =>
            {
                // The result is written after the filter returns, so the status is only known when the response starts.
                var response = context.HttpContext.Response;
                response.OnStarting(() =>
                {
                    if (response.StatusCode == StatusCodes.Status200OK)
                        response.GetTypedHeaders().CacheControl = new() { Private = true, MaxAge = CacheFor };
                    return Task.CompletedTask;
                });

                return await next(context);
            });

        group.MapGet("/registration", GetRegistrationSubmissionPeriods)
            .WithName("GetRegistrationSubmissionPeriods")
            .WithSummary("The registration submission periods, one per window type and registration year")
            .WithDescription("The same rows and ids as epr-payment-service's [Lookup].[SubmissionPeriod]. Dates are midnight UTC.")
            .Unpublished();

        group.MapGet("/packaging", GetPackagingSubmissionPeriods)
            .WithName("GetPackagingSubmissionPeriods")
            .WithSummary("Every packaging submission period, each with the data collection periods it accepts")
            .WithDescription("For services. Replaces the SubmissionPeriods config in the packaging frontend and the POM validation function. Times are UK time with the UK offset.");

        group.MapGet("/packaging-tiles", GetPackagingSubmissionPeriodTiles)
            .WithName("GetPackagingSubmissionPeriodTiles")
            .WithSummary("The packaging submission periods a direct producer or compliance scheme can see now, as tiles")
            .WithDescription(
                "Newest year first. Each period has its id, and lists the data collection periods this submitter can " +
                "report (H1, H2, P0 ...). " +
                "A compliance scheme gets every size; a direct producer gets only its size when producerSize is given. " +
                "With name, only that submission period (for example 'January to June 2026'): one item, or none if it " +
                "doesn't exist, isn't visible yet, or has no data collection periods for this submitter. " +
                "Times are UK time with the UK offset. Dates and codes, not sentences, so the frontend can render English and Welsh. " +
                "A 400 has an errorCode. For validation-error, fieldErrors names each invalid query parameter; " +
                "for invalid-request (a value that isn't one of the enum's names) it doesn't say which.")
            .ProducesBadRequestProblem();
    }

    private static async Task<Results<Ok<ItemsResponse<RegistrationSubmissionPeriod>>, ProblemHttpResult>> GetRegistrationSubmissionPeriods(
        [FromQuery] int? registrationYear,
        [FromServices] IQueryHandler<GetRegistrationSubmissionPeriodsQuery, IReadOnlyList<RegistrationSubmissionPeriod>> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new GetRegistrationSubmissionPeriodsQuery(registrationYear), cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(ItemsResponse.Of(result.Value)) : result.Error.ToProblem();
    }

    private static async Task<Results<Ok<ItemsResponse<PackagingSubmissionPeriod>>, ProblemHttpResult>> GetPackagingSubmissionPeriods(
        [FromQuery] string? periodCode,
        [FromServices] IQueryHandler<GetPackagingSubmissionPeriodsQuery, IReadOnlyList<PackagingSubmissionPeriod>> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new GetPackagingSubmissionPeriodsQuery(periodCode), cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(ItemsResponse.Of(result.Value)) : result.Error.ToProblem();
    }

    private static async Task<Results<Ok<ItemsResponse<PackagingSubmissionPeriodTile>>, ProblemHttpResult>> GetPackagingSubmissionPeriodTiles(
        [AsParameters] GetPackagingPeriodsForSubmitterRequest request,
        [FromServices] IQueryHandler<GetPackagingSubmissionPeriodsForSubmitterQuery, IReadOnlyList<PackagingSubmissionPeriodTile>> handler,
        CancellationToken cancellationToken)
    {
        // The Required check has already run, so the ! operator is safe.
        var result = await handler.HandleAsync(
            new GetPackagingSubmissionPeriodsForSubmitterQuery(request.SubmitterType!.Value, request.ProducerSize, request.Name),
            cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(ItemsResponse.Of(result.Value)) : result.Error.ToProblem();
    }
}

/// <summary>Who is asking, from the query string: <c>?submitterType=DirectProducer&amp;producerSize=Small</c>.</summary>
public sealed class GetPackagingPeriodsForSubmitterRequest
{
    // Named, so the OpenAPI document lists them camelCase like every other query parameter.
    [Required, EnumDataType(typeof(SubmitterType))]
    [FromQuery(Name = "submitterType")]
    public SubmitterType? SubmitterType { get; init; }

    /// <summary>A direct producer's size, if known. Leave it out for a compliance scheme.</summary>
    [EnumDataType(typeof(ProducerSize))]
    [FromQuery(Name = "producerSize")]
    public ProducerSize? ProducerSize { get; init; }

    /// <summary>Only the submission period with this name, for example "January to June 2026".</summary>
    [FromQuery(Name = "name")]
    public string? Name { get; init; }
}
