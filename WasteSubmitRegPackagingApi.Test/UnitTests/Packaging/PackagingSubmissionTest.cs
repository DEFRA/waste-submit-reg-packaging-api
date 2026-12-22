using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

/// <summary>The packaging workflow's rules: the status, the cycles, and the next step at every point.</summary>
public class PackagingSubmissionTest
{
    private static readonly StoredFile s_stored = new("packaging.csv", "bucket", "upload/file");
    // Three errors, and two warnings: each a rule broken on that many rows.
    private static readonly PackagingFileCheck s_withErrors =
        new([new PackagingFileIssue(PackagingIssueType.Error, "01", "organisation_id", [1, 2, 3])]);
    private static readonly PackagingFileCheck s_withWarnings =
        new([new PackagingFileIssue(PackagingIssueType.Warning, "59", "packaging_material_weight", [1, 2])]);
    private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(4);

    private DateTimeOffset _now = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_submission_starts_in_progress_with_cycle_1_and_no_file_sent_yet()
    {
        var submission = Started(out var file);

        Assert.Equal(PackagingSubmissionStatus.InProgress, submission.Status);
        Assert.Equal(1, submission.CurrentCycle.CycleNumber);
        Assert.False(submission.CurrentCycle.IsResubmission);
        Assert.Equal(PackagingFileStatus.Uploading, file.Status);
        Assert.True(file.IsNotSent);
        Assert.Null(submission.LatestFile);
        Assert.Equal(PackagingNextStep.UploadFile, submission.NextStep(_now));
        Assert.IsType<PackagingSubmissionStarted>(Assert.Single(submission.DomainEvents));
    }

    [Fact]
    public void Once_the_file_is_sent_the_producer_waits_and_no_other_upload_can_start()
    {
        var submission = Started(out var file);

        submission.RecordFileSent(file.Id, Later(), s_timeout);
        var another = submission.StartFileUpload(TestUsers.Producer, "token-2", Later());

        Assert.Equal(_now.AddMinutes(-1), file.SentAt);
        Assert.Equal(file.SentAt + s_timeout, file.TimesOutAt);
        Assert.Same(file, submission.LatestFile);
        Assert.Equal(PackagingNextStep.AwaitFileCheck, submission.NextStep(_now));
        Assert.Equal("packaging.upload_in_progress", another.Error?.Code);
        Assert.Single(submission.Files);
        // Sending the file changes the submission's own row, as starting the upload did.
        Assert.Equal(2, submission.UploadCount);
    }

    [Fact]
    public void Saying_the_file_was_sent_again_keeps_the_first_time()
    {
        var submission = Started(out var file);
        submission.RecordFileSent(file.Id, Later(), s_timeout);
        var sentAt = file.SentAt;

        submission.RecordFileSent(file.Id, Later(), s_timeout);

        Assert.Equal(sentAt, file.SentAt);
        Assert.Equal(sentAt + s_timeout, file.TimesOutAt);
    }

    [Fact]
    public void Saying_an_earlier_file_was_sent_does_not_mark_a_newer_upload_as_sent()
    {
        // A waiting page is still asking about file A, which is being validated, when the upload page is shown again.
        var submission = Started(out var fileA);
        submission.RecordFileSent(fileA.Id, Later(), s_timeout);
        submission.RecordFileStored(fileA, s_stored, Later());
        var newUpload = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        var uploadCount = submission.UploadCount;

        var sent = submission.RecordFileSent(fileA.Id, Later(), s_timeout);

        Assert.True(sent.IsSuccess);
        Assert.True(newUpload.IsNotSent);
        Assert.Equal(uploadCount, submission.UploadCount);
        Assert.Same(fileA, submission.LatestFile);
        Assert.Equal(PackagingNextStep.AwaitFileCheck, submission.NextStep(_now));

        // File A's result is still what the producer sees, and another upload can start.
        Assert.True(submission.RecordFileValidated(fileA, PackagingFileCheck.Passed, Later()).IsSuccess);
        Assert.Equal(PackagingNextStep.SubmitToRegulator, submission.NextStep(_now));
        Assert.True(submission.StartFileUpload(TestUsers.Producer, "token-3", Later()).IsSuccess);
    }

    [Fact]
    public void Saying_a_file_was_sent_for_an_unknown_file_changes_nothing()
    {
        var submission = Started(out var file);

        var sent = submission.RecordFileSent(Guid.NewGuid(), Later(), s_timeout);

        Assert.True(sent.IsSuccess);
        Assert.True(file.IsNotSent);
    }

