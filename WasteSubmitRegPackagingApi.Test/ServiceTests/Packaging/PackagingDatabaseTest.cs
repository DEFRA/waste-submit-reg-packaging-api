using Microsoft.EntityFrameworkCore;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;
using WasteSubmitRegPackaging.SharedKernel.Infrastructure.Persistence;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackagingApi.Test.ServiceTests.Packaging;

/// <summary>
/// Saves and reloads a packaging submission through EF on a Postgres built from the real Liquibase changelog, which
/// proves the C# mapping and the changesets agree, and checks the rules the database holds. Needs Docker; skips
/// without it.
/// </summary>
public sealed class PackagingDatabaseTest(ChangelogDatabase database) : IClassFixture<ChangelogDatabase>
{
    private static readonly DateTimeOffset s_now = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    // A file that only has warnings, so it can still be submitted: a rule that warns, broken on four rows.
    private static readonly PackagingFileCheck s_fourWarnings =
        new([new PackagingFileIssue(PackagingIssueType.Warning, "59", "packaging_material_weight", [1, 2, 3, 4])]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_resubmission_round_trips_with_its_files_cycles_and_outbox()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var submission = Accepted(NewProducer());
        var file = submission.StartFileUpload(TestUsers.Producer, "token-2", s_now.AddMinutes(10)).Value;
        submission.RecordFileStored(file, new StoredFile("second.csv", "bucket", "upload/second"), s_now.AddMinutes(11));
        Assert.True(submission.RecordFileValidated(file, s_fourWarnings, s_now.AddMinutes(12)).IsSuccess);
        Assert.True(submission.RecordResubmissionFeePayment("PAY-123", s_now.AddMinutes(13)).IsSuccess);

        await using (var context = CreateContext())
        {
            context.PackagingSubmissions.Add(submission);
            await context.SaveChangesAsync(Ct);
        }

        await using var read = CreateContext();
        var loaded = await read.PackagingSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id, Ct);

        Assert.Equal(PackagingSubmissionStatus.InProgress, loaded.Status);
        Assert.Equal(2, loaded.Cycles.Count);
        Assert.Equal(2, loaded.Files.Count);
        Assert.Equal(PackagingRegulatorDecision.Accepted, loaded.Cycles.Single(c => c.CycleNumber == 1).Decision);
        Assert.True(loaded.CurrentCycle.IsResubmission);
        Assert.Equal("PAY-123", loaded.CurrentCycle.PaymentReference);
        Assert.Equal(s_now.AddMinutes(12), loaded.LatestFile!.ValidatedAt);
        Assert.Equal(("second.csv", "upload/second", 4), (loaded.LatestFile!.FileName, loaded.LatestFile.S3Key, loaded.LatestFile.WarningCount));
        Assert.Equal(PackagingNextStep.SubmitToRegulator, loaded.NextStep(s_now.AddMinutes(12)));

