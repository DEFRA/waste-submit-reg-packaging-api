namespace WasteSubmitRegPackaging.Packaging.Domain;

/// <summary>Something validation found wrong with a file.</summary>
/// <param name="Code">EPR's code for the rule that was broken. A frontend shows its own text for it.</param>
/// <param name="RowNumber">The row's place in the file: 1 is the first after the header. Null when it is about the whole file.</param>
/// <param name="ColumnName">The column's name in the file. Null when it is about the whole file.</param>
internal sealed record PackagingFileIssue(PackagingIssueType IssueType, string Code, int? RowNumber, string? ColumnName);

/// <summary>
/// One issue recorded against an upload (<c>pkg_submission_file_issue</c>). It isn't part of the submission aggregate:
/// a file can have thousands, and nothing in the workflow depends on them, only on the file's counts.
/// </summary>
internal sealed class SubmissionFileIssue
{
    private SubmissionFileIssue()
    {
        // For EF Core.
    }

    internal SubmissionFileIssue(Guid submissionFileId, int issueNumber, PackagingFileIssue issue)
    {
        SubmissionFileId = submissionFileId;
        IssueNumber = issueNumber;
        IssueType = issue.IssueType;
        Code = issue.Code;
        RowNumber = issue.RowNumber;
        ColumnName = issue.ColumnName;
    }

    public Guid SubmissionFileId { get; private init; }

    /// <summary>The issue's place among the file's, from 1.</summary>
    public int IssueNumber { get; private init; }

    public PackagingIssueType IssueType { get; private init; }

    public string Code { get; private init; } = null!;

    public int? RowNumber { get; private init; }

    public string? ColumnName { get; private init; }
}