    [Fact]
    public void A_file_cannot_be_sent_once_the_submission_has_gone_to_the_regulator()
    {
        // The upload page is open in a second tab when the checked file is submitted from the first.
        var submission = Started(out var checkedFile);
        Validated(submission, checkedFile, PackagingFileCheck.Passed);
        var openInAnotherTab = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        Assert.True(submission.SubmitToRegulator(TestUsers.Producer, checkedFile.Id, "A Producer", Later()).IsSuccess);

        var sent = submission.RecordFileSent(openInAnotherTab.Id, Later(), s_timeout);

        Assert.Equal("packaging.upload_not_allowed", sent.Error?.Code);
        Assert.True(openInAnotherTab.IsNotSent);
        Assert.Equal(checkedFile.Id, submission.CurrentCycle.SubmittedFileId);
    }

    [Fact]
    public void An_upload_whose_result_does_not_come_in_time_has_failed_whether_or_not_that_is_saved()
    {
        var submission = Started(out var file);
        submission.RecordFileSent(file.Id, _now, s_timeout);
        var justBefore = _now + s_timeout - TimeSpan.FromSeconds(1);
        var atTheLimit = _now + s_timeout;

        Assert.Equal(PackagingNextStep.AwaitFileCheck, submission.NextStep(justBefore));
        Assert.False(submission.FailUploadIfTimedOut(justBefore));

        Assert.Equal(PackagingNextStep.UploadFile, submission.NextStep(atTheLimit));
        Assert.Equal(PackagingFileStatus.Failed, file.StatusAt(atTheLimit));
        Assert.Equal(PackagingFileStatus.Uploading, file.Status);

        Assert.True(submission.FailUploadIfTimedOut(atTheLimit));
        Assert.Equal(PackagingFileStatus.Failed, file.Status);
        Assert.False(submission.FailUploadIfTimedOut(atTheLimit));
    }

    [Fact]
    public void An_upload_that_was_never_sent_does_not_time_out()
    {
        var submission = Started(out var file);

        Assert.False(submission.FailUploadIfTimedOut(_now.AddDays(1)));
        Assert.Equal(PackagingFileStatus.Uploading, file.Status);
    }

    [Fact]
    public void Starting_an_upload_after_the_time_limit_fails_the_old_one_and_adds_a_file()
    {
        var submission = Started(out var first);
        submission.RecordFileSent(first.Id, _now, s_timeout);
        _now += s_timeout;

        var second = submission.StartFileUpload(TestUsers.Producer, "token-2", _now).Value;

        Assert.Equal(PackagingFileStatus.Failed, first.Status);
        Assert.NotSame(first, second);
        Assert.True(second.IsNotSent);
        Assert.Equal(2, submission.Files.Count);
        Assert.Same(first, submission.LatestFile);
        Assert.Equal(PackagingNextStep.UploadFile, submission.NextStep(_now));
    }

    [Fact]
    public void Starting_an_upload_without_sending_a_file_leaves_a_valid_file_ready_to_submit()
    {
        var submission = Started(out var valid);
        Validated(submission, valid, PackagingFileCheck.Passed);

        var started = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;

        Assert.True(started.IsNotSent);
        Assert.Same(valid, submission.LatestFile);
        Assert.Equal(PackagingNextStep.SubmitToRegulator, submission.NextStep(_now));
        Assert.True(submission.SubmitToRegulator(TestUsers.Producer, valid.Id, "A Producer", Later()).IsSuccess);
    }

    [Fact]
    public void A_file_the_uploader_rejects_means_upload_again()
    {
        var submission = Started(out var file);

        submission.RecordFileRejected(file, "packaging.csv", "FILE_VIRUS", "The selected file contains a virus", Later());

        Assert.Equal(PackagingFileStatus.Rejected, file.Status);
        Assert.Null(file.S3Key);
        Assert.Equal(PackagingNextStep.UploadFile, submission.NextStep(_now));
    }

    [Fact]
    public void A_stored_file_waits_for_validation_and_the_producer_still_waits()
    {
        var submission = Started(out var file);

        submission.RecordFileStored(file, s_stored, Later());

        Assert.Equal(PackagingFileStatus.Validating, file.Status);
        Assert.Equal(("packaging.csv", "bucket", "upload/file"), (file.FileName, file.S3Bucket, file.S3Key));
        Assert.Null(file.ErrorCount);
        Assert.Equal(PackagingNextStep.AwaitFileCheck, submission.NextStep(_now));
        Assert.Equal(
            "packaging.step_not_available",
            submission.SubmitToRegulator(TestUsers.Producer, file.Id, "A Producer", Later()).Error?.Code);
    }

