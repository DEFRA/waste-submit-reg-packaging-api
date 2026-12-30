using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Packaging;

/// <summary>
/// The test-only endpoint that deletes a test organisation's packaging submissions: what it deletes, and that it only
/// exists where both the setting and the environment allow it. The organisation lookup is a fake; the database is real.
/// </summary>
[Collection("Packaging database")]
public sealed class PackagingTestDataEndpointsTest(ServiceFixture fixture) : ServiceTestBase(fixture)
{
    private const string ReferenceNumber = "100001";
    private const string Url = $"/admin/packaging/submissions/{ReferenceNumber}";

    private static readonly DateTimeOffset s_now = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_submission_of_the_organisation_is_deleted_and_other_organisations_are_kept()
    {
        var organisation = NewProducer();
        var other = NewProducer();
        await SaveSubmittedAsync(organisation, submissionPeriodId: 5);
        await SaveSubmittedAsync(organisation, submissionPeriodId: 6);
        await SaveSubmittedAsync(organisation, submissionPeriodId: 6, complianceSchemeId: Guid.NewGuid());
        await SaveSubmittedAsync(other, submissionPeriodId: 6);
        await using var app = App(Finds(organisation));

        var response = await ServiceFixture.Client(app).DeleteAsync(Url, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await Json(response);
        Assert.Equal(3, body.RootElement.GetProperty("deletedSubmissions").GetInt32());
        Assert.Equal(new RowCounts(0, 0, 0, 0, 0), await RowsAsync(organisation));
        Assert.Equal(new RowCounts(1, 1, 1, 1, 1), await RowsAsync(other));
    }

    [Fact]
    public async Task An_organisation_with_no_submissions_is_a_200_with_none_deleted()
    {
        await using var app = App(Finds(NewProducer()));

        var response = await ServiceFixture.Client(app).DeleteAsync(Url, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await Json(response);
        Assert.Equal(0, body.RootElement.GetProperty("deletedSubmissions").GetInt32());
    }

    [Fact]
    public async Task A_reference_number_the_lookup_does_not_find_is_a_404_and_nothing_is_deleted()
    {
        var organisation = NewProducer();
        await SaveSubmittedAsync(organisation, submissionPeriodId: 6);
        await using var app = App(new FakeWasteOrganisations(HttpStatusCode.NotFound));

        var response = await ServiceFixture.Client(app).DeleteAsync(Url, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("packaging.organisation_not_found", await Code(response));
        Assert.Equal(new RowCounts(1, 1, 1, 1, 1), await RowsAsync(organisation));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task A_lookup_that_fails_is_an_error_not_a_404_and_nothing_is_deleted(HttpStatusCode status, string answer)
    {
        var organisation = NewProducer();
        await SaveSubmittedAsync(organisation, submissionPeriodId: 6);
        await using var app = App(new FakeWasteOrganisations(status, answer));

        var response = await ServiceFixture.Client(app).DeleteAsync(Url, Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(new RowCounts(1, 1, 1, 1, 1), await RowsAsync(organisation));
    }

    /// <summary>
    /// The prod safeguard. The setting is on in every case but the last, so it is the environment alone that stops it:
    /// prod, one that isn't listed, and none at all.
    /// </summary>
    [Theory]
    [InlineData("prod", "true")]
    [InlineData("PROD", "true")]
    [InlineData("ext-test", "true")]
    [InlineData("", "true")]
    [InlineData(null, "true")]
    [InlineData("test", "false")]
    public async Task Where_it_is_not_allowed_the_endpoint_does_not_exist(string? environment, string enabled)
    {
        var organisation = NewProducer();
        await SaveSubmittedAsync(organisation, submissionPeriodId: 6);
        var organisations = Finds(organisation);
        await using var app = App(organisations, environment, enabled);

        var response = await ServiceFixture.Client(app).DeleteAsync(Url, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(organisations.LastRequest);
        Assert.Equal(new RowCounts(1, 1, 1, 1, 1), await RowsAsync(organisation));
        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().GetAsync("/health", Ct)).StatusCode);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("dev")]
    [InlineData("test")]
    [InlineData("perf-test")]
    public async Task Where_it_is_allowed_the_organisation_is_looked_up_by_its_reference_number(string environment)
    {
        var organisations = Finds(NewProducer());
        await using var app = App(organisations, environment);

        var response = await ServiceFixture.Client(app).DeleteAsync(Url, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"https://stubs.test/waste-organisations/organisations/{ReferenceNumber}", organisations.LastRequest?.ToString());
    }

    [Fact]
    public async Task It_needs_the_write_scope()
    {
        // It isn't mapped in the host EndpointConventionsTest reads, so its policy is checked here.
        await using var app = App(Finds(NewProducer()));

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().DeleteAsync(Url, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ServiceFixture.Client(app, readOnly: true).DeleteAsync(Url, Ct)).StatusCode);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    public async Task A_reference_number_that_is_not_6_digits_is_a_404(string referenceNumber)
    {
        var organisations = Finds(NewProducer());
        await using var app = App(organisations);

        var response = await ServiceFixture.Client(app).DeleteAsync($"/admin/packaging/submissions/{referenceNumber}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(organisations.LastRequest);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("unpublished")]
    public async Task It_is_in_neither_openapi_document(string document)
    {
        await using var app = App(Finds(NewProducer()));

        var openApi = await app.CreateClient().GetStringAsync($"/openapi/{document}.json", Ct);

        Assert.DoesNotContain("/admin/", openApi);
    }

    [Fact]
    public async Task Rows_a_background_worker_is_still_writing_are_waited_for_and_deleted_too()
    {
        var organisation = NewProducer();
        var fileId = await SaveSubmittedAsync(organisation, submissionPeriodId: 6);
        await using var app = App(Finds(organisation));

        // As the extraction worker does: it holds the cycle while it writes the file's rows.
        await using var worker = CreateContext();
        await using var transaction = await worker.Database.BeginTransactionAsync(Ct);
        await worker.Database.ExecuteSqlAsync(
            $"SELECT id FROM pkg_submission_cycle WHERE submitted_file_id = {fileId} FOR UPDATE", Ct);

        var delete = ServiceFixture.Client(app).DeleteAsync(Url, Ct);
        await WaitUntilBlockedAsync();
        await worker.Database.ExecuteSqlAsync(
            $"INSERT INTO pkg_packaging_data_row (submission_file_id, row_number) VALUES ({fileId}, 2)", Ct);
        await transaction.CommitAsync(Ct);

        Assert.Equal(HttpStatusCode.OK, (await delete).StatusCode);
        Assert.Equal(new RowCounts(0, 0, 0, 0, 0), await RowsAsync(organisation));
    }

    [Fact]
    public async Task A_submission_started_during_the_delete_is_kept_and_does_not_stop_it()
    {
        var organisation = NewProducer();
        var fileId = await SaveSubmittedAsync(organisation, submissionPeriodId: 6);
        await using var app = App(Finds(organisation));

        // Holds the delete part way through, once it has locked the submissions there were.
        await using var worker = CreateContext();
        await using var transaction = await worker.Database.BeginTransactionAsync(Ct);
        await worker.Database.ExecuteSqlAsync(
            $"SELECT id FROM pkg_submission_cycle WHERE submitted_file_id = {fileId} FOR UPDATE", Ct);

        var delete = ServiceFixture.Client(app).DeleteAsync(Url, Ct);
        await WaitUntilBlockedAsync();
        await SaveSubmittedAsync(organisation, submissionPeriodId: 5);
        await transaction.CommitAsync(Ct);

        var response = await delete;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await Json(response);
        Assert.Equal(1, body.RootElement.GetProperty("deletedSubmissions").GetInt32());
        Assert.Equal(new RowCounts(1, 1, 1, 1, 1), await RowsAsync(organisation));
    }

    /// <summary>Until the delete is waiting for the lock the test holds. The database is shared, so only its lock query counts.</summary>
    private async Task WaitUntilBlockedAsync()
    {
        await using var context = CreateContext();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var blocked = await context.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE wait_event_type = 'Lock' AND query LIKE '%pkg_submission_cycle%FOR UPDATE%'
                """).SingleAsync(Ct);
            if (blocked > 0)
                return;
            await Task.Delay(100, Ct);
        }

        Assert.Fail("The delete never waited for the worker's lock.");
    }

    /// <summary>A submission with a row in every table: its file was submitted, with a warning, and its rows written.</summary>
    private async Task<Guid> SaveSubmittedAsync(ProducerUser producer, int submissionPeriodId, Guid? complianceSchemeId = null)
    {
        var submission = PackagingSubmission.Start(
            producer, producer.OrganisationId, complianceSchemeId, submissionPeriodId, 2025, 2026, s_now);
        var file = submission.StartFileUpload(producer, "token", s_now).Value;
        submission.RecordFileStored(file, new StoredFile("packaging.csv", "bucket", "upload/file"), s_now);
        var check = new PackagingFileCheck([new PackagingFileIssue(PackagingIssueType.Warning, "59", "packaging_material_weight", [1])]);
        Assert.True(submission.RecordFileValidated(file, check, s_now).IsSuccess);
        Assert.True(submission.SubmitToRegulator(producer, file.Id, "A Producer", s_now).IsSuccess);

        await using var context = CreateContext();
        var repository = new PackagingSubmissionRepository(context);
        repository.Add(submission);
        Assert.True((await repository.SaveChangesAsync(Ct)).IsSuccess);
        repository.AddFileIssues(file.Id, check.Issues);
        Assert.True((await repository.SaveChangesAsync(Ct)).IsSuccess);
        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO pkg_packaging_data_row (submission_file_id, row_number) VALUES ({file.Id}, 1)", Ct);
        return file.Id;
    }

    private async Task<RowCounts> RowsAsync(ProducerUser producer)
    {
        await using var context = CreateContext();
        return await context.Database.SqlQuery<RowCounts>($"""
            WITH submission AS (SELECT id FROM pkg_packaging_submission WHERE organisation_id = {producer.OrganisationId}),
                 file AS (SELECT id FROM pkg_submission_file WHERE packaging_submission_id IN (SELECT id FROM submission))
            SELECT (SELECT count(*)::int FROM submission) AS submissions,
                   (SELECT count(*)::int FROM file) AS files,
                   (SELECT count(*)::int FROM pkg_submission_cycle WHERE packaging_submission_id IN (SELECT id FROM submission)) AS cycles,
                   (SELECT count(*)::int FROM pkg_submission_file_issue WHERE submission_file_id IN (SELECT id FROM file)) AS issues,
                   (SELECT count(*)::int FROM pkg_packaging_data_row WHERE submission_file_id IN (SELECT id FROM file)) AS data_rows
            """).SingleAsync(Ct);
    }

    private sealed record RowCounts(int Submissions, int Files, int Cycles, int Issues, int DataRows);

    private WebApplicationFactory<Program> App(
        FakeWasteOrganisations organisations, string? environment = "test", string enabled = "true")
    {
        var settings = new Dictionary<string, string?>(PostgresSettings.For(Fixture.ConnectionDetails))
        {
            [$"Acl:Clients:{AclTestFactory.ClientId}:Scopes:1"] = "write",
            ["PackagingTestData:DeleteEnabled"] = enabled,
            ["PackagingTestData:WasteOrganisationsBaseUrl"] = "https://stubs.test/waste-organisations"
        };

        return new AclTestFactory(settings).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(new CdpEnvironment(environment));
            services.AddHttpClient<IOrganisationLookup, WasteOrganisationsLookup>()
                .ConfigurePrimaryHttpMessageHandler(() => organisations);
        }));
    }

    private static FakeWasteOrganisations Finds(ProducerUser producer) => new(
        HttpStatusCode.OK,
        $$"""{ "organisationId": "{{producer.OrganisationId}}", "name": "Synthetic Producer Ltd", "nation": "England" }""");

    private static ProducerUser NewProducer() => new(Guid.NewGuid(), Guid.NewGuid());

    private PackagingDbContext CreateContext() => new(Fixture.Options<PackagingDbContext>());

    /// <summary>Stands in for the organisation lookup, with one answer to everything.</summary>
    private sealed class FakeWasteOrganisations(HttpStatusCode status, string answer = "") : HttpMessageHandler
    {
        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json")
            });
        }
    }
}