namespace WasteSubmitRegPackaging.Packaging.Domain;

/// <summary>What the uploader stored: the result of a successful scan.</summary>
internal sealed record StoredFile(string FileName, string S3Bucket, string S3Key);

/// <summary>
/// The result of validating a stored file. A file with any errors can't be submitted; warnings don't block.
///
/// The counts are worked out from the issues and never kept apart from them, so the totals recorded on the file are
/// always what its issues add up to.
/// </summary>
/// <param name="Issues">Everything that was found: one for each rule that was broken, with every row that broke it.</param>
/// <param name="RejectionCode">
/// A stable code for why the whole file failed: EPR's error code for it, so a file fails here with the code it has in
/// EPR. Null when it didn't: a file that only has errors in its rows has none.
/// </param>
/// <param name="RejectionReason">The same in words. For the record, not for showing to a user.</param>
internal sealed record PackagingFileCheck(
    IReadOnlyList<PackagingFileIssue> Issues, string? RejectionCode = null, string? RejectionReason = null)
{
    public static readonly PackagingFileCheck Passed = new([]);

    /// <summary>EPR's code for a file whose header isn't the expected columns, or whose CSV can't be parsed.</summary>
    public const string CsvNotParsableCode = "80";

    /// <summary>EPR's code for a file with no rows, or with a row that has no organisation id.</summary>
    public const string NoDataRowsCode = "82";

    /// <summary>The file's first line isn't the required columns, in order.</summary>
    public static readonly PackagingFileCheck RequiredColumnsMissing = AboutTheFile(
        CsvNotParsableCode, "The first line isn't the required columns, in order.");

    /// <summary>The file has the required columns and no data under them.</summary>
    public static readonly PackagingFileCheck NoDataRows = AboutTheFile(
        NoDataRowsCode, "There are no rows of data under the columns.");

    /// <summary>How many times a rule that blocks the file was broken. A row that breaks two counts twice.</summary>
    public int ErrorCount => CountOf(PackagingIssueType.Error);

    /// <summary>The same for the rules that only warn.</summary>
    public int WarningCount => CountOf(PackagingIssueType.Warning);

    /// <summary>
    /// A row has no organisation id, such as a line of commas under the data. EPR fails the whole file for it, with
    /// the code it gives a file with no rows, so this does too.
    /// </summary>
    public static PackagingFileCheck RowWithoutOrganisationId(int rowNumber) =>
        AboutTheFile(NoDataRowsCode, $"Row {rowNumber} has no organisation_id.");

    /// <summary>
    /// The file has the required columns, and its CSV can't be parsed: a quotation mark is out of place, or a row has
    /// fewer values than there are columns.
    /// </summary>
    public static PackagingFileCheck NotParsable(string reason) => AboutTheFile(CsvNotParsableCode, reason);

    /// <summary>
    /// The whole file failed, and its rows weren't checked: one error, which is also one issue about the whole file,
    /// so the count on the file is still what its issues add up to.
    /// </summary>
    private static PackagingFileCheck AboutTheFile(string code, string reason) =>
        new([PackagingFileIssue.AboutTheFile(PackagingIssueType.Error, code)], code, reason);

    private int CountOf(PackagingIssueType issueType) =>
        Issues.Where(issue => issue.IssueType == issueType).Sum(issue => issue.Count);
}

/// <summary>
/// One upload (<c>pkg_submission_file</c>). The row is written when the upload starts, so the uploader's callback has
/// something to report to; the file name and where it is in S3 arrive with that callback.
///
/// An upload goes through three stages before its result:
/// <list type="bullet">
/// <item><b>Not sent.</b> The upload page has been shown and no file has gone to the uploader. The row is offered
/// again to the next upload that starts, so one is not added each time the page is shown.</item>
/// <item><b>In progress.</b> The file was sent (<see cref="SentAt"/>) and the uploader hasn't reported. No other
/// upload can start.</item>
/// <item><b>Timed out.</b> <see cref="TimesOutAt"/> passed with no report. The upload is <c>Failed</c>, and a report
/// that comes later is ignored.</item>
/// </list>
///
/// An upload that was not sent can instead be <b>abandoned</b> by the caller that started it
/// (<see cref="WasAbandoned"/>). It is <c>Failed</c> with no <see cref="SentAt"/>, was never the latest file, and a
/// report that comes for it is ignored.
/// </summary>
internal sealed class SubmissionFile
{
    /// <summary>How many failed tries at validating a file there can be before it is given up.</summary>
    internal const int MaxValidationAttempts = 5;

    private SubmissionFile()
    {
        // For EF Core.
    }

    internal SubmissionFile(Guid submissionCycleId, string callbackToken, Guid startedByUserId, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7();
        SubmissionCycleId = submissionCycleId;
        CallbackToken = callbackToken;
        Status = PackagingFileStatus.Uploading;
        StartedByUserId = startedByUserId;
        StartedAt = now;
    }

    public Guid Id { get; private init; }

    /// <summary>The cycle this file was uploaded in.</summary>
    public Guid SubmissionCycleId { get; private init; }

    public PackagingFileStatus Status { get; private set; }

