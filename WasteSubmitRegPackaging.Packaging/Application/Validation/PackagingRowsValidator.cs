using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation;

/// <summary>
/// Checks every row of a packaging file against the rules. It is given the content and nothing else, so it doesn't
/// depend on where the file is stored or on anything being recorded about it.
/// </summary>
internal sealed class PackagingRowsValidator(IReadOnlyList<IPackagingRowRule> rules)
{
    /// <summary>
    /// How many errors, and how many warnings, are listed for a file. EPR's limit (<c>MaxIssuesToProcess</c>). The
    /// counts go on past it.
    /// </summary>
    internal const int MaxListed = 1000;

    public async Task<PackagingFileCheck> CheckAsync(Stream content, CancellationToken cancellationToken)
    {
        var issues = new List<PackagingFileIssue>();
        var errorCount = 0;
        var warningCount = 0;
        var hasRows = false;

        try
        {
            await foreach (var row in PackagingDataFile.ReadRowsAsync(content, cancellationToken))
            {
                hasRows = true;

                foreach (var rule in rules)
                {
                    if (!rule.IsBrokenBy(row))
                        continue;

                    var count = rule.IssueType == PackagingIssueType.Error ? ++errorCount : ++warningCount;
                    if (count <= MaxListed)
                        issues.Add(new PackagingFileIssue(rule.IssueType, rule.Code, row.RowNumber, rule.ColumnName));
                }
            }
        }
        catch (UnreadablePackagingFileException exception)
        {
            return PackagingFileCheck.Unreadable(exception.Code);
        }

        return hasRows
            ? new PackagingFileCheck(errorCount, warningCount) { Issues = issues }
            : PackagingFileCheck.Unreadable(UnreadablePackagingFileException.Empty);
    }
}