        // Started, submitted, decided: each domain event is in the outbox, saved with the submission.
        var outbox = await read.Database
            .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pkg_outbox_message WHERE payload ->> 'packagingSubmissionId' = {submission.Id.Value.ToString()}")
            .SingleAsync(Ct);
        Assert.Equal(3, outbox);
    }

    [Fact]
    public async Task An_upload_that_was_sent_and_timed_out_round_trips_as_failed()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var submission = Started(NewProducer());
        submission.RecordFileSent(submission.Files.Single().Id, s_now.AddMinutes(1), TimeSpan.FromMinutes(4));
        Assert.True(submission.FailUploadIfTimedOut(s_now.AddMinutes(5)));

        await using (var context = CreateContext())
        {
            context.PackagingSubmissions.Add(submission);
            await context.SaveChangesAsync(Ct);
        }

        await using var read = CreateContext();
        var loaded = await read.PackagingSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id, Ct);

        var file = loaded.LatestFile!;
        Assert.Equal(PackagingFileStatus.Failed, file.Status);
        Assert.Equal(s_now.AddMinutes(1), file.SentAt);
        Assert.Equal(s_now.AddMinutes(5), file.TimesOutAt);
        Assert.Equal(PackagingNextStep.UploadFile, loaded.NextStep(s_now.AddMinutes(5)));
    }

    [Fact]
    public async Task A_submitter_has_one_submission_for_a_period_even_with_no_compliance_scheme()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var producer = NewProducer();

        await using var first = CreateContext();
        var firstRepository = new PackagingSubmissionRepository(first);
        firstRepository.Add(Started(producer));
        Assert.True((await firstRepository.SaveChangesAsync(Ct)).IsSuccess);

        await using var second = CreateContext();
        var secondRepository = new PackagingSubmissionRepository(second);
        secondRepository.Add(Started(producer));
        var saved = await secondRepository.SaveChangesAsync(Ct);

        Assert.Equal("packaging.concurrent_change", saved.Error?.Code);
    }

    /// <summary>
    /// Two requests load the same submission, with a valid file ready to submit. One submits it and the other starts
    /// a new upload. Whichever saves second must be refused: otherwise the file submitted is not the latest file.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upload_and_a_submit_that_overlap_cannot_both_be_saved(bool submitSavesFirst)
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var producer = NewProducer();
        var submission = Started(producer);
        var file = submission.Files.Single();
        submission.RecordFileStored(file, new StoredFile("first.csv", "bucket", "upload/first"), s_now.AddMinutes(1));
        Assert.True(submission.RecordFileValidated(file, PackagingFileCheck.Passed, s_now.AddMinutes(1)).IsSuccess);
        await using (var context = CreateContext())
        {
            context.PackagingSubmissions.Add(submission);
            await context.SaveChangesAsync(Ct);
        }

        await using var submitContext = CreateContext();
        await using var uploadContext = CreateContext();
        var submitRepository = new PackagingSubmissionRepository(submitContext);
        var uploadRepository = new PackagingSubmissionRepository(uploadContext);
        var toSubmit = (await submitRepository.GetAsync(submission.Id, Ct))!;
        var toUpload = (await uploadRepository.GetAsync(submission.Id, Ct))!;

        // Each request checks its rule against what it loaded, before the other has saved.
        Assert.True(toSubmit.SubmitToRegulator(producer, file.Id, "A Producer", s_now.AddMinutes(2)).IsSuccess);
        Assert.True(toUpload.StartFileUpload(producer, "token-2", s_now.AddMinutes(2)).IsSuccess);

        var (first, second) = submitSavesFirst ? (submitRepository, uploadRepository) : (uploadRepository, submitRepository);
        var firstSaved = await first.SaveChangesAsync(Ct);
        var secondSaved = await second.SaveChangesAsync(Ct);

        Assert.True(firstSaved.IsSuccess, firstSaved.Error?.Code);
        Assert.Equal("packaging.concurrent_change", secondSaved.Error?.Code);

        await using var read = CreateContext();
        var loaded = await read.PackagingSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id, Ct);
        Assert.Equal(submitSavesFirst ? 1 : 2, loaded.Files.Count);
        Assert.Equal(loaded.Files.Count, loaded.UploadCount);
        Assert.Equal(
            submitSavesFirst ? PackagingSubmissionStatus.SubmittedToRegulator : PackagingSubmissionStatus.InProgress,
            loaded.Status);
    }

    /// <summary>
    /// Two requests load the same submission, with a valid file ready to submit and a new upload started but not sent.
    /// One submits the valid file; the other says the new upload's file was sent, which makes it the latest file.
    /// Whichever saves second must be refused: otherwise the file submitted is not the latest file.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_being_sent_and_a_submit_that_overlap_cannot_both_be_saved(bool submitSavesFirst)
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var producer = NewProducer();
        var submission = Started(producer);
        var checkedFile = submission.Files.Single();
        submission.RecordFileStored(checkedFile, new StoredFile("first.csv", "bucket", "upload/first"), s_now.AddMinutes(1));
        Assert.True(submission.RecordFileValidated(checkedFile, PackagingFileCheck.Passed, s_now.AddMinutes(1)).IsSuccess);
        var newUpload = submission.StartFileUpload(producer, "token-2", s_now.AddMinutes(2)).Value;
        await using (var context = CreateContext())
        {
            context.PackagingSubmissions.Add(submission);
            await context.SaveChangesAsync(Ct);
        }

        await using var submitContext = CreateContext();
        await using var sentContext = CreateContext();
        var submitRepository = new PackagingSubmissionRepository(submitContext);
        var sentRepository = new PackagingSubmissionRepository(sentContext);
        var toSubmit = (await submitRepository.GetAsync(submission.Id, Ct))!;
        var toSend = (await sentRepository.GetAsync(submission.Id, Ct))!;

        // Each request checks its rule against what it loaded, before the other has saved.
        Assert.True(toSubmit.SubmitToRegulator(producer, checkedFile.Id, "A Producer", s_now.AddMinutes(3)).IsSuccess);
        Assert.True(toSend.RecordFileSent(newUpload.Id, s_now.AddMinutes(3), TimeSpan.FromMinutes(4)).IsSuccess);

        var (first, second) = submitSavesFirst ? (submitRepository, sentRepository) : (sentRepository, submitRepository);
        var firstSaved = await first.SaveChangesAsync(Ct);
        var secondSaved = await second.SaveChangesAsync(Ct);

        Assert.True(firstSaved.IsSuccess, firstSaved.Error?.Code);
        Assert.Equal("packaging.concurrent_change", secondSaved.Error?.Code);

        await using var read = CreateContext();
        var loaded = await read.PackagingSubmissions.AsNoTracking().SingleAsync(s => s.Id == submission.Id, Ct);
        Assert.Equal(
            submitSavesFirst ? PackagingSubmissionStatus.SubmittedToRegulator : PackagingSubmissionStatus.InProgress,
            loaded.Status);
        Assert.Equal(submitSavesFirst, loaded.Files.Single(f => f.Id == newUpload.Id).IsNotSent);
    }

    /// <summary>The uploader can repeat its callback while the first is still being validated.</summary>
    [Fact]
    public async Task Two_requests_that_validate_the_same_file_record_its_issues_once()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var submission = Started(NewProducer());
        var fileId = submission.Files.Single().Id;
        submission.RecordFileStored(submission.Files.Single(), new StoredFile("first.csv", "bucket", "upload/first"), s_now.AddMinutes(1));
        await using (var context = CreateContext())
        {
            context.PackagingSubmissions.Add(submission);
            await context.SaveChangesAsync(Ct);
        }

        var check = new PackagingFileCheck([new PackagingFileIssue(PackagingIssueType.Error, "01", "organisation_id", [1, 3])]);
        await using var firstContext = CreateContext();
        await using var secondContext = CreateContext();
        var repositories = new[] { new PackagingSubmissionRepository(firstContext), new PackagingSubmissionRepository(secondContext) };
        foreach (var repository in repositories)
        {
            var loaded = (await repository.GetAsync(submission.Id, Ct))!;
            Assert.True(loaded.RecordFileValidated(loaded.Files.Single(), check, s_now.AddMinutes(2)).IsSuccess);
            repository.AddFileIssues(fileId, check.Issues);
        }

        Assert.True((await repositories[0].SaveChangesAsync(Ct)).IsSuccess);
        Assert.Equal("packaging.concurrent_change", (await repositories[1].SaveChangesAsync(Ct)).Error?.Code);

        // What the first saved is there once, with every row: the list of rows comes back as it was written.
        await using var read = CreateContext();
        var issue = await read.SubmissionFileIssues.SingleAsync(issue => issue.SubmissionFileId == fileId, Ct);
        Assert.Equal(("01", PackagingIssueType.Error, "organisation_id", 2), (issue.Code, issue.IssueType, issue.ColumnName, issue.IssueCount));
        Assert.Equal([1, 3], issue.RowNumbers);
    }

    [Fact]
    public async Task A_submission_for_a_submission_period_that_does_not_exist_is_refused()
    {
        Assert.SkipWhen(database.SkipReason is not null, database.SkipReason ?? "");
        var producer = NewProducer();
        var submission = PackagingSubmission.Start(
            producer, producer.OrganisationId, complianceSchemeId: null, submissionPeriodId: 99, 2025, 2026, s_now);

        await using var context = CreateContext();
        context.PackagingSubmissions.Add(submission);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Ct));
        Assert.Contains("fk_pkg_packaging_submission_submission_period", exception.InnerException!.Message);
    }

    private static PackagingSubmission Started(ProducerUser producer)
    {
        var submission = PackagingSubmission.Start(
            producer, producer.OrganisationId, complianceSchemeId: null, submissionPeriodId: 6, 2025, 2026, s_now);
        submission.StartFileUpload(producer, "token-1", s_now);
        return submission;
    }

    private static PackagingSubmission Accepted(ProducerUser producer)
    {
        var submission = Started(producer);
        var file = submission.Files.Single();
        submission.RecordFileStored(file, new StoredFile("first.csv", "bucket", "upload/first"), s_now.AddMinutes(1));
        Assert.True(submission.RecordFileValidated(file, PackagingFileCheck.Passed, s_now.AddMinutes(1)).IsSuccess);
        Assert.True(submission.SubmitToRegulator(producer, file.Id, "A Producer", s_now.AddMinutes(2)).IsSuccess);
        Assert.True(submission.RecordRegulatorDecision(PackagingRegulatorDecision.Accepted, TestUsers.Regulator, null, s_now.AddMinutes(3)).IsSuccess);
        return submission;
    }

    private static ProducerUser NewProducer() => new(Guid.NewGuid(), Guid.NewGuid());

    private PackagingDbContext CreateContext() =>
        new(database.Options<PackagingDbContext>(options => options.AddInterceptors(new DomainEventsToOutboxInterceptor())));
}