    /// <summary>The secret in the callback URL. The uploader's callback carries no credentials, so this is what proves it.</summary>
    public string CallbackToken { get; private init; } = null!;

    public string? FileName { get; private set; }

    public string? S3Bucket { get; private set; }

    public string? S3Key { get; private set; }

    /// <summary>
    /// The stable code for why the file can't be used. On a Rejected file it is the uploader's, for example
    /// <c>FILE_VIRUS</c>, or null if its report had no file in it. On an Invalid file it is validation's, for example
    /// <c>82</c>. A frontend shows its own text for it.
    /// </summary>
    public string? RejectionCode { get; private set; }

    /// <summary>Why the file was rejected or is invalid, in words. For the record, not for showing to a user.</summary>
    public string? RejectionReason { get; private set; }

    /// <summary>
    /// The caller's reference for the upload whose result this is. A file row can be offered to several uploads, in
    /// two tabs or to two users, and only the first to report is kept: this is how a caller tells whether that was
    /// its own. Null when the caller gave the uploader no reference.
    /// </summary>
    public string? UploadReference { get; private set; }

    public int? ErrorCount { get; private set; }

    public int? WarningCount { get; private set; }

    /// <summary>The callback has no user, so the user is recorded when the upload starts.</summary>
    public Guid StartedByUserId { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    /// <summary>
    /// When the caller said the file had gone to the uploader: the browser came back from it. Null until then.
    /// </summary>
    public DateTimeOffset? SentAt { get; private set; }

    /// <summary>When to stop waiting for the uploader's report. Set with <see cref="SentAt"/>.</summary>
    public DateTimeOffset? TimesOutAt { get; private set; }

    /// <summary>When the uploader reported back.</summary>
    public DateTimeOffset? ScannedAt { get; private set; }

    public DateTimeOffset? ValidatedAt { get; private set; }

    /// <summary>How many tries at validating the file have failed, for example because it couldn't be fetched.</summary>
    public int ValidationAttempts { get; private set; }

    /// <summary>The upload page was shown and no file has been sent for it.</summary>
    public bool IsNotSent => Status == PackagingFileStatus.Uploading && SentAt is null;

    /// <summary>
    /// The caller gave the upload up before any file was known to be sent: it could no longer say whether one had
    /// been. A timed out upload is Failed too, but it was sent.
    /// </summary>
    public bool WasAbandoned => Status == PackagingFileStatus.Failed && SentAt is null;

    /// <summary>The file was sent and the wait for the uploader's report is over. It may not be saved as Failed yet.</summary>
    public bool HasTimedOut(DateTimeOffset now) => Status == PackagingFileStatus.Uploading && TimesOutAt <= now;

    /// <summary>The file was sent and the uploader's report is still awaited.</summary>
    public bool IsInProgress(DateTimeOffset now) =>
        Status == PackagingFileStatus.Uploading && SentAt is not null && !HasTimedOut(now);

    /// <summary>The status at a moment: an upload past its time limit is Failed, whether or not that has been saved.</summary>
    public PackagingFileStatus StatusAt(DateTimeOffset now) => HasTimedOut(now) ? PackagingFileStatus.Failed : Status;

    /// <summary>No file has been sent for this upload yet, and it is being started again, perhaps by another user.</summary>
    internal void OfferAgain(Guid startedByUserId, DateTimeOffset now)
    {
        StartedByUserId = startedByUserId;
        StartedAt = now;
    }

    internal void MarkSent(DateTimeOffset now, TimeSpan timeout)
    {
        SentAt = now;
        TimesOutAt = now + timeout;
    }

    internal void Fail() => Status = PackagingFileStatus.Failed;

    internal void Store(StoredFile stored, DateTimeOffset now, string? uploadReference)
    {
        UploadReference = uploadReference;
        FileName = stored.FileName;
        S3Bucket = stored.S3Bucket;
        S3Key = stored.S3Key;
        Status = PackagingFileStatus.Validating;
        ScannedAt = now;
    }

    internal void RecordValidation(PackagingFileCheck check, DateTimeOffset now)
    {
        ErrorCount = check.ErrorCount;
        WarningCount = check.WarningCount;
        RejectionCode = check.RejectionCode;
        RejectionReason = check.RejectionReason;
        Status = check.ErrorCount > 0 ? PackagingFileStatus.Invalid : PackagingFileStatus.Valid;
        ValidatedAt = now;
    }

    /// <summary>
    /// A try at validating the file failed. After the last one the file is Rejected, with the uploader's own code for
    /// a file it couldn't take, so a caller tells the user to upload it again.
    /// </summary>
    internal void RecordValidationFailed()
    {
        ValidationAttempts++;
        if (ValidationAttempts < MaxValidationAttempts)
            return;

        Status = PackagingFileStatus.Rejected;
        RejectionCode = "FILE_UPLOAD_FAILED";
        RejectionReason = "The stored file could not be read to validate it";
    }

    internal void Reject(string? fileName, string? code, string? reason, DateTimeOffset now, string? uploadReference)
    {
        UploadReference = uploadReference;
        FileName = fileName;
        RejectionCode = code;
        RejectionReason = reason;
        Status = PackagingFileStatus.Rejected;
        ScannedAt = now;
    }
}
