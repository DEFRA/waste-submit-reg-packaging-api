using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Http;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Packaging;

/// <summary>
/// The packaging workflow called over HTTP, as the frontend, the CDP uploader and the regulator frontend would, through
/// the real host, handlers and Postgres built from the changelog, on the periods it seeds. Only S3 is substituted:
/// every stored file has the same content.
/// Each test uses its own organisation, so they don't share a submission. Most use the shared host
/// (<see cref="ServiceFixture.App"/>). Needs Docker; skips without it.
/// The validation worker takes any file that is waiting, so the packaging tests on the database are one collection: they
/// don't run at the same time, and can't validate each other's files.
/// </summary>
[Collection("Packaging database")]
public sealed class PackagingSubmissionEndpointsTest(ServiceFixture fixture) : ServiceTestBase(fixture)
{
    // "July to December 2025".
    private const int PeriodId = 6;

    [Fact]
    public async Task A_period_with_no_upload_yet_has_no_submission()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);

        var response = await client.GetAsync(Tile(producer), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("packaging.not_started", await Code(response));
    }

    [Fact]
    public async Task A_first_submission_goes_from_upload_to_accepted()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);

        // The first upload creates the submission. Until a file is sent there is nothing to wait for.
        var upload = await StartUploadAsync(client, producer);
        using (var started = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct)))
        {
            Assert.Equal("InProgress", started.RootElement.GetProperty("status").GetString());
            Assert.Equal("UploadFile", started.RootElement.GetProperty("nextStep").GetString());
            Assert.Equal(JsonValueKind.Null, started.RootElement.GetProperty("cycle").GetProperty("latestFile").ValueKind);
        }

        // The uploader has the file and sends the browser back: the frontend says so, and waits.
        using (var waiting = await Json(await FileSentAsync(client, upload)))
        {
            Assert.Equal("AwaitFileCheck", waiting.RootElement.GetProperty("nextStep").GetString());
            Assert.Equal("Uploading", waiting.RootElement.GetProperty("cycle").GetProperty("latestFile").GetProperty("status").GetString());
        }

        // The uploader reports the file stored, and it is then validated: it passes.
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, upload.CallbackPath, Stored())).StatusCode);

        using (var checkedFile = await Json(await client.GetAsync(Tile(producer), Ct)))
        {
            var root = checkedFile.RootElement;
            Assert.Equal(upload.SubmissionId, root.GetProperty("id").GetGuid());
            Assert.Equal(2025, root.GetProperty("packagingYear").GetInt32());
            Assert.Equal(2026, root.GetProperty("registrationYear").GetInt32());
            Assert.Equal("SubmitToRegulator", root.GetProperty("nextStep").GetString());
            var cycle = root.GetProperty("cycle");
            Assert.Equal(1, cycle.GetProperty("cycleNumber").GetInt32());
            Assert.False(cycle.GetProperty("isResubmission").GetBoolean());
            var file = cycle.GetProperty("latestFile");
            Assert.Equal("Valid", file.GetProperty("status").GetString());
            Assert.Equal("packaging.csv", file.GetProperty("fileName").GetString());
            Assert.Equal(0, file.GetProperty("errorCount").GetInt32());
            // When the file was sent, which is the time a frontend shows as its upload time.
            Assert.Equal(JsonValueKind.String, file.GetProperty("sentAt").ValueKind);
            // Where the file is stored, and the callback secret, are not for the frontend.
            Assert.False(file.TryGetProperty("s3Key", out _));
            Assert.False(file.TryGetProperty("callbackToken", out _));
        }

        using (var submitted = await Json(await SubmitAsync(client, upload)))
        {
            Assert.Equal("SubmittedToRegulator", submitted.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, submitted.RootElement.GetProperty("nextStep").ValueKind);
            Assert.Equal(upload.FileId, submitted.RootElement.GetProperty("cycle").GetProperty("submittedFileId").GetGuid());
        }

        using var decided = await Json(await DecideAsync(app, upload.SubmissionId, "Accepted"));
        Assert.Equal("AcceptedByRegulator", decided.RootElement.GetProperty("status").GetString());
        Assert.Equal("Accepted", decided.RootElement.GetProperty("cycle").GetProperty("decision").GetString());
    }

    [Fact]
    public async Task A_second_upload_for_the_same_period_uses_the_same_submission()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);

        var first = await StartUploadAsync(client, producer);
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, first.CallbackPath, Stored())).StatusCode);
        var second = await StartUploadAsync(client, producer);

        Assert.Equal(first.SubmissionId, second.SubmissionId);
        Assert.NotEqual(first.FileId, second.FileId);
    }

    [Fact]
    public async Task Starting_an_upload_again_before_a_file_is_sent_gives_the_same_file_and_callback()
    {
        // The frontend starts an upload each time it shows the upload page, so a refresh must not add a file.
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);

        var first = await StartUploadAsync(client, producer);
        var second = await StartUploadAsync(client, producer);

        Assert.Equal(first, second);
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, second.CallbackPath, Stored())).StatusCode);
    }

    [Fact]
    public async Task Two_files_posted_for_one_file_row_keep_the_first_to_report_and_say_which_upload_it_was()
    {
        // The upload page is shown twice before either file is known to have been sent: in a second tab, or by another
        // user of the organisation. Both uploads have the same file row and callback. The first report is kept, the
        // second changes nothing, and uploadReference tells each caller whether the file kept is its own.
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var first = await StartUploadAsync(client, producer);
        var second = await StartUploadAsync(client, producer);
        Assert.Equal(first.CallbackPath, second.CallbackPath);

        var reportOfA = await CallbackAsync(app, first.CallbackPath, Stored("a.csv", "upload-a"));
        var reportOfB = await CallbackAsync(app, second.CallbackPath, Stored("b.csv", "upload-b"));

        Assert.Equal(HttpStatusCode.NoContent, reportOfA.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, reportOfB.StatusCode);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{first.SubmissionId}", Ct));
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal(first.FileId, file.GetProperty("id").GetGuid());
        Assert.Equal("a.csv", file.GetProperty("fileName").GetString());
        Assert.Equal("upload-a", file.GetProperty("uploadReference").GetString());
        Assert.Equal("SubmitToRegulator", body.RootElement.GetProperty("nextStep").GetString());
    }

    [Fact]
    public async Task A_resubmission_after_acceptance_needs_a_payment_reference_before_it_can_be_submitted()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        var complianceSchemeId = Guid.NewGuid();
        using var client = Client(app, producer);

        var first = await StartUploadAsync(client, producer, complianceSchemeId);
        await CallbackAsync(app, first.CallbackPath, Stored());
        await SubmitAsync(client, first);
        await DecideAsync(app, first.SubmissionId, "Accepted");

        // The next upload opens cycle 2, a resubmission.
        var second = await StartUploadAsync(client, producer, complianceSchemeId);
        await CallbackAsync(app, second.CallbackPath, Stored());

        var early = await SubmitAsync(client, second);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("packaging.step_not_available", await Code(early));

        var paid = await client.PostAsJsonAsync(
            $"/packaging/submissions/{second.SubmissionId}/resubmission-fee-payment", new { paymentReference = "PAY-123" }, Ct);

        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        using (var body = await Json(paid))
        {
            var cycle = body.RootElement.GetProperty("cycle");
            Assert.Equal(2, cycle.GetProperty("cycleNumber").GetInt32());
            Assert.True(cycle.GetProperty("isResubmission").GetBoolean());
            Assert.Equal("PAY-123", cycle.GetProperty("paymentReference").GetString());
            Assert.Equal("SubmitToRegulator", body.RootElement.GetProperty("nextStep").GetString());
        }

        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, second)).StatusCode);
    }

    [Fact]
    public async Task A_first_submission_has_no_fee_to_pay()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await CallbackAsync(app, upload.CallbackPath, Stored());

        var response = await client.PostAsJsonAsync(
            $"/packaging/submissions/{upload.SubmissionId}/resubmission-fee-payment",
            new { paymentReference = "PAY-123" }, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("packaging.step_not_available", await Code(response));
    }

    [Fact]
    public async Task A_file_the_uploader_rejects_is_recorded_and_the_producer_uploads_again()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);

        var callback = await CallbackAsync(app, upload.CallbackPath, new
        {
            uploadStatus = "ready",
            form = new
            {
                file = new
                {
                    fileStatus = "rejected",
                    filename = "packaging.csv",
                    hasError = true,
                    errorCode = "FILE_VIRUS",
                    errorMessage = "The selected file contains a virus"
                }
            },
            numberOfRejectedFiles = 1
        });

        Assert.Equal(HttpStatusCode.NoContent, callback.StatusCode);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("UploadFile", body.RootElement.GetProperty("nextStep").GetString());
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal("Rejected", file.GetProperty("status").GetString());
        Assert.Equal("FILE_VIRUS", file.GetProperty("rejectionCode").GetString());
        Assert.Equal(JsonValueKind.Null, file.GetProperty("uploadReference").ValueKind);
        Assert.DoesNotContain("contains a virus", body.RootElement.GetRawText());

        // The uploader's words are kept for the record.
        var recorded = await FileAsync(upload.FileId);
        Assert.Equal(("Rejected", "FILE_VIRUS", "The selected file contains a virus"), (recorded.Status, recorded.RejectionCode, recorded.RejectionReason));
        Assert.True(recorded.WasScanned);
        Assert.False(recorded.WasValidated);
    }

    [Theory]
    [InlineData("packaging.txt", "Rejected", "FILE_INVALID_TYPE")]
    [InlineData("packaging", "Rejected", "FILE_INVALID_TYPE")]
    [InlineData("packaging.csv.exe", "Rejected", "FILE_INVALID_TYPE")]
    [InlineData("Packaging Data.CSV", "Valid", null)]
    public async Task A_stored_file_is_only_kept_if_it_is_named_as_a_csv(string fileName, string status, string? rejectionCode)
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, upload);

        // The uploader accepted it: its declared type is one a CSV file can have.
        var callback = await CallbackAsync(app, upload.CallbackPath, Stored(fileName));

        Assert.Equal(HttpStatusCode.NoContent, callback.StatusCode);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal(status, file.GetProperty("status").GetString());
        Assert.Equal(rejectionCode, file.GetProperty("rejectionCode").GetString());
        Assert.Equal(
            rejectionCode is null ? "SubmitToRegulator" : "UploadFile",
            body.RootElement.GetProperty("nextStep").GetString());
    }

    [Theory]
    [InlineData("organisation_id,subsidiary_id\n100001,\n", "80")]
    [InlineData(Columns + "\n", "82")]
    [InlineData(Columns + "\n100001,,L,2025-H2,SO,HH,P1,OT,\"Cork,,,2500,,,R\n", "80")]
    public async Task A_stored_file_that_fails_validation_says_why_and_cannot_be_submitted(string content, string rejectionCode)
    {
        await using var app = App(new FakePackagingFileStore(content));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("FixErrors", body.RootElement.GetProperty("nextStep").GetString());
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal("Invalid", file.GetProperty("status").GetString());
        Assert.Equal(rejectionCode, file.GetProperty("rejectionCode").GetString());
        Assert.Equal(1, file.GetProperty("errorCount").GetInt32());
        Assert.Equal(0, file.GetProperty("warningCount").GetInt32());

        // One issue about the whole file, and why it failed, in words, for the record.
        Assert.Equal([("Error", rejectionCode, null, 1, "")], await IssuesAsync(upload.FileId));
        var recorded = await FileAsync(upload.FileId);
        Assert.Equal(("Invalid", rejectionCode), (recorded.Status, recorded.RejectionCode));
        Assert.False(string.IsNullOrEmpty(recorded.RejectionReason));
        Assert.True(recorded.WasScanned);
        Assert.True(recorded.WasValidated);

        var submit = await SubmitAsync(client, upload);
        Assert.Equal(HttpStatusCode.Conflict, submit.StatusCode);
        Assert.Equal("packaging.step_not_available", await Code(submit));
    }

    [Fact]
    public async Task A_callback_with_no_file_in_it_is_recorded_as_rejected_so_the_uploader_does_not_send_it_again()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);

        var callback = await CallbackAsync(app, upload.CallbackPath, new
        {
            uploadStatus = "ready",
            metadata = new { },
            form = new { },
            numberOfRejectedFiles = 0
        });

        Assert.Equal(HttpStatusCode.NoContent, callback.StatusCode);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("UploadFile", body.RootElement.GetProperty("nextStep").GetString());
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal("Rejected", file.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, file.GetProperty("rejectionCode").ValueKind);
    }

    [Fact]
    public async Task A_callback_with_the_wrong_token_is_refused_and_changes_nothing()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, upload);

        var callback = await CallbackAsync(app, $"/packaging/file-uploads/{upload.FileId}/scan-result/not-the-token", Stored());

        Assert.Equal(HttpStatusCode.NotFound, callback.StatusCode);
        Assert.Equal("packaging.file_not_found", await Code(callback));
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("AwaitFileCheck", body.RootElement.GetProperty("nextStep").GetString());
    }

    [Fact]
    public async Task A_repeated_callback_changes_nothing()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await CallbackAsync(app, upload.CallbackPath, Stored());

        var repeat = await CallbackAsync(app, upload.CallbackPath, Stored("another-name.csv"));

        Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("packaging.csv", body.RootElement.GetProperty("cycle").GetProperty("latestFile").GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task While_a_file_is_being_uploaded_another_upload_cannot_start()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, upload);

        var refused = await client.PostAsJsonAsync("/packaging/submissions/file-uploads",
            new { organisationId = producer.OrganisationId, submissionPeriodId = PeriodId }, Ct);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using (var problem = await Json(refused))
        {
            Assert.Equal("packaging.upload_in_progress", problem.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal(upload.SubmissionId, problem.RootElement.GetProperty("packagingSubmissionId").GetGuid());
        }

        // Its result ends the wait, and the producer can upload again.
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, upload.CallbackPath, Stored())).StatusCode);
        var next = await StartUploadAsync(client, producer);
        Assert.NotEqual(upload.FileId, next.FileId);
    }

    [Fact]
    public async Task An_upload_whose_result_does_not_come_in_time_is_failed_and_a_late_report_changes_nothing()
    {
        var clock = new AdjustableTimeProvider();
        await using var app = App().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, upload);

        clock.Advance(TimeSpan.FromSeconds(239));
        using (var waiting = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct)))
            Assert.Equal("AwaitFileCheck", waiting.RootElement.GetProperty("nextStep").GetString());

        // The time limit is 240 seconds from when the file was sent. A read shows the failure before anything saves it.
        clock.Advance(TimeSpan.FromSeconds(1));
        using (var timedOut = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct)))
        {
            Assert.Equal("UploadFile", timedOut.RootElement.GetProperty("nextStep").GetString());
            Assert.Equal("Failed", timedOut.RootElement.GetProperty("cycle").GetProperty("latestFile").GetProperty("status").GetString());
        }

        // The uploader's report comes too late: it is answered, so it isn't sent again, and ignored.
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, upload.CallbackPath, Stored())).StatusCode);

        using (var afterLateReport = await Json(await FileSentAsync(client, upload)))
        {
            var file = afterLateReport.RootElement.GetProperty("cycle").GetProperty("latestFile");
            Assert.Equal("Failed", file.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, file.GetProperty("fileName").ValueKind);
            Assert.Equal("UploadFile", afterLateReport.RootElement.GetProperty("nextStep").GetString());
        }

        var next = await StartUploadAsync(client, producer);
        Assert.NotEqual(upload.FileId, next.FileId);
    }

    [Fact]
    public async Task An_abandoned_upload_is_replaced_and_a_late_report_for_it_changes_nothing()
    {
        // The user was signed out when they sent the upload form, so the frontend can't say whether a file went to
        // the uploader. It shows the upload page again and abandons that upload. If a file did go, the uploader
        // still reports it: that report must not be recorded, nor taken for the result of the upload started since.
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var abandoned = await StartUploadAsync(client, producer);

        var next = await StartUploadAsync(client, producer, abandonedFileId: abandoned.FileId);

        Assert.NotEqual(abandoned.FileId, next.FileId);
        Assert.NotEqual(abandoned.CallbackPath, next.CallbackPath);

        Assert.Equal(HttpStatusCode.NoContent,
            (await CallbackAsync(app, abandoned.CallbackPath, Stored("late.csv", "upload-a"))).StatusCode);
        using (var afterLateReport = await Json(await client.GetAsync($"/packaging/submissions/{next.SubmissionId}", Ct)))
        {
            Assert.Equal("UploadFile", afterLateReport.RootElement.GetProperty("nextStep").GetString());
            Assert.Equal(JsonValueKind.Null, afterLateReport.RootElement.GetProperty("cycle").GetProperty("latestFile").ValueKind);
        }

        await CallbackAsync(app, next.CallbackPath, Stored("chosen-again.csv", "upload-b"));
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{next.SubmissionId}", Ct));
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal(next.FileId, file.GetProperty("id").GetGuid());
        Assert.Equal("chosen-again.csv", file.GetProperty("fileName").GetString());
        Assert.Equal("upload-b", file.GetProperty("uploadReference").GetString());
        Assert.Equal("SubmitToRegulator", body.RootElement.GetProperty("nextStep").GetString());
    }

    [Fact]
    public async Task Starting_an_upload_without_sending_a_file_leaves_the_checked_file_as_it_was()
    {
        // Showing the upload page starts an upload. Going back to it, or opening it and leaving, must not undo a file
        // that has already been checked.
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var checkedUpload = await StartUploadAsync(client, producer);
        await CallbackAsync(app, checkedUpload.CallbackPath, Stored());

        var started = await StartUploadAsync(client, producer);

        Assert.NotEqual(checkedUpload.FileId, started.FileId);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{checkedUpload.SubmissionId}", Ct));
        Assert.Equal("SubmitToRegulator", body.RootElement.GetProperty("nextStep").GetString());
        Assert.Equal(checkedUpload.FileId, body.RootElement.GetProperty("cycle").GetProperty("latestFile").GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, checkedUpload)).StatusCode);
    }

    [Fact]
    public async Task Only_the_submissions_own_producer_can_say_a_file_was_sent()
    {
        var app = Fixture.App;
        var owner = NewProducer();
        using var ownerClient = Client(app, owner);
        var upload = await StartUploadAsync(ownerClient, owner);
        using var other = Client(app, NewProducer());

        var body = new { fileId = upload.FileId };

        var forAnother = await other.PostAsJsonAsync($"/packaging/submissions/{upload.SubmissionId}/file-sent", body, Ct);
        var forNone = await ownerClient.PostAsJsonAsync($"/packaging/submissions/{Guid.NewGuid()}/file-sent", body, Ct);
        var withNoFile = await ownerClient.PostAsJsonAsync($"/packaging/submissions/{upload.SubmissionId}/file-sent", new { }, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, forAnother.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, forNone.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withNoFile.StatusCode);
    }

    [Fact]
    public async Task Asking_about_a_checked_file_again_does_not_mark_a_newer_upload_as_sent()
    {
        // The waiting page calls file-sent each time it asks. Back to an old waiting page, or one still open, must not
        // turn an upload that has only been started into one in progress.
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var checkedUpload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, checkedUpload);
        await CallbackAsync(app, checkedUpload.CallbackPath, Stored());
        var started = await StartUploadAsync(client, producer);

        using var body = await Json(await FileSentAsync(client, checkedUpload));

        Assert.Equal("SubmitToRegulator", body.RootElement.GetProperty("nextStep").GetString());
        Assert.Equal(checkedUpload.FileId, body.RootElement.GetProperty("cycle").GetProperty("latestFile").GetProperty("id").GetGuid());
        // Nothing is in progress, so the upload page can be shown again: it is offered the same unsent file.
        Assert.Equal(started, await StartUploadAsync(client, producer));
    }

    [Fact]
    public async Task Once_the_submission_has_gone_to_the_regulator_a_file_for_it_is_neither_sent_nor_stored()
    {
        // The upload page is open in a second tab when the checked file is submitted from the first.
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var checkedUpload = await StartUploadAsync(client, producer);
        await CallbackAsync(app, checkedUpload.CallbackPath, Stored());
        var openInAnotherTab = await StartUploadAsync(client, producer);
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, checkedUpload)).StatusCode);

        var sent = await client.PostAsJsonAsync(
            $"/packaging/submissions/{openInAnotherTab.SubmissionId}/file-sent", new { fileId = openInAnotherTab.FileId }, Ct);
        var report = await CallbackAsync(app, openInAnotherTab.CallbackPath, Stored("late.csv"));

        Assert.Equal(HttpStatusCode.Conflict, sent.StatusCode);
        Assert.Equal("packaging.upload_not_allowed", await Code(sent));
        Assert.Equal(HttpStatusCode.NoContent, report.StatusCode);
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{checkedUpload.SubmissionId}", Ct));
        Assert.Equal("SubmittedToRegulator", body.RootElement.GetProperty("status").GetString());
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        Assert.Equal(checkedUpload.FileId, file.GetProperty("id").GetGuid());
        Assert.Equal("packaging.csv", file.GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task A_producer_cannot_start_or_read_a_submission_for_another_organisation()
    {
        var app = Fixture.App;
        var owner = NewProducer();
        using var ownerClient = Client(app, owner);
        var upload = await StartUploadAsync(ownerClient, owner);
        using var other = Client(app, NewProducer());

        var start = await other.PostAsJsonAsync("/packaging/submissions/file-uploads",
            new { organisationId = owner.OrganisationId, submissionPeriodId = PeriodId }, Ct);
        var read = await other.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.Equal("packaging.not_your_organisation", await Code(read));
    }

    [Fact]
    public async Task A_client_with_only_the_read_scope_cannot_start_an_upload()
    {
        // The shared host, as a client with only the read scope: it can read, not write.
        var producer = NewProducer();
        using var readOnly = Client(producer, readOnly: true);

        var start = await readOnly.PostAsJsonAsync("/packaging/submissions/file-uploads",
            new { organisationId = producer.OrganisationId, submissionPeriodId = PeriodId }, Ct);
        var tile = await readOnly.GetAsync(Tile(producer), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, tile.StatusCode);
        Assert.Equal("packaging.not_started", await Code(tile));
    }

    [Fact]
    public async Task An_upload_for_a_period_that_does_not_exist_is_a_400()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);

        var response = await client.PostAsJsonAsync("/packaging/submissions/file-uploads",
            new { organisationId = producer.OrganisationId, submissionPeriodId = 99 }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("packaging.unknown_submission_period", await Code(response));
    }

    [Fact]
    public async Task Starting_an_upload_for_a_submission_that_is_with_the_regulator_is_refused_and_says_which_submission()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, upload)).StatusCode);

        var response = await client.PostAsJsonAsync("/packaging/submissions/file-uploads",
            new { organisationId = producer.OrganisationId, submissionPeriodId = PeriodId }, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = await Json(response);
        Assert.Equal("packaging.upload_not_allowed", body.RootElement.GetProperty("errorCode").GetString());
        // So the caller can show the submission the period already has.
        Assert.Equal(upload.SubmissionId, body.RootElement.GetProperty("packagingSubmissionId").GetGuid());
    }

    [Fact]
    public async Task A_file_can_be_submitted_without_a_name()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        var response = await client.PostAsJsonAsync(
            $"/packaging/submissions/{upload.SubmissionId}/submit", new { fileId = upload.FileId }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_producer_can_download_the_file_they_uploaded()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        var response = await client.GetAsync(FileContent(upload), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("packaging.csv", response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(Csv, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_file_that_was_not_stored_or_belongs_to_another_organisation_cannot_be_downloaded()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);

        // Started, and nothing stored for it yet.
        var notStored = await StartUploadAsync(client, producer);
        var missing = await client.GetAsync(FileContent(notStored), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("packaging.file_not_found", await Code(missing));

        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, notStored.CallbackPath, Stored())).StatusCode);
        using var other = Client(app, NewProducer());
        var forbidden = await other.GetAsync(FileContent(notStored), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal("packaging.not_your_organisation", await Code(forbidden));
    }

    // S3 is substituted, and gives any file the same content. So this checks where each reader looks for the file: in the
    // place the uploader reported, which each of them reads back from the database.
    [Fact]
    public async Task A_file_is_read_from_where_the_uploader_said_it_is()
    {
        // The tests in this class share a database, so a worker can read another test's file: this one is found by its name.
        var expected = new StoredFile($"{Guid.NewGuid()}.csv", "waste-submit-packaging-files", $"{Guid.NewGuid()}/{Guid.NewGuid()}");
        var fileStore = new FakePackagingFileStore(Csv);
        await using var app = App(fileStore);
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, upload);

        await CallbackAsync(app, upload.CallbackPath, Stored(expected.FileName, s3Key: expected.S3Key));
        AssertReadFromThere("validation");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(FileContent(upload), Ct)).StatusCode);
        AssertReadFromThere("the download");

        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, upload)).StatusCode);
        await RunWorkerAsync(app);
        AssertReadFromThere("writing its rows");

        void AssertReadFromThere(string reader)
        {
            var read = fileStore.TakeRead().Where(file => file.FileName == expected.FileName).Distinct().ToList();
            Assert.True(read is [var only] && only == expected, $"{reader} read: {string.Join("; ", read)}");
        }
    }

    [Fact]
    public async Task Every_column_of_a_submitted_file_is_written_under_its_own_name()
    {
        // No two values are the same, so one in another's column is seen.
        const string row = "100001,SUB1,L,2025-H2,SO,HDC,P1,OT,Cork,EN,SC,12,3400,56,G";
        await using var app = App(new FakePackagingFileStore($"{Columns}\n{row}\n"));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, upload)).StatusCode);

        await RunWorkerAsync(app);

        Assert.Equal(row.Split(','), await OnlyDataRowAsync(upload.FileId));
    }

    [Fact]
    public async Task The_rows_of_a_submitted_file_are_written_once_by_the_background_worker()
    {
        var app = Fixture.App;
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        // Nothing is written for a file that has only been checked.
        await RunWorkerAsync(app);
        Assert.Empty(await DataRowsAsync(upload.FileId));

        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, upload)).StatusCode);
        await RunWorkerAsync(app);

        var rows = await DataRowsAsync(upload.FileId);
        Assert.Equal(
            [(1, 100001, null, "PL", 2500L), (2, 100001, "SUB1", "GL", 12L)],
            rows);
        Assert.Equal((true, 0), await ExtractionAsync(upload.SubmissionId));

        // Running it again finds nothing to do, and the rows are still there once.
        await RunWorkerAsync(app);
        Assert.Equal(2, (await DataRowsAsync(upload.FileId)).Count);
    }

    // Validation refuses a file like these, so what is in S3 changes after it. The second is a packaging file whose
    // second row has a weight that is not a whole number: its first row is not kept either.
    [Theory]
    [InlineData("name,address\nA Producer,1 High Street\n")]
    [InlineData(
        "organisation_id,packaging_material,packaging_material_weight\n100001,PL,2500\n100001,GL,\"1,250\"\n")]
    public async Task A_submitted_file_that_cannot_be_written_is_tried_a_few_times_and_then_left(string content)
    {
        var fileStore = new FakePackagingFileStore(Csv);
        await using var app = App(fileStore);
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, upload)).StatusCode);
        fileStore.Content = content;

        await RunWorkerAsync(app);

        Assert.Empty(await DataRowsAsync(upload.FileId));
        Assert.Equal((false, PackagingDataExtractionWorker.MaxAttempts), await ExtractionAsync(upload.SubmissionId));

        // The submission itself is untouched: it is still with the regulator.
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("SubmittedToRegulator", body.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_file_with_errors_is_blocked_and_what_was_found_is_recorded()
    {
        await using var app = App(new FakePackagingFileStore(Columns + "\n" + Row("100001") + Row("12345") + Row("abc")));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        using (var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct)))
        {
            Assert.Equal("FixErrors", body.RootElement.GetProperty("nextStep").GetString());
            var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
            Assert.Equal("Invalid", file.GetProperty("status").GetString());
            Assert.Equal(2, file.GetProperty("errorCount").GetInt32());
            Assert.Equal(0, file.GetProperty("warningCount").GetInt32());
        }

        // One row for the rule, naming both rows that broke it.
        List<(string, string, string?, int, string)> expected = [("Error", "01", "organisation_id", 2, "2,3")];
        Assert.Equal(expected, await IssuesAsync(upload.FileId));
        Assert.Equal((2, 0), await IssueTotalsAsync(upload.FileId));

        // It can't be submitted.
        var submit = await SubmitAsync(client, upload);
        Assert.Equal(HttpStatusCode.Conflict, submit.StatusCode);
        Assert.Equal("packaging.step_not_available", await Code(submit));

        // A repeated callback records nothing more, and another file can be uploaded.
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, upload.CallbackPath, Stored())).StatusCode);
        Assert.Equal(expected, await IssuesAsync(upload.FileId));
        Assert.NotEqual(upload.FileId, (await StartUploadAsync(client, producer)).FileId);
    }

    [Fact]
    public async Task A_corrected_file_can_be_submitted_and_what_was_wrong_with_the_first_is_kept()
    {
        var fileStore = new FakePackagingFileStore(Columns + "\n" + Row("100001") + Row("12345"));
        await using var app = App(fileStore);
        var producer = NewProducer();
        using var client = Client(app, producer);
        var failed = await CheckedUploadAsync(app, client, producer);
        Assert.Equal(("FixErrors", "Invalid", null), await ProgressAsync(client, failed));

        fileStore.Content = Csv;
        var corrected = await CheckedUploadAsync(app, client, producer);

        Assert.Equal(failed.SubmissionId, corrected.SubmissionId);
        Assert.Equal(("SubmitToRegulator", "Valid", null), await ProgressAsync(client, corrected));
        Assert.Equal("Valid", (await FileAsync(corrected.FileId)).Status);
        Assert.Empty(await IssuesAsync(corrected.FileId));
        Assert.Equal((0, 0), await IssueTotalsAsync(corrected.FileId));

        Assert.Equal("Invalid", (await FileAsync(failed.FileId)).Status);
        Assert.Equal([("Error", "01", "organisation_id", 1, "2")], await IssuesAsync(failed.FileId));
        Assert.Equal((1, 0), await IssueTotalsAsync(failed.FileId));

        // Only the corrected file can go to the regulator.
        var submitFailed = await SubmitAsync(client, failed);
        Assert.Equal(HttpStatusCode.Conflict, submitFailed.StatusCode);
        Assert.Equal("packaging.file_not_current", await Code(submitFailed));
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(client, corrected)).StatusCode);
    }

    [Fact]
    public async Task A_file_with_errors_uploaded_after_a_valid_one_stops_either_being_submitted()
    {
        var fileStore = new FakePackagingFileStore(Csv);
        await using var app = App(fileStore);
        var producer = NewProducer();
        using var client = Client(app, producer);
        var valid = await CheckedUploadAsync(app, client, producer);
        Assert.Equal(("SubmitToRegulator", "Valid", null), await ProgressAsync(client, valid));

        fileStore.Content = Columns + "\n" + Row("12345");
        var withErrors = await CheckedUploadAsync(app, client, producer);

        Assert.Equal(("FixErrors", "Invalid", null), await ProgressAsync(client, withErrors));
        foreach (var upload in new[] { valid, withErrors })
        {
            var submit = await SubmitAsync(client, upload);
            Assert.Equal(HttpStatusCode.Conflict, submit.StatusCode);
            Assert.Equal("packaging.step_not_available", await Code(submit));
        }
    }

    [Fact]
    public async Task Every_row_in_error_is_recorded_however_many_and_the_total_on_the_file_is_right()
    {
        // More than EPR lists for a file (1,000).
        const int rowCount = 2_500;
        await using var app = App(new FakePackagingFileStore(Columns + "\n" + string.Concat(Enumerable.Repeat(Row("bad"), rowCount))));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        var issue = Assert.Single(await IssuesAsync(upload.FileId));
        Assert.Equal(("Error", "01", "organisation_id", rowCount), (issue.IssueType, issue.Code, issue.ColumnName, issue.IssueCount));
        Assert.Equal(string.Join(',', Enumerable.Range(1, rowCount)), issue.RowNumbers);
        Assert.Equal((rowCount, 0), await IssueTotalsAsync(upload.FileId));

        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal(rowCount, body.RootElement.GetProperty("cycle").GetProperty("latestFile").GetProperty("errorCount").GetInt32());
    }

    [Fact]
    public async Task A_file_that_is_not_packaging_data_is_blocked_with_one_error_about_the_whole_file()
    {
        await using var app = App(new FakePackagingFileStore("name,address\nA Producer,1 High Street\n"));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await CheckedUploadAsync(app, client, producer);

        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        Assert.Equal("FixErrors", body.RootElement.GetProperty("nextStep").GetString());
        Assert.Equal([("Error", "80", null, 1, "")], await IssuesAsync(upload.FileId));
        Assert.Equal((1, 0), await IssueTotalsAsync(upload.FileId));
    }

    [Fact]
    public async Task The_callback_is_answered_before_the_file_is_validated()
    {
        await using var app = App();
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);

        Assert.Equal(
            HttpStatusCode.NoContent, (await CallbackWithoutValidatingAsync(app, upload.CallbackPath, Stored())).StatusCode);
        Assert.Equal(("AwaitFileCheck", "Validating", null), await ProgressAsync(client, upload));

        await RunValidationAsync(app);
        Assert.Equal(("SubmitToRegulator", "Valid", null), await ProgressAsync(client, upload));
    }

    [Fact]
    public async Task A_file_that_could_not_be_fetched_is_tried_again()
    {
        await using var app = App(new FakePackagingFileStore(Csv, failures: 1));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);

        await CallbackAsync(app, upload.CallbackPath, Stored());
        Assert.Equal(("AwaitFileCheck", "Validating", null), await ProgressAsync(client, upload));

        await RunValidationAsync(app);
        Assert.Equal(("SubmitToRegulator", "Valid", null), await ProgressAsync(client, upload));
    }

    [Fact]
    public async Task A_file_that_can_never_be_fetched_is_rejected_after_a_few_tries_without_holding_up_others()
    {
        await using var broken = App(new FakePackagingFileStore(Csv, failures: int.MaxValue));
        var producer = NewProducer();
        using var client = Client(broken, producer);
        var upload = await StartUploadAsync(client, producer);
        await CallbackAsync(broken, upload.CallbackPath, Stored());

        // It has failed once, so a file that arrives after it goes first.
        await using (var working = App())
        {
            var otherProducer = NewProducer();
            using var otherClient = Client(working, otherProducer);
            var other = await StartUploadAsync(otherClient, otherProducer);
            await CallbackWithoutValidatingAsync(working, other.CallbackPath, Stored());
            Assert.True(await ValidationWorker(working).ValidateNextAsync(Ct));
            Assert.Equal(("SubmitToRegulator", "Valid", null), await ProgressAsync(otherClient, other));
        }

        for (var attempt = 2; attempt < SubmissionFile.MaxValidationAttempts; attempt++)
            await RunValidationAsync(broken);
        Assert.Equal(("AwaitFileCheck", "Validating", null), await ProgressAsync(client, upload));

        await RunValidationAsync(broken);
        Assert.Equal(("UploadFile", "Rejected", "FILE_UPLOAD_FAILED"), await ProgressAsync(client, upload));
        Assert.NotEqual(upload.FileId, (await StartUploadAsync(client, producer)).FileId);
    }

    [Fact]
    public async Task Two_workers_validate_a_file_once()
    {
        await using var app = App(new FakePackagingFileStore(Columns + "\n" + Row("12345")));
        var producer = NewProducer();
        using var client = Client(app, producer);
        var upload = await StartUploadAsync(client, producer);
        await CallbackWithoutValidatingAsync(app, upload.CallbackPath, Stored());

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunValidationAsync(app)));

        Assert.Equal([("Error", "01", "organisation_id", 1, "1")], await IssuesAsync(upload.FileId));
        Assert.Equal(("FixErrors", "Invalid", null), await ProgressAsync(client, upload));
    }

    private const string Columns = FakePackagingFileStore.Columns;

    private const string Csv = FakePackagingFileStore.PassingCsv;

    /// <summary>A row of a packaging file that is right but for its organisation id.</summary>
    private static string Row(string organisationId) => $"{organisationId},,L,2025-H2,SO,HH,P1,PL,,,,2500,,,R\n";

    /// <summary>An upload the uploader has stored and validation has passed: ready to submit.</summary>
    private static async Task<Upload> CheckedUploadAsync(
        WebApplicationFactory<Program> app, HttpClient client, ProducerUser producer)
    {
        var upload = await StartUploadAsync(client, producer);
        await FileSentAsync(client, upload);
        Assert.Equal(HttpStatusCode.NoContent, (await CallbackAsync(app, upload.CallbackPath, Stored())).StatusCode);
        return upload;
    }

    private static string FileContent(Upload upload) =>
        $"/packaging/submissions/{upload.SubmissionId}/files/{upload.FileId}/content";

    /// <summary>
    /// What the worker does on each tick: extract until nothing is waiting. The tests in a run share a database,
    /// so it also works through whatever earlier tests submitted.
    /// </summary>
    private static async Task RunWorkerAsync(WebApplicationFactory<Program> app)
    {
        var worker = app.Services.GetServices<IHostedService>().OfType<PackagingDataExtractionWorker>().Single();
        while (await worker.ExtractNextAsync(Ct))
        {
        }
    }

    private async Task<List<(int RowNumber, int? OrganisationId, string? SubsidiaryId, string? Material, long? Weight)>> DataRowsAsync(Guid fileId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionDetails.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT row_number, organisation_id, subsidiary_id, packaging_material, packaging_material_weight " +
            "FROM pkg_packaging_data_row WHERE submission_file_id = $1 ORDER BY row_number", connection)
        {
            Parameters = { new NpgsqlParameter { Value = fileId } }
        };

        var rows = new List<(int, int?, string?, string?, long?)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((
                reader.GetInt32(0),
                reader.IsDBNull(1) ? null : reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4)));
        }

        return rows;
    }

    /// <summary>The file's one row as it is stored: the value under each of <see cref="Columns"/>, in that order.</summary>
    private async Task<List<string?>> OnlyDataRowAsync(Guid fileId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionDetails.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM pkg_packaging_data_row WHERE submission_file_id = $1", connection)
        {
            Parameters = { new NpgsqlParameter { Value = fileId } }
        };

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var values = Enumerable.Range(0, reader.FieldCount)
            .Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString())
            .ToList();
        Assert.False(await reader.ReadAsync(Ct));

        return values;
    }

    /// <summary>The parts of the file's own row that the API doesn't give, or gives only for the latest file.</summary>
    private async Task<(string Status, string? RejectionCode, string? RejectionReason, bool WasScanned, bool WasValidated)> FileAsync(Guid fileId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionDetails.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT status, rejection_code, rejection_reason, scanned_at IS NOT NULL, validated_at IS NOT NULL " +
            "FROM pkg_submission_file WHERE id = $1", connection)
        {
            Parameters = { new NpgsqlParameter { Value = fileId } }
        };

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetBoolean(3), reader.GetBoolean(4));
    }

    /// <summary>The file's issues as they are stored: one for each rule it broke. The rows are joined with commas.</summary>
    private async Task<List<(string IssueType, string Code, string? ColumnName, int IssueCount, string RowNumbers)>> IssuesAsync(Guid fileId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionDetails.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT issue_type, code, column_name, issue_count, array_to_string(row_numbers, ',') " +
            "FROM pkg_submission_file_issue WHERE submission_file_id = $1 ORDER BY code", connection)
        {
            Parameters = { new NpgsqlParameter { Value = fileId } }
        };

        var issues = new List<(string, string, string?, int, string)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            issues.Add((
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetInt32(3), reader.GetString(4)));
        }

        return issues;
    }

    /// <summary>
    /// The totals on the file's row, having checked that they are what its issues add up to: the errors and warnings
    /// recorded on <c>pkg_submission_file</c> are the sums of <c>issue_count</c> in <c>pkg_submission_file_issue</c>.
    /// </summary>
    private async Task<(int Errors, int Warnings)> IssueTotalsAsync(Guid fileId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionDetails.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT f.error_count, f.warning_count, " +
            "COALESCE((SELECT SUM(i.issue_count) FROM pkg_submission_file_issue i " +
            "WHERE i.submission_file_id = f.id AND i.issue_type = 'Error'), 0)::int, " +
            "COALESCE((SELECT SUM(i.issue_count) FROM pkg_submission_file_issue i " +
            "WHERE i.submission_file_id = f.id AND i.issue_type = 'Warning'), 0)::int " +
            "FROM pkg_submission_file f WHERE f.id = $1", connection)
        {
            Parameters = { new NpgsqlParameter { Value = fileId } }
        };

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        var onTheFile = (reader.GetInt32(0), reader.GetInt32(1));
        Assert.Equal(onTheFile, (reader.GetInt32(2), reader.GetInt32(3)));

        return onTheFile;
    }

    /// <summary>Whether the submission's cycle has its data extracted, and how many tries have failed.</summary>
    private async Task<(bool Extracted, int Attempts)> ExtractionAsync(Guid submissionId)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionDetails.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT data_extracted_at IS NOT NULL, data_extract_attempts FROM pkg_submission_cycle WHERE packaging_submission_id = $1",
            connection)
        {
            Parameters = { new NpgsqlParameter { Value = submissionId } }
        };

        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return (reader.GetBoolean(0), reader.GetInt32(1));
    }

    private sealed record Upload(Guid SubmissionId, Guid FileId, string CallbackPath);

    private static async Task<Upload> StartUploadAsync(
        HttpClient client, ProducerUser producer, Guid? complianceSchemeId = null, Guid? abandonedFileId = null)
    {
        var response = await client.PostAsJsonAsync("/packaging/submissions/file-uploads",
            new { organisationId = producer.OrganisationId, complianceSchemeId, submissionPeriodId = PeriodId, abandonedFileId }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await Json(response);
        return new Upload(
            body.RootElement.GetProperty("packagingSubmissionId").GetGuid(),
            body.RootElement.GetProperty("fileId").GetGuid(),
            body.RootElement.GetProperty("callbackPath").GetString()!);
    }

    /// <summary>As the frontend's "checking" page calls, once the uploader has sent the browser back to it.</summary>
    private static async Task<HttpResponseMessage> FileSentAsync(HttpClient client, Upload upload)
    {
        var response = await client.PostAsJsonAsync(
            $"/packaging/submissions/{upload.SubmissionId}/file-sent", new { fileId = upload.FileId }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    /// <summary>The uploader's callback, then what the validation worker does on its next poll.</summary>
    private static async Task<HttpResponseMessage> CallbackAsync(WebApplicationFactory<Program> app, string callbackPath, object payload)
    {
        var response = await CallbackWithoutValidatingAsync(app, callbackPath, payload);
        await RunValidationAsync(app);
        return response;
    }

    private static PackagingFileValidationWorker ValidationWorker(WebApplicationFactory<Program> app) =>
        app.Services.GetServices<IHostedService>().OfType<PackagingFileValidationWorker>().Single();

    /// <summary>What the worker does on each poll: validate until nothing is waiting, or a try fails.</summary>
    private static async Task RunValidationAsync(WebApplicationFactory<Program> app)
    {
        while (await ValidationWorker(app).ValidateNextAsync(Ct))
        {
        }
    }

    private static async Task<(string? NextStep, string? FileStatus, string? RejectionCode)> ProgressAsync(HttpClient client, Upload upload)
    {
        using var body = await Json(await client.GetAsync($"/packaging/submissions/{upload.SubmissionId}", Ct));
        var file = body.RootElement.GetProperty("cycle").GetProperty("latestFile");
        return (
            body.RootElement.GetProperty("nextStep").GetString(),
            file.GetProperty("status").GetString(),
            file.GetProperty("rejectionCode").GetString());
    }

    /// <summary>As the CDP uploader calls: no API key and no user headers.</summary>
    private static async Task<HttpResponseMessage> CallbackWithoutValidatingAsync(
        WebApplicationFactory<Program> app, string callbackPath, object payload)
    {
        using var uploader = app.CreateClient();
        return await uploader.PostAsJsonAsync(callbackPath, payload, Ct);
    }

    /// <summary>The uploader's payload for a clean file (cdp-documentation, how-to/file-upload.md).</summary>
    private static object Stored(string fileName = "packaging.csv", string? uploadReference = null, string? s3Key = null) => new
    {
        uploadStatus = "ready",
        metadata = new { reference = "anything", uploadReference },
        form = new
        {
            file = new
            {
                fileId = Guid.NewGuid(),
                filename = fileName,
                contentType = "text/csv",
                fileStatus = "complete",
                contentLength = 5489,
                s3Key = s3Key ?? $"{Guid.NewGuid()}/{Guid.NewGuid()}",
                s3Bucket = "waste-submit-packaging-files"
            }
        },
        numberOfRejectedFiles = 0
    };

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, Upload upload) =>
        client.PostAsJsonAsync($"/packaging/submissions/{upload.SubmissionId}/submit",
            new { fileId = upload.FileId, submittedBy = "A Producer" }, Ct);

    private static async Task<HttpResponseMessage> DecideAsync(WebApplicationFactory<Program> app, Guid submissionId, string decision)
    {
        using var regulator = Client(app, new Dictionary<string, string>
        {
            [UserHeaders.UserId] = TestUsers.Regulator.UserId.ToString(),
            [UserHeaders.Type] = "Regulator"
        });

        var response = await regulator.PostAsJsonAsync($"/regulator/packaging/submissions/{submissionId}/decision", new { decision }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private static string Tile(ProducerUser producer) =>
        $"/packaging/submissions?organisationId={producer.OrganisationId}&submissionPeriodId={PeriodId}";

    private static ProducerUser NewProducer() => new(Guid.NewGuid(), Guid.NewGuid());

    /// <summary>A host of its own, for a test that needs a different file store or clock from the shared host.</summary>
    /// <param name="fileStore">What stands in for S3. By default, every file is one that passes validation.</param>
    private WebApplicationFactory<Program> App(IPackagingFileStore? fileStore = null)
    {
        var settings = new Dictionary<string, string?>(PostgresSettings.For(Fixture.ConnectionDetails))
        {
            [$"Acl:Clients:{AclTestFactory.ClientId}:Scopes:1"] = "write"
        };

        return new AclTestFactory(settings).WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.Replace(ServiceDescriptor.Scoped(_ => fileStore ?? new FakePackagingFileStore(Csv)))));
    }

    private static HttpClient Client(WebApplicationFactory<Program> app, ProducerUser producer) =>
        ServiceFixture.Client(app, producer);

    private static HttpClient Client(WebApplicationFactory<Program> app, Dictionary<string, string> userHeaders) =>
        ServiceFixture.Client(app, userHeaders);

    /// <summary>The real time, moved on by however much a test has waited.</summary>
    private sealed class AdjustableTimeProvider : TimeProvider
    {
        private TimeSpan _ahead = TimeSpan.Zero;

        public void Advance(TimeSpan by) => _ahead += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;
    }
}
