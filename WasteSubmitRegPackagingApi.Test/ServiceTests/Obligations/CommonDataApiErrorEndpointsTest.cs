using System.Net;
using System.Text.Json;
using static WasteSubmitRegPackagingApi.Test.Support.CommonDataApiTestApp;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Obligations;

/// <summary>
/// What both producer material totals endpoints do when epr-common-data-api answers straight away, but with an error:
/// through the real <c>CommonDataApiApprovedSubmissionsProvider</c> and its resilience pipeline. The pipeline retries
/// transient failures (5xx, 408 and 429); anything else fails at once. Either way the caller gets a 500 problem
/// response that says nothing about the upstream. An upstream that doesn't answer in time is in
/// <see cref="CommonDataApiTimeoutTest"/>: only that is a 504.
/// </summary>
public class CommonDataApiErrorEndpointsTest
{
    private const string Row = """
        [{ "submitterType": "ComplianceScheme", "submitterId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "organisationId": "22222222-2222-4222-8222-222222222222", "packagingMaterial": "PL", "packagingMaterialWeightKg": 1000 }]
        """;

    // epr-common-data-api answers 400 for a year it can't read, and 404 when it has no such route.
    public static TheoryData<string, HttpStatusCode> PermanentFailures => new()
    {
        { BySubmitter, HttpStatusCode.BadRequest },
        { OneSubmitter, HttpStatusCode.BadRequest },
        { BySubmitter, HttpStatusCode.NotFound },
        { OneSubmitter, HttpStatusCode.NotFound }
    };

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task A_transient_upstream_failure_is_retried_as_configured_then_is_a_500(string endpoint)
    {
        // Which statuses count as transient is the resilience library's rule, so one stands for them all.
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { Statuses = [HttpStatusCode.InternalServerError] };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        await AssertInternalServerError(response, cancellationToken);
        Assert.Equal(ResilienceOptions(factory).Retry.MaxRetryAttempts + 1, commonDataApi.Calls);
    }

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task An_upstream_504_status_is_a_500_not_a_timeout(string endpoint)
    {
        // The upstream answered, so it didn't time out: the caller gets the same 500 as for any other failure.
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { Statuses = [HttpStatusCode.GatewayTimeout] };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        await AssertInternalServerError(response, cancellationToken);
    }

    [Theory]
    [MemberData(nameof(PermanentFailures))]
    public async Task A_permanent_upstream_failure_is_not_retried_and_is_a_500(string endpoint, HttpStatusCode upstreamStatus)
    {
        // A 404 here is what the one-submitter endpoint gets from an epr-common-data-api without the
        // single-organisation route.
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { Statuses = [upstreamStatus] };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        await AssertInternalServerError(response, cancellationToken);
        Assert.Equal(1, commonDataApi.Calls);
    }

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task A_transient_failure_followed_by_an_answer_returns_the_answer(string endpoint)
    {
        // The retry on a failed status; CommonDataApiTimeoutTest has the retry on a timed-out attempt.
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi
        {
            Statuses = [HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK],
            Body = Row
        };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, commonDataApi.Calls);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(1, json.RootElement.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task An_answer_that_is_not_json_is_a_500_and_is_not_retried(string endpoint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { Body = "<html>not json</html>" };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        await AssertInternalServerError(response, cancellationToken);
        Assert.Equal(1, commonDataApi.Calls);
    }

    [Theory]
    [MemberData(nameof(Endpoints), MemberType = typeof(CommonDataApiTestApp))]
    public async Task No_content_from_the_upstream_is_empty_items(string endpoint)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var commonDataApi = new FakeCommonDataApi { Statuses = [HttpStatusCode.NoContent] };
        await using var factory = AppWith(commonDataApi);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync(endpoint, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"items":[]}""", await response.Content.ReadAsStringAsync(cancellationToken));
    }

    // The caller learns only that the request failed: no upstream status, URL or body.
    private static async Task AssertInternalServerError(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var problem = JsonDocument.Parse(body);
        Assert.Equal(500, problem.RootElement.GetProperty("status").GetInt32());
        Assert.DoesNotContain("common-data-api", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("approved-submissions", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("upstream detail", body, StringComparison.OrdinalIgnoreCase);
    }
}
