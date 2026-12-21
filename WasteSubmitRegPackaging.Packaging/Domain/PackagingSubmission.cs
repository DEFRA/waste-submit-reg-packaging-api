using WasteSubmitRegPackaging.SharedKernel.Domain;
using WasteSubmitRegPackaging.SharedKernel.Results;
using WasteSubmitRegPackaging.SharedKernel.Users;

namespace WasteSubmitRegPackaging.Packaging.Domain;

/// <summary>
/// One submitter's packaging data for one submission period, and the single owner of its workflow.
/// See <c>docs/packaging_workflow.md</c>.
///
/// <code>
///   (no row)             --start upload--&gt; InProgress            (cycle 1)
///   InProgress           --submit--&gt;       SubmittedToRegulator
///   SubmittedToRegulator --Accepted--&gt;     AcceptedByRegulator,  --Rejected--&gt; RejectedByRegulator
///   Accepted / Rejected  --start upload--&gt; InProgress            (the next cycle)
/// </code>
///
/// It holds three things: itself (who, which period, the status), its <see cref="Files"/> (one per upload) and its
/// <see cref="Cycles"/> (one per pass from upload to decision). What the producer does next is worked out in one
/// place, <see cref="NextStep"/>, from what has been recorded. There is no status or flag per screen.
///
/// SAMPLE: the shape of the whole workflow, thin. It is expected to change as the screens are built.
/// </summary>
internal sealed class PackagingSubmission : AggregateRoot<PackagingSubmissionId>
{
    private readonly List<SubmissionFile> _files = [];
    private readonly List<SubmissionCycle> _cycles = [];

    private PackagingSubmission()
    {
        // For EF Core.
    }

    public Guid OrganisationId { get; private set; }

    /// <summary>Set when a compliance scheme submits for its members. Null for a direct producer.</summary>
    public Guid? ComplianceSchemeId { get; private set; }

    /// <summary>The submission period's id (<c>period_packaging_submission_period.id</c>).</summary>
    public int SubmissionPeriodId { get; private set; }

    public int PackagingYear { get; private set; }

    /// <summary>The registration year this data is reported before, from the submission period.</summary>
    public int RegistrationYear { get; private set; }

    public PackagingSubmissionStatus Status { get; private set; }