    [Fact]
    public void Only_a_file_that_is_waiting_for_validation_can_be_validated()
    {
        var submission = Started(out var file);

        var beforeItIsStored = submission.RecordFileValidated(file, PackagingFileCheck.Passed, Later());
        submission.RecordFileStored(file, s_stored, Later());
        var first = submission.RecordFileValidated(file, s_withErrors, Later());
        var second = submission.RecordFileValidated(file, PackagingFileCheck.Passed, Later());

        Assert.Equal("packaging.file_not_awaiting_validation", beforeItIsStored.Error?.Code);
        Assert.True(first.IsSuccess);
        Assert.Equal("packaging.file_not_awaiting_validation", second.Error?.Code);
        Assert.Equal(PackagingFileStatus.Invalid, file.Status);
    }

    [Fact]
    public void A_file_that_could_not_be_validated_goes_on_waiting_until_the_last_try()
    {
        var submission = Started(out var file);
        submission.RecordFileStored(file, s_stored, Later());

        for (var attempt = 1; attempt < SubmissionFile.MaxValidationAttempts; attempt++)
            Assert.True(submission.RecordFileValidationFailed(file).IsSuccess);

        Assert.Equal(PackagingFileStatus.Validating, file.Status);
        Assert.Equal(SubmissionFile.MaxValidationAttempts - 1, file.ValidationAttempts);
        Assert.Null(file.RejectionCode);
        Assert.Equal(PackagingNextStep.AwaitFileCheck, submission.NextStep(_now));
    }

    [Fact]
    public void A_file_that_could_not_be_validated_in_the_last_try_is_rejected_so_it_is_uploaded_again()
    {
        var submission = Started(out var file);
        submission.RecordFileStored(file, s_stored, Later());

        for (var attempt = 1; attempt <= SubmissionFile.MaxValidationAttempts; attempt++)
            Assert.True(submission.RecordFileValidationFailed(file).IsSuccess);

        Assert.Equal(PackagingFileStatus.Rejected, file.Status);
        Assert.Equal("FILE_UPLOAD_FAILED", file.RejectionCode);
        Assert.Equal(PackagingNextStep.UploadFile, submission.NextStep(_now));
    }

    [Fact]
    public void A_failed_try_is_only_counted_on_a_file_that_is_waiting_for_validation()
    {
        var submission = Started(out var file);
        Validated(submission, file, PackagingFileCheck.Passed);

        var counted = submission.RecordFileValidationFailed(file);

        Assert.Equal("packaging.file_not_awaiting_validation", counted.Error?.Code);
        Assert.Equal((PackagingFileStatus.Valid, 0), (file.Status, file.ValidationAttempts));
    }

    [Fact]
    public void A_file_with_errors_has_to_be_fixed_and_cannot_be_submitted()
    {
        var submission = Started(out var file);
        Validated(submission, file, s_withErrors);

        var submitted = submission.SubmitToRegulator(TestUsers.Producer, file.Id, "A Producer", Later());

        Assert.Equal(PackagingFileStatus.Invalid, file.Status);
        Assert.Equal(3, file.ErrorCount);
        Assert.Equal(PackagingNextStep.FixErrors, submission.NextStep(_now));
        Assert.Equal("packaging.step_not_available", submitted.Error?.Code);
    }

    [Fact]
    public void A_file_that_fails_validation_keeps_the_code_and_the_reason()
    {
        var submission = Started(out var file);

        Validated(submission, file, PackagingFileCheck.NoDataRows);

        Assert.Equal(PackagingFileStatus.Invalid, file.Status);
        Assert.Equal("82", file.RejectionCode);
        Assert.Equal(PackagingFileCheck.NoDataRows.RejectionReason, file.RejectionReason);
    }

    [Fact]
    public void A_file_with_only_warnings_is_valid()
    {
        var submission = Started(out var file);

        Validated(submission, file, s_withWarnings);

        Assert.Equal(PackagingFileStatus.Valid, file.Status);
        Assert.Equal(2, file.WarningCount);
        Assert.Equal(PackagingNextStep.SubmitToRegulator, submission.NextStep(_now));
    }

