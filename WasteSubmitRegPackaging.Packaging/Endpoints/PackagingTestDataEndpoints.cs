using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Application.Commands.DeleteOrganisationSubmissions;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;
using WasteSubmitRegPackaging.SharedKernel.Messaging;

namespace WasteSubmitRegPackaging.Packaging.Endpoints;

/// <summary>
/// For testers and the journey tests: deletes a test organisation's packaging submissions, so a test can start with none.
///
/// <b>It must never exist in prod.</b> Two things have to agree before it is mapped: the setting
/// <c>PackagingTestData:DeleteEnabled</c>, and CDP's name for the environment being one of
/// <see cref="s_allowedEnvironments"/>. Anywhere else, or where the environment isn't named, there is no such route and
/// the answer is a 404. So turning the setting on in prod by mistake does nothing but log an error.
///
/// It isn't <c>.Unpublished()</c>: that would need every sample endpoint turned on with it.
/// </summary>
internal static partial class PackagingTestDataEndpoints
{
    /// <summary>The environments it may exist in. A list of those allowed, not of those refused, so a new one is refused.</summary>
    private static readonly string[] s_allowedEnvironments = ["local", "dev", "test", "perf-test"];

    public static void Map(IEndpointRouteBuilder app)
    {
        if (!app.ServiceProvider.GetRequiredService<IOptions<PackagingTestDataOptions>>().Value.DeleteEnabled)
            return;

        var environment = app.ServiceProvider.GetRequiredService<CdpEnvironment>().Name;
        if (!s_allowedEnvironments.Contains(environment, StringComparer.Ordinal))
        {
            var logger = app.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PackagingTestDataEndpoints));
            LogNotAllowed(logger, environment);
            return;
        }

        app.MapDelete("/admin/packaging/submissions/{referenceNumber:regex(^\\d{{6}}$)}", DeleteOrganisationSubmissions)
            .WithName("DeleteOrganisationSubmissions")
            .WithSummary("Test environments only: delete every packaging submission of a test organisation")
            .ExcludeFromDescription()
            .RequireAuthorization(ModulePolicies.Write);
    }

    private static async Task<Results<Ok<DeleteOrganisationSubmissionsResult>, ProblemHttpResult>> DeleteOrganisationSubmissions(
        string referenceNumber,
        [FromServices] ICommandHandler<DeleteOrganisationSubmissionsCommand, DeleteOrganisationSubmissionsResult> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new DeleteOrganisationSubmissionsCommand(referenceNumber), cancellationToken);

        return result.IsSuccess ? TypedResults.Ok(result.Value) : result.Error.ToProblem();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "PackagingTestData:DeleteEnabled is on, but deleting test data is not allowed in environment '{EnvironmentName}', so the endpoint is not there. Turn the setting off")]
    private static partial void LogNotAllowed(ILogger logger, string? environmentName);
}