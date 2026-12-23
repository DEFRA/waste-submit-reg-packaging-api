using System.Net;
using WasteSubmitRegPackagingApi.Test.Support;
using static WasteSubmitRegPackagingApi.Test.Support.CommonDataApiTestApp;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Obligations;

/// <summary>
/// SUB-491: epr-common-data-api can take 2 minutes in tst, and CDP cuts Manage Obligations off after 60 seconds. The
/// call to epr-common-data-api must not be cancelled when the caller gives up, so it finishes and its answer is cached
/// for as long as epr-common-data-api's Cache-Control header says, and the caller's retry is answered from the cache.
/// These go through the real app: endpoint, provider, HTTP cache and resilience pipeline.
/// </summary>
[Collection(CapturedLogsCollection.Name)]
public class CommonDataApiCacheTest
{
    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task The_call_to_common_data_api_is_not_cancelled_when_the_caller_gives_up(string endpoint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var traceId = Guid.NewGuid().ToString();
        var commonDataApi = new FakeCommonDataApi { CacheControl = "max-age=3600", HoldAnswers = true };
        await using var factory = AppWith(commonDataApi, extraSettings: CapturedLogs.Settings);
        using var client = CreateAuthenticatedClient(factory);

        // As CDP cuts Manage Obligations off while epr-common-data-api is still working on the answer.
        using var cutOff = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Add("x-cdp-request-id", traceId);
        var first = client.SendAsync(request, cutOff.Token);
        await commonDataApi.FirstCallStarted.WaitAsync(cancellationToken);
        await cutOff.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        // The app logs the request once it has finished with it, so by then a cancellation would have reached the call.
        Assert.NotNull(await CapturedLogs.RequestCompleted(traceId, cancellationToken));
        Assert.Equal(0, commonDataApi.CancelledCalls);

        commonDataApi.Release();
        var retry = await client.GetAsync(endpoint, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(1, commonDataApi.Calls);
    }

    [Fact]
    public async Task A_call_nobody_is_waiting_for_still_ends_at_the_client_timeouts()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { HangingCalls = int.MaxValue };
        await using var factory = AppWith(commonDataApi, totalTimeout: "00:00:01", attemptTimeout: "00:00:00.4");
        using var client = CreateAuthenticatedClient(factory);

        using var cutOff = new CancellationTokenSource();
        var first = client.GetAsync(BySubmitter, cutOff.Token);
        await commonDataApi.FirstCallStarted.WaitAsync(cancellationToken);
        await cutOff.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        // Not by the caller, who has gone, but by the client's own timeouts.
        await commonDataApi.FirstCallCancelled.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
    }

    [Fact]
    public async Task A_caller_that_arrives_while_the_call_is_running_waits_for_it()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { CacheControl = "max-age=3600", HoldAnswers = true };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var first = client.GetAsync(BySubmitter, cancellationToken);
        await commonDataApi.FirstCallStarted.WaitAsync(cancellationToken);
        var second = client.GetAsync(BySubmitter, cancellationToken);

        // Time for the second caller to start a call of its own, if it were going to.
        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        Assert.Equal(1, commonDataApi.Calls);

        commonDataApi.Release();
        var responses = await Task.WhenAll(first, second);

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(1, commonDataApi.Calls);
    }

    [Fact]
    public async Task An_answer_is_reused_until_its_max_age_runs_out()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTime();
        var commonDataApi = new FakeCommonDataApi { CacheControl = "max-age=3600" };
        await using var factory = AppWith(commonDataApi, timeProvider: time);
        using var client = CreateAuthenticatedClient(factory);

        await client.GetAsync(BySubmitter, cancellationToken);
        time.Advance(TimeSpan.FromMinutes(59));
        await client.GetAsync(BySubmitter, cancellationToken);
        Assert.Equal(1, commonDataApi.Calls);

        time.Advance(TimeSpan.FromMinutes(2));
        await client.GetAsync(BySubmitter, cancellationToken);
        Assert.Equal(2, commonDataApi.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("max-age=0")]
    [InlineData("no-store")]
    [InlineData("no-cache, max-age=3600")]
    [InlineData("private, max-age=3600")]
    public async Task Nothing_is_reused_unless_the_header_allows_it(string? cacheControl)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { CacheControl = cacheControl };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        await client.GetAsync(BySubmitter, cancellationToken);
        await client.GetAsync(BySubmitter, cancellationToken);

        Assert.Equal(2, commonDataApi.Calls);
    }

    [Fact]
    public async Task An_error_is_not_reused_even_with_a_max_age()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        // A 404 is not retried, so each request makes exactly one call.
        var commonDataApi = new FakeCommonDataApi { CacheControl = "max-age=3600", Statuses = [HttpStatusCode.NotFound] };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        await client.GetAsync(BySubmitter, cancellationToken);
        await client.GetAsync(BySubmitter, cancellationToken);

        Assert.Equal(2, commonDataApi.Calls);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