    [Fact]
    public void A_first_submission_goes_from_a_valid_file_straight_to_the_regulator_with_no_fee()
    {
        var submission = Started(out var file);
        Validated(submission, file, PackagingFileCheck.Passed);

        var submitted = submission.SubmitToRegulator(TestUsers.Producer, file.Id, "A Producer", Later());

        Assert.True(submitted.IsSuccess, submitted.Error?.Code);
        Assert.Equal(PackagingSubmissionStatus.SubmittedToRegulator, submission.Status);
        Assert.Equal(file.Id, submission.CurrentCycle.SubmittedFileId);
        Assert.Equal("A Producer", submission.CurrentCycle.SubmittedBy);
        Assert.Null(submission.NextStep(_now));
    }

    [Fact]
    public void Starting_an_upload_again_before_a_file_is_sent_offers_the_same_file()
    {
        var submission = Started(out var first);
        var again = Later();

        var second = submission.StartFileUpload(TestUsers.Producer, "token-2", again).Value;

        Assert.Same(first, second);
        Assert.Equal("token-1", second.CallbackToken);
        Assert.Equal(again, second.StartedAt);
        Assert.Single(submission.Files);
        Assert.Equal(1, submission.UploadCount);
    }

    [Fact]
    public void Abandoning_the_upload_no_file_was_sent_for_fails_it_and_adds_a_file()
    {
        // The caller can't say whether a file went to the uploader, so a report may still come for the abandoned
        // upload. It must not be taken for the new one's: the new upload has a file and a token of its own.
        var submission = Started(out var abandoned);

        var next = submission.StartFileUpload(TestUsers.Producer, "token-2", Later(), abandoned.Id).Value;

        Assert.NotSame(abandoned, next);
        Assert.Equal(PackagingFileStatus.Failed, abandoned.Status);
        Assert.True(abandoned.WasAbandoned);
        Assert.Equal("token-2", next.CallbackToken);
        Assert.True(next.IsNotSent);
        Assert.Equal(2, submission.Files.Count);
    }

    [Fact]
    public void An_abandoned_upload_is_never_the_latest_file()
    {
        var submission = Started(out var valid);
        Validated(submission, valid, PackagingFileCheck.Passed);
        var abandoned = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;

        submission.StartFileUpload(TestUsers.Producer, "token-3", Later(), abandoned.Id);

        Assert.True(abandoned.WasAbandoned);
        Assert.Same(valid, submission.LatestFile);
        Assert.Equal(PackagingNextStep.SubmitToRegulator, submission.NextStep(_now));
    }

    [Fact]
    public void An_abandoned_upload_with_nothing_before_it_leaves_no_latest_file()
    {
        var submission = Started(out var abandoned);

        submission.StartFileUpload(TestUsers.Producer, "token-2", Later(), abandoned.Id);

        Assert.Null(submission.LatestFile);
        Assert.Equal(PackagingNextStep.UploadFile, submission.NextStep(_now));
    }

    [Fact]
    public void Abandoning_any_upload_but_the_newest_changes_nothing()
    {
        var submission = Started(out var first);

        var again = submission.StartFileUpload(TestUsers.Producer, "token-2", Later(), Guid.NewGuid()).Value;

        Assert.Same(first, again);
        Assert.True(first.IsNotSent);
        Assert.Single(submission.Files);
    }

    [Fact]
    public void An_upload_whose_file_was_sent_cannot_be_abandoned()
    {
        var submission = Started(out var sent);
        submission.RecordFileSent(sent.Id, _now, s_timeout);

        var started = submission.StartFileUpload(TestUsers.Producer, "token-2", Later(), sent.Id);

        Assert.Equal("packaging.upload_in_progress", started.Error?.Code);
        Assert.Equal(PackagingFileStatus.Uploading, sent.Status);
        Assert.Same(sent, submission.LatestFile);
    }

    [Fact]
    public void An_upload_with_a_result_cannot_be_abandoned()
    {
        var submission = Started(out var valid);
        Validated(submission, valid, PackagingFileCheck.Passed);

        submission.StartFileUpload(TestUsers.Producer, "token-2", Later(), valid.Id);

        Assert.Equal(PackagingFileStatus.Valid, valid.Status);
        Assert.Same(valid, submission.LatestFile);
    }

    [Fact]
    public void A_rejected_file_records_which_upload_it_was()
    {
        var submission = Started(out var file);

        submission.RecordFileRejected(file, "bad.csv", "FILE_VIRUS", "virus", Later(), "upload-a");

        Assert.Equal("upload-a", file.UploadReference);
    }

