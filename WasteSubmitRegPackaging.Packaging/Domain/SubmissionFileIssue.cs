namespace WasteSubmitRegPackaging.Packaging.Domain;

/// <summary>
/// One thing validation found wrong with a file, and every row it found it on. A rule that was broken is one of these,
/// however many rows broke it.
/// </summary>
/// <param name="Code">EPR's code for the rule that was broken. A frontend shows its own text for it.</param>
/// <param name="ColumnName">The column's name in the file. Null when it is about the whole file.</param>
/// <param name="RowNumbers">
/// Every row that broke the rule, in the file's order: 1 is the first row after the header. Empty when it is about the
/// whole file.
/// </param>
internal sealed record PackagingFileIssue(
    PackagingIssueType IssueType, string Code, string? ColumnName, IReadOnlyList<int> RowNumbers)
{
    /// <summary>How many times the rule was broken: once for each row, or once when it is about the whole file.</summary>
    public int Count => RowNumbers.Count == 0 ? 1 : RowNumbers.Count;

    /// <summary>An issue about the whole file, not about any of its rows.</summary>
    public static PackagingFileIssue AboutTheFile(PackagingIssueType issueType, string code) =>
        new(issueType, code, ColumnName: null, RowNumbers: []);
}

/// <summary>
/// One kind of issue recorded against an upload (<c>pkg_submission_file_issue</c>): a rule that was broken, and every
/// row that broke it. It isn't part of the submission aggregate: the list of rows can be very long, and nothing in the
/// workflow depends on it, only on the file's counts.
/// </summary>
internal sealed class SubmissionFileIssue
{
    private SubmissionFileIssue()
    {
        // For EF Core.
    }

    internal SubmissionFileIssue(Guid submissionFileId, PackagingFileIssue issue)
    {
        SubmissionFileId = submissionFileId;
        Code = issue.Code;
        IssueType = issue.IssueType;
        ColumnName = issue.ColumnName;
        IssueCount = issue.Count;
        RowNumbers = [.. issue.RowNumbers];
    }

    public Guid SubmissionFileId { get; private init; }

    public string Code { get; private init; } = null!;

    public PackagingIssueType IssueType { get; private init; }

    public string? ColumnName { get; private init; }

    /// <summary>
    /// How many times the rule was broken. The file's error and warning counts are the sums of these.
    /// </summary>
    public int IssueCount { get; private init; }

    /// <summary>Every row that broke the rule, in the file's order. Empty when the issue is about the whole file.</summary>
    public int[] RowNumbers { get; private init; } = [];
}
