using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.SubmissionPeriods;

/// <summary>
/// The submission periods endpoints called over HTTP through the real host, handlers and SQL, on the periods the
/// changelog seeds. Only the clock is replaced, because what a submitter can see depends on the date. Every rule
/// for who sees what, and when, is in SubmissionPeriodsDatabaseTest. Needs Docker; skips without it.
/// </summary>
public sealed class SubmissionPeriodsEndpointsTest(ChangelogDatabase database) : IClassFixture<ChangelogDatabase>
{
    // 15 December 2026: everything up to July to December 2026 is visible; that one isn't open until 1 January 2027.
    private static readonly DateTimeOffset s_midDecember2026 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_packaging_submission_period_is_returned_with_its_data_periods()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync("/submission-periods/packaging", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var period = body.RootElement.GetProperty("items")[0];
        Assert.Equal(1, period.GetProperty("id").GetInt32());
        Assert.Equal("January to June 2023", period.GetProperty("name").GetString());
        Assert.Equal(2023, period.GetProperty("year").GetInt32());
        Assert.Equal(2024, period.GetProperty("registrationYear").GetInt32());
        Assert.NotEqual(0, period.GetProperty("dataCollectionPeriods").GetArrayLength());
    }

    [Fact]
    public async Task Without_a_submitter_type_it_is_a_400_that_names_the_missing_field()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync("/submission-periods/packaging-tiles", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = problem.RootElement;
        Assert.Equal("validation-error", root.GetProperty("errorCode").GetString());
        var field = Assert.Single(root.GetProperty("fieldErrors").EnumerateArray());
        Assert.Equal(("submitterType", "missing"), (field.GetProperty("name").GetString(), field.GetProperty("errorCode").GetString()));
        // The framework's own field messages stay, so nothing that reads them breaks.
        Assert.True(root.GetProperty("errors").TryGetProperty("SubmitterType", out _), root.ToString());
    }

    [Theory]
    // Not one of the enum's names, so the request can't be read at all.
    [InlineData("submitterType=Regulator", "invalid-request", null)]
    // A number binds to the enum, so it has to be checked against the enum's values.
    [InlineData("submitterType=7", "validation-error", "submitterType")]
    [InlineData("submitterType=DirectProducer&producerSize=7", "validation-error", "producerSize")]
    public async Task An_unknown_submitter_type_or_producer_size_is_a_400(string query, string errorCode, string? invalidField)
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync($"/submission-periods/packaging-tiles?{query}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var root = problem.RootElement;
        Assert.Equal(errorCode, root.GetProperty("errorCode").GetString());
        if (invalidField is not null)
        {
            var field = Assert.Single(root.GetProperty("fieldErrors").EnumerateArray());
            Assert.Equal((invalidField, "invalid"), (field.GetProperty("name").GetString(), field.GetProperty("errorCode").GetString()));
        }
    }

    [Fact]
    public async Task A_business_rule_400_carries_its_own_error_code()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync(
            "/submission-periods/packaging-tiles?submitterType=ComplianceScheme&producerSize=Large", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            "submission_periods.producer_size_not_for_compliance_schemes",
            problem.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task A_small_producer_gets_the_periods_that_accept_P0_as_tiles()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync(
            "/submission-periods/packaging-tiles?submitterType=DirectProducer&producerSize=Small", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var items = body.RootElement.GetProperty("items");
        Assert.Equal(
            ["July to December 2026", "July to December 2025", "July to December 2024"],
            items.EnumerateArray().Select(tile => tile.GetProperty("name").GetString()));

        var newest = items[0];
        // "July to December 2026": the id a frontend sends to start an upload.
        Assert.Equal(8, newest.GetProperty("id").GetInt32());
        Assert.False(newest.GetProperty("isOpen").GetBoolean());
        var dataPeriod = Assert.Single(newest.GetProperty("dataCollectionPeriods").EnumerateArray());
        Assert.Equal("2026-P0", dataPeriod.GetProperty("code").GetString());
        Assert.Equal("P0", dataPeriod.GetProperty("shortCode").GetString());
        Assert.Equal("Small", dataPeriod.GetProperty("producerSize").GetString());
        Assert.Equal("2026-01-01", dataPeriod.GetProperty("startDate").GetString());
    }

    [Fact]
    public async Task A_name_returns_that_one_period_with_its_dates_in_UK_time()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync(
            "/submission-periods/packaging-tiles?submitterType=ComplianceScheme&name=July%20to%20December%202026", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var tile = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("July to December 2026", tile.GetProperty("name").GetString());
        // Midnight on 1 January is winter in the UK (+00:00). The deadline, in April, is summer time (+01:00).
        Assert.Equal("2027-01-01T00:00:00+00:00", tile.GetProperty("openingDate").GetString());
        Assert.EndsWith("+01:00", tile.GetProperty("deadlineDate").GetString());
        Assert.Equal(
            ["P0", "H2"],
            tile.GetProperty("dataCollectionPeriods").EnumerateArray().Select(d => d.GetProperty("shortCode").GetString()));
    }

    [Fact]
    public async Task A_name_the_submitter_cannot_see_yet_returns_no_items()
    {
        // January to June 2027 isn't visible until June 2027.
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync(
            "/submission-periods/packaging-tiles?submitterType=DirectProducer&name=January%20to%20June%202027", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, body.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_success_may_be_cached_privately_for_5_minutes()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync("/submission-periods/packaging-tiles?submitterType=DirectProducer", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(TimeSpan.FromMinutes(5), response.Headers.CacheControl?.MaxAge);
    }

    [Fact]
    public async Task An_error_is_not_cached()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        await using var factory = App();
        using var client = Client(factory);

        var response = await client.GetAsync("/submission-periods/packaging-tiles", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.CacheControl?.MaxAge);
    }

    private WebApplicationFactory<Program> App() =>
        new AclTestFactory(PostgresSettings.For(database.ConnectionDetails)).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(s_midDecember2026));
            }));

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = AclTestFactory.Basic(AclTestFactory.ClientId, AclTestFactory.Secret);
        return client;
    }
}