    [Fact]
    public void Starting_an_upload_after_a_file_was_rejected_adds_a_file()
    {
        var submission = Started(out var first);
        submission.RecordFileRejected(first, "bad.csv", "FILE_VIRUS", "virus", Later());

        var second = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;

        Assert.NotSame(first, second);
        Assert.Equal("token-2", second.CallbackToken);
        Assert.Equal(2, submission.Files.Count);
        Assert.Equal(2, submission.UploadCount);
    }

    [Fact]
    public void Only_the_latest_file_can_be_submitted()
    {
        var submission = Started(out var first);
        Validated(submission, first, PackagingFileCheck.Passed);
        var second = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        Validated(submission, second, PackagingFileCheck.Passed);

        var submitted = submission.SubmitToRegulator(TestUsers.Producer, first.Id, "A Producer", Later());

        Assert.Equal("packaging.file_not_current", submitted.Error?.Code);
        Assert.Equal(1, submission.CurrentCycle.CycleNumber);
    }

    [Fact]
    public void A_file_with_errors_after_a_valid_one_stops_either_being_submitted()
    {
        var submission = Started(out var valid);
        Validated(submission, valid, PackagingFileCheck.Passed);
        var withErrors = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        Validated(submission, withErrors, s_withErrors);

        var submittedValid = submission.SubmitToRegulator(TestUsers.Producer, valid.Id, "A Producer", Later());
        var submittedWithErrors = submission.SubmitToRegulator(TestUsers.Producer, withErrors.Id, "A Producer", Later());

        Assert.Equal(PackagingNextStep.FixErrors, submission.NextStep(_now));
        Assert.Equal("packaging.step_not_available", submittedValid.Error?.Code);
        Assert.Equal("packaging.step_not_available", submittedWithErrors.Error?.Code);
    }

    [Fact]
    public void A_file_cannot_be_uploaded_while_the_regulator_is_deciding()
    {
        var submission = Submitted();

        var upload = submission.StartFileUpload(TestUsers.Producer, "token-2", Later());

        Assert.Equal("packaging.upload_not_allowed", upload.Error?.Code);
    }

    [Theory]
    [InlineData(PackagingRegulatorDecision.Accepted, "AcceptedByRegulator")]
    [InlineData(PackagingRegulatorDecision.Rejected, "RejectedByRegulator")]
    public void A_decision_closes_the_cycle(PackagingRegulatorDecision decision, string expected)
    {
        var submission = Submitted();

        var decided = submission.RecordRegulatorDecision(decision, TestUsers.Regulator, "Comments", Later());

        Assert.True(decided.IsSuccess, decided.Error?.Code);
        Assert.Equal(expected, submission.Status.ToString());
        Assert.Equal(decision, submission.CurrentCycle.Decision);
        Assert.Null(submission.NextStep(_now));
    }

    [Fact]
    public void A_decision_is_only_allowed_on_what_has_been_submitted()
    {
        var submission = Started(out _);

        var decided = submission.RecordRegulatorDecision(PackagingRegulatorDecision.Accepted, TestUsers.Regulator, null, Later());

        Assert.Equal("packaging.decision_not_allowed", decided.Error?.Code);
    }

    [Fact]
    public void An_upload_after_a_rejection_opens_a_new_cycle_that_is_not_a_resubmission()
    {
        var submission = Decided(PackagingRegulatorDecision.Rejected);

        var file = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        Validated(submission, file, PackagingFileCheck.Passed);

        Assert.Equal(PackagingSubmissionStatus.InProgress, submission.Status);
        Assert.Equal(2, submission.CurrentCycle.CycleNumber);
        Assert.False(submission.CurrentCycle.IsResubmission);
        Assert.Equal(PackagingNextStep.SubmitToRegulator, submission.NextStep(_now));
    }

    [Fact]
    public void An_upload_after_an_acceptance_opens_a_resubmission_whose_fee_step_comes_before_submitting()
    {
        var submission = Decided(PackagingRegulatorDecision.Accepted);
        var file = submission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        Validated(submission, file, PackagingFileCheck.Passed);

        Assert.True(submission.CurrentCycle.IsResubmission);
        Assert.Equal(PackagingNextStep.PayResubmissionFee, submission.NextStep(_now));
        Assert.Equal(
            "packaging.step_not_available",
            submission.SubmitToRegulator(TestUsers.Producer, file.Id, "A Producer", Later()).Error?.Code);

        var paid = submission.RecordResubmissionFeePayment("PAY-123", Later());

        Assert.True(paid.IsSuccess, paid.Error?.Code);
        Assert.Equal("PAY-123", submission.CurrentCycle.PaymentReference);
        Assert.Equal(PackagingNextStep.SubmitToRegulator, submission.NextStep(_now));

        // The first cycle is untouched: a resubmission never overwrites what went before.
        Assert.Equal(PackagingRegulatorDecision.Accepted, submission.Cycles.Single(c => c.CycleNumber == 1).Decision);
    }

