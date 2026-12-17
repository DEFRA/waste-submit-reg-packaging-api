using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Polly;
using Serilog.Events;
using static WasteSubmitRegPackagingApi.Test.Support.CommonDataApiTestApp;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Obligations;

/// <summary>
/// The PRR asks for a timeout on every call out of the service, proven by tests: when epr-common-data-api
/// stops answering, callers get a prompt 504 rather than waiting on a hung request. The resilience pipeline
/// (total timeout, retry, attempt timeout) is the one Manage Obligations uses for its downstream clients.
/// What an upstream that answers with an error status does is in <see cref="CommonDataApiErrorEndpointsTest"/>.
/// </summary>
[Collection(CapturedLogsCollection.Name)]
public class CommonDataApiTimeoutTest
{
    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task Returns_504_when_common_data_api_does_not_answer_within_the_total_timeout(string endpoint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { HangingCalls = int.MaxValue };
        await using var factory = AppWith(commonDataApi, totalTimeout: "00:00:01", attemptTimeout: "00:00:00.4");
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(504, problem.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task The_total_timeout_stops_the_call_even_when_one_attempt_is_allowed_longer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { HangingCalls = int.MaxValue };
        // Only the total timeout can end the call before the first attempt's 3 seconds are up.
        await using var factory = AppWith(commonDataApi, totalTimeout: "00:00:01", attemptTimeout: "00:00:03");
        using var client = CreateAuthenticatedClient(factory);

        var stopwatch = Stopwatch.StartNew();
        var response = await client.GetAsync(BySubmitter, cancellationToken);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2.5));
        Assert.Equal(1, commonDataApi.Calls);
    }

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task Returns_504_when_common_data_api_sends_headers_but_never_finishes_the_body(string endpoint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { StallBody = true };
        await using var factory = AppWith(commonDataApi, totalTimeout: "00:00:01", attemptTimeout: "00:00:00.4");
        using var client = CreateAuthenticatedClient(factory);

        var stopwatch = Stopwatch.StartNew();
        var response = await client.GetAsync(endpoint, cancellationToken);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_request_log_records_the_504_the_caller_receives()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var traceId = Guid.NewGuid().ToString();
        var commonDataApi = new FakeCommonDataApi { HangingCalls = int.MaxValue };
        await using var factory = AppWith(
            commonDataApi, totalTimeout: "00:00:01", attemptTimeout: "00:00:00.4", CapturedLogs.Settings);
        using var client = CreateAuthenticatedClient(factory);
        client.DefaultRequestHeaders.Add("x-cdp-request-id", traceId);

        var response = await client.GetAsync(BySubmitter, cancellationToken);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        var requestLog = await CapturedLogs.RequestCompleted(traceId, cancellationToken);
        Assert.NotNull(requestLog);
        Assert.Equal(504, Assert.IsType<ScalarValue>(requestLog.Properties["StatusCode"]).Value);
    }

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task Retries_an_attempt_that_times_out(string endpoint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { HangingCalls = 1 };
        await using var factory = AppWith(commonDataApi, totalTimeout: "00:00:05", attemptTimeout: "00:00:00.5");
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, commonDataApi.Calls);
    }

    [Fact]
    public void Waits_7_minutes_10_seconds_in_total_with_one_retry_of_3_minutes_30_seconds_by_default()
    {
        // SUB-491: a whole year can take minutes in tst. Each attempt stays under the ~230 second limit Azure App
        // Service puts on epr-common-data-api's requests.
        using var factory = new AclTestFactory();

        var options = ResilienceOptions(factory);

        Assert.Equal(TimeSpan.FromSeconds(430), options.TotalRequestTimeout.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(210), options.AttemptTimeout.Timeout);
        Assert.Equal(1, options.Retry.MaxRetryAttempts);
        Assert.Equal(DelayBackoffType.Exponential, options.Retry.BackoffType);
        Assert.True(options.Retry.UseJitter);
    }

    [Fact]
    public void The_total_timeout_leaves_every_attempt_its_full_time()
    {
        // The first attempt and each retry can all run to the attempt timeout, so the total must cover them, or it
        // would cut the last attempt short. The rest of the total is room for the backoff between attempts.
        using var factory = new AclTestFactory();

        var options = ResilienceOptions(factory);

        var attempts = options.Retry.MaxRetryAttempts + 1;
        Assert.True(
            options.TotalRequestTimeout.Timeout > options.AttemptTimeout.Timeout * attempts,
            $"TotalRequestTimeout {options.TotalRequestTimeout.Timeout} must exceed {attempts} attempts of {options.AttemptTimeout.Timeout}");
    }
}
