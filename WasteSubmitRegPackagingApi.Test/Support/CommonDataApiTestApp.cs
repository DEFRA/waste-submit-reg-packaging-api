using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using WasteSubmitRegPackagingApi.Obligations.Services;

namespace WasteSubmitRegPackagingApi.Test.Support;

/// <summary>
/// The application with the real <see cref="CommonDataApiApprovedSubmissionsProvider"/> and its resilience pipeline,
/// calling a <see cref="FakeCommonDataApi"/> in place of epr-common-data-api.
/// </summary>
public static class CommonDataApiTestApp
{
    public const string SubmitterId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    public const string BySubmitter = "/packaging/2024/producer-material-totals-by-submitter";
    public const string OneSubmitter = $"/packaging/2024/submitter-organisation/{SubmitterId}/producer-material-totals";

    /// <summary>Both endpoints call epr-common-data-api through the same client, each on its own route.</summary>
    public static TheoryData<string> Endpoints => new() { BySubmitter, OneSubmitter };

    /// <summary>
    /// The app calling <paramref name="commonDataApi"/>, with no wait between retries so tests stay fast.
    /// <paramref name="totalTimeout"/> and <paramref name="attemptTimeout"/> (TimeSpan strings) replace the defaults.
    /// <paramref name="timeProvider"/> replaces the clock the app's HTTP cache reads.
    /// </summary>
    public static WebApplicationFactory<Program> AppWith(
        FakeCommonDataApi commonDataApi,
        string? totalTimeout = null,
        string? attemptTimeout = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        TimeProvider? timeProvider = null)
    {
        var settings = new Dictionary<string, string?>(extraSettings ?? new Dictionary<string, string?>())
        {
            ["CommonDataApi:BaseUrl"] = "https://common-data-api.test",
            ["CommonDataApi:Retry:Delay"] = "00:00:00"
        };
        if (totalTimeout is not null)
        {
            settings["CommonDataApi:TotalRequestTimeout:Timeout"] = totalTimeout;
        }
        if (attemptTimeout is not null)
        {
            settings["CommonDataApi:AttemptTimeout:Timeout"] = attemptTimeout;
        }

        return new AclTestFactory(settings).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services
                .AddHttpClient<IApprovedSubmissionsProvider, CommonDataApiApprovedSubmissionsProvider>()
                .ConfigurePrimaryHttpMessageHandler(() => commonDataApi);
            if (timeProvider is not null)
            {
                services.AddSingleton(timeProvider);
            }
        }));
    }

    public static HttpClient CreateAuthenticatedClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        // Fail fast instead of waiting out HttpClient's 100 second default if the app's timeout is missing.
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Authorization = AclTestFactory.Basic(AclTestFactory.ClientId, AclTestFactory.Secret);
        return client;
    }

    /// <summary>The resilience settings the app uses for epr-common-data-api.</summary>
    public static HttpStandardResilienceOptions ResilienceOptions(WebApplicationFactory<Program> factory) =>
        factory.Services
            .GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get("CommonDataApi");
}