    /// <summary>
    /// Counts uploads started and files sent. Its value isn't used: it is here so that each of those changes the
    /// submission's own row, which is the row the version check is on. So an upload, or a file being sent, and a
    /// submit that overlap can't both be saved.
    /// </summary>
    public int UploadCount { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public IReadOnlyList<SubmissionFile> Files => _files;

    public IReadOnlyList<SubmissionCycle> Cycles => _cycles;

    /// <summary>The cycle in hand: the open one, or the last one decided.</summary>
    public SubmissionCycle CurrentCycle => _cycles.MaxBy(cycle => cycle.CycleNumber)!;

    /// <summary>
    /// The newest upload in the current cycle that a file was sent for, whatever happened to it. An upload that has
    /// only been started (the upload page was shown) isn't one: showing that page changes nothing a producer sees.
    /// </summary>
    public SubmissionFile? LatestFile =>
        _files.Where(file => file.SubmissionCycleId == CurrentCycle.Id && !file.IsNotSent && !file.WasAbandoned)
            .MaxBy(file => (file.StartedAt, file.Id));

    /// <summary>The newest upload in the current cycle, sent or not.</summary>
    private SubmissionFile? NewestUpload() =>
        _files.Where(file => file.SubmissionCycleId == CurrentCycle.Id).MaxBy(file => (file.StartedAt, file.Id));

    /// <summary>
    /// Creates the submission. It is only called with <see cref="StartFileUpload"/>: a submission exists from the
    /// moment its first upload starts, and not before.
    /// </summary>
    public static PackagingSubmission Start(
        ProducerUser startedBy,
        Guid organisationId,
        Guid? complianceSchemeId,
        int submissionPeriodId,
        int packagingYear,
        int registrationYear,
        DateTimeOffset now)
    {
        var submission = new PackagingSubmission
        {
            Id = PackagingSubmissionId.New(),
            OrganisationId = organisationId,
            ComplianceSchemeId = complianceSchemeId,
            SubmissionPeriodId = submissionPeriodId,
            PackagingYear = packagingYear,
            RegistrationYear = registrationYear,
            Status = PackagingSubmissionStatus.InProgress,
            CreatedByUserId = startedBy.UserId,
            CreatedAt = now
        };

        submission.Raise(new PackagingSubmissionStarted(submission.Id.Value, organisationId, submissionPeriodId, now));
        return submission;
    }

    /// <summary>
    /// What the producer has to do next, or null when there is nothing for them to do (the status says why).
    /// Every producer step below checks it, so a step can only be taken when it is the next one.
    /// </summary>
    /// <param name="now">An upload past its time limit counts as failed from that moment, saved or not.</param>
    public PackagingNextStep? NextStep(DateTimeOffset now)
    {
        if (Status != PackagingSubmissionStatus.InProgress)
            return null;

        return LatestFile?.StatusAt(now) switch
        {
            null or PackagingFileStatus.Rejected or PackagingFileStatus.Failed => PackagingNextStep.UploadFile,
            // Two waits, one step: the caller re-reads until it moves on, and needn't know which it is waiting for.
            PackagingFileStatus.Uploading or PackagingFileStatus.Validating => PackagingNextStep.AwaitFileCheck,
            PackagingFileStatus.Invalid => PackagingNextStep.FixErrors,
            _ => CurrentCycle is { IsResubmission: true, PaymentReference: null }
                ? PackagingNextStep.PayResubmissionFee
                : PackagingNextStep.SubmitToRegulator
        };
    }

    /// <summary>
    /// Records that an upload has started. A producer can upload again at any point in an open cycle. After the
    /// regulator's decision, an upload opens the next cycle.
    ///
    /// An upload is started each time the upload page is shown, before any file is chosen. So an upload that no file
    /// has been sent for is offered again and no row is added: showing the page again, or leaving it, doesn't leave
    /// a file behind each time.
    ///
    /// Once a file has been sent, no other upload can start until the uploader reports or the time limit passes
    /// (<see cref="PackagingErrors.UploadInProgress"/>).
    ///
    /// The caller can abandon the upload it started last, if no file has been sent for it. That is a caller that can
    /// no longer say whether a file went to the uploader: its user was signed out when the form was sent. The upload
    /// is Failed and a file is added in its place, so a report that still comes for the abandoned one is ignored and
    /// can't be taken for the result of the new one. It never becomes the latest file, so a file checked earlier is
    /// left as it was.
    /// </summary>
    /// <param name="callbackToken">
    /// The secret the uploader's callback must present for a new file. A file offered again keeps the token it has.
    /// </param>
    /// <param name="abandonedFileId">
    /// The upload the caller abandons. Only the newest upload, and only while no file has been sent for it: anything
    /// else is left alone.
    /// </param>
    public Result<SubmissionFile> StartFileUpload(
        ProducerUser startedBy, string callbackToken, DateTimeOffset now, Guid? abandonedFileId = null)
    {
        // SAMPLE rule: EPR allows a new upload while the regulator is deciding. A team decision.
        if (Status == PackagingSubmissionStatus.SubmittedToRegulator)
            return PackagingErrors.UploadNotAllowed(Status);

        if (_cycles.Count == 0 || Status != PackagingSubmissionStatus.InProgress)
        {
            var isResubmission = _cycles.Any(cycle => cycle.Decision == PackagingRegulatorDecision.Accepted);
            _cycles.Add(new SubmissionCycle(_cycles.Count + 1, isResubmission, now));
            Status = PackagingSubmissionStatus.InProgress;
        }

        FailUploadIfTimedOut(now);

        var newest = NewestUpload();

        if (newest is not null && newest.IsInProgress(now))
            return PackagingErrors.UploadInProgress;

        if (newest is { IsNotSent: true })
        {
            if (newest.Id != abandonedFileId)
            {
                newest.OfferAgain(startedBy.UserId, now);
                return newest;
            }

            newest.Fail();
        }

        var file = new SubmissionFile(CurrentCycle.Id, callbackToken, startedBy.UserId, now);
        _files.Add(file);
        UploadCount++;
        return file;
    }

    /// <summary>
    /// The caller says a file has gone to the uploader for one upload: the browser has come back from it. That upload
    /// is in progress from now, and has until <paramref name="timeout"/> from now for the uploader to report.
    ///
    /// It can be called any number of times, and for any file: it only records anything the first time, and only for
    /// the newest upload. So a page still asking about an earlier file can't mark a newer upload as sent.
    ///
    /// From here the file is the latest file, so this is refused once the cycle has been submitted, and it changes the
    /// submission's own row (see <see cref="UploadCount"/>) so that it can't overlap a submit.
    /// </summary>
    /// <param name="fileId">The file the caller was given when it started the upload.</param>
    public Result RecordFileSent(Guid fileId, DateTimeOffset now, TimeSpan timeout)
    {
        FailUploadIfTimedOut(now);

        if (NewestUpload() is not { IsNotSent: true } upload || upload.Id != fileId)
            return Result.Success();

        if (Status != PackagingSubmissionStatus.InProgress)
            return PackagingErrors.UploadNotAllowed(Status);

        upload.MarkSent(now, timeout);
        UploadCount++;
        return Result.Success();
    }

    /// <summary>
    /// Marks the upload Failed if its file was sent and the uploader hasn't reported within the time limit. Every
    /// command that looks at the upload calls it first, so a Failed upload is saved the next time anything is.
    /// </summary>
    /// <returns>True if the upload was marked Failed just now.</returns>
    public bool FailUploadIfTimedOut(DateTimeOffset now)
    {
        if (NewestUpload() is not { } upload || !upload.HasTimedOut(now))
            return false;

        upload.Fail();
        return true;
    }

    /// <summary>The uploader stored the file. It now waits for validation, which is a step of its own.</summary>
    /// <param name="uploadReference">The caller's reference for the upload that was stored, if it gave the uploader one.</param>
    public void RecordFileStored(SubmissionFile file, StoredFile stored, DateTimeOffset now, string? uploadReference = null) =>
        file.Store(stored, now, uploadReference);

    /// <summary>The stored file has been validated: it is now Valid or Invalid.</summary>
    public Result RecordFileValidated(SubmissionFile file, PackagingFileCheck check, DateTimeOffset now)
    {
        if (file.Status != PackagingFileStatus.Validating)
            return PackagingErrors.FileNotAwaitingValidation(file.Status);

        file.RecordValidation(check, now);
        return Result.Success();
    }

    /// <summary>
    /// The stored file couldn't be validated this time, for example because it couldn't be fetched. It goes on waiting,
    /// or is Rejected after <see cref="SubmissionFile.MaxValidationAttempts"/> tries.
    /// </summary>
    public Result RecordFileValidationFailed(SubmissionFile file)
    {
        if (file.Status != PackagingFileStatus.Validating)
            return PackagingErrors.FileNotAwaitingValidation(file.Status);

        file.RecordValidationFailed();
        return Result.Success();
    }

    /// <summary>The uploader rejected the file, for example for a virus, or its report had no file in it.</summary>
    public void RecordFileRejected(
        SubmissionFile file, string? fileName, string? code, string? reason, DateTimeOffset now, string? uploadReference = null) =>
        file.Reject(fileName, code, reason, now, uploadReference);

    /// <summary>
    /// Resubmissions only. PLACEHOLDER for the fee step: records the reference of the payment for this cycle's fee,
    /// which is what lets the cycle be submitted.
    /// </summary>
    public Result RecordResubmissionFeePayment(string paymentReference, DateTimeOffset now)
    {
        if (StepNotNext(PackagingNextStep.PayResubmissionFee, now) is { } error)
            return error;

        CurrentCycle.RecordPayment(paymentReference, now);
        return Result.Success();
    }

    /// <summary>The producer submits the file they have checked to the regulator.</summary>
    /// <param name="fileId">The file the producer was shown. It must still be the latest, or they'd submit one they haven't seen.</param>
    /// <param name="submittedBy">The name given on the declaration, when the caller knows it.</param>
    public Result SubmitToRegulator(ProducerUser submittedByUser, Guid fileId, string? submittedBy, DateTimeOffset now)
    {
        if (StepNotNext(PackagingNextStep.SubmitToRegulator, now) is { } error)
            return error;

        if (LatestFile!.Id != fileId)
            return PackagingErrors.FileNotCurrent;

        CurrentCycle.Submit(fileId, submittedByUser.UserId, submittedBy, now);
        Status = PackagingSubmissionStatus.SubmittedToRegulator;

        Raise(new PackagingSubmissionSubmitted(Id.Value, CurrentCycle.CycleNumber, CurrentCycle.IsResubmission, fileId, now));
        return Result.Success();
    }

    /// <summary>
    /// The rows of a cycle's submitted file have been written. Not a producer's step, so it isn't checked against
    /// <see cref="NextStep"/>: it follows the submission whatever has happened since, a decision included.
    /// </summary>
    public Result RecordDataExtracted(Guid cycleId, DateTimeOffset now)
    {
        var cycle = _cycles.SingleOrDefault(c => c.Id == cycleId);
        if (cycle?.SubmittedFileId is null)
            return PackagingErrors.CycleNotSubmitted;

        cycle.RecordDataExtracted(now);
        return Result.Success();
    }

    public Result RecordRegulatorDecision(
        PackagingRegulatorDecision decision, RegulatorUser decidedBy, string? comments, DateTimeOffset now)
    {
        if (Status != PackagingSubmissionStatus.SubmittedToRegulator)
            return PackagingErrors.DecisionNotAllowed(Status);

        CurrentCycle.Decide(decision, comments, decidedBy.UserId, now);
        Status = decision == PackagingRegulatorDecision.Accepted
            ? PackagingSubmissionStatus.AcceptedByRegulator
            : PackagingSubmissionStatus.RejectedByRegulator;

        Raise(new PackagingDecisionRecorded(Id.Value, CurrentCycle.CycleNumber, decision, Status, now));
        return Result.Success();
    }

    private Error? StepNotNext(PackagingNextStep step, DateTimeOffset now) =>
        NextStep(now) == step ? null : PackagingErrors.StepNotAvailable(step, NextStep(now));
}