    [Fact]
    public void A_payment_cannot_be_recorded_on_a_first_submission_or_twice_for_one_cycle()
    {
        var first = Started(out var file);
        Validated(first, file, PackagingFileCheck.Passed);

        Assert.Equal("packaging.step_not_available", first.RecordResubmissionFeePayment("PAY-1", Later()).Error?.Code);

        var resubmission = Decided(PackagingRegulatorDecision.Accepted);
        var second = resubmission.StartFileUpload(TestUsers.Producer, "token-2", Later()).Value;
        Validated(resubmission, second, PackagingFileCheck.Passed);
        resubmission.RecordResubmissionFeePayment("PAY-2", Later());

        Assert.Equal("packaging.step_not_available", resubmission.RecordResubmissionFeePayment("PAY-3", Later()).Error?.Code);
        Assert.Equal("PAY-2", resubmission.CurrentCycle.PaymentReference);
    }

    [Fact]
    public void A_file_can_be_submitted_without_a_name_on_the_declaration()
    {
        var submission = Started(out var file);
        Validated(submission, file, PackagingFileCheck.Passed);

        Assert.True(submission.SubmitToRegulator(TestUsers.Producer, file.Id, submittedBy: null, Later()).IsSuccess);

        Assert.Null(submission.CurrentCycle.SubmittedBy);
        Assert.Equal(TestUsers.Producer.UserId, submission.CurrentCycle.SubmittedByUserId);
    }

    [Fact]
    public void A_submitted_cycle_records_when_its_data_was_extracted_whatever_has_happened_since()
    {
        var submission = Decided(PackagingRegulatorDecision.Accepted);
        var submitted = submission.CurrentCycle;
        Assert.Null(submitted.DataExtractedAt);

        // A later upload opens the next cycle; the data is still recorded on the one that was submitted.
        submission.StartFileUpload(TestUsers.Producer, "token-2", Later());
        var now = Later();

        Assert.True(submission.RecordDataExtracted(submitted.Id, now).IsSuccess);
        Assert.Equal(now, submitted.DataExtractedAt);
        Assert.Null(submission.CurrentCycle.DataExtractedAt);
    }

    [Fact]
    public void A_cycle_that_has_not_been_submitted_has_no_data_to_extract()
    {
        var submission = Started(out _);

        Assert.Equal(
            "packaging.cycle_not_submitted",
            submission.RecordDataExtracted(submission.CurrentCycle.Id, Later()).Error?.Code);
        Assert.Equal("packaging.cycle_not_submitted", submission.RecordDataExtracted(Guid.NewGuid(), Later()).Error?.Code);
    }

    private PackagingSubmission Started(out SubmissionFile file)
    {
        var submission = PackagingSubmission.Start(
            TestUsers.Producer, TestUsers.ProducerOrganisationId, complianceSchemeId: null,
            submissionPeriodId: 6, packagingYear: 2025, registrationYear: 2026, _now);

        file = submission.StartFileUpload(TestUsers.Producer, "token-1", _now).Value;
        return submission;
    }

    /// <summary>The uploader stores the file, then it is validated: two steps.</summary>
    private void Validated(PackagingSubmission submission, SubmissionFile file, PackagingFileCheck check)
    {
        submission.RecordFileStored(file, s_stored, Later());
        Assert.True(submission.RecordFileValidated(file, check, Later()).IsSuccess);
    }

    private PackagingSubmission Submitted()
    {
        var submission = Started(out var file);
        Validated(submission, file, PackagingFileCheck.Passed);
        Assert.True(submission.SubmitToRegulator(TestUsers.Producer, file.Id, "A Producer", Later()).IsSuccess);
        return submission;
    }

    private PackagingSubmission Decided(PackagingRegulatorDecision decision)
    {
        var submission = Submitted();
        Assert.True(submission.RecordRegulatorDecision(decision, TestUsers.Regulator, null, Later()).IsSuccess);
        return submission;
    }

    /// <summary>Each step happens a minute after the last, so "the latest file" is never a tie.</summary>
    private DateTimeOffset Later() => _now = _now.AddMinutes(1);
}
