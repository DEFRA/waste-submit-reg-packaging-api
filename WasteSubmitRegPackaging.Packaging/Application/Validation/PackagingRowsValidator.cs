using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation;

/// <summary>
/// Reads the rows of a packaging file and checks each against the rules. It is given the content and nothing else, so
/// it doesn't depend on where the file is stored or on anything being recorded about it. It doesn't check the header:
/// <see cref="PackagingFileValidator"/> has done that.
///
/// Two things it finds are about the whole file, and are then the only error: a CSV that can't be parsed (EPR's code
/// 80) and no data in the rows (82).
///
/// Every row that breaks a rule is recorded: there is no limit, unlike EPR, which stops listing at 1,000
/// (<c>MaxIssuesToProcess</c>). Only the row's number is kept, so a file that breaks a rule on every row costs one
/// number a row for that rule.
/// </summary>
internal sealed class PackagingRowsValidator(IReadOnlyList<IPackagingRowRule> rules)
{
    public async Task<PackagingFileCheck> CheckAsync(Stream content, CancellationToken cancellationToken)
    {
        // The rows that broke each rule, in the order of the rules. Rows are read in the file's order, so each list is too.
        var brokenBy = rules.Select(_ => new List<int>()).ToArray();
        var hasData = false;

        try
        {
            await foreach (var row in PackagingDataFile.ReadRowsAsync(content, cancellationToken))
            {
                // A row with nothing in it, such as a line of commas under the data, isn't data: no rule is asked
                // about it. It still has its place in the file, so the rows after it keep their numbers.
                if (row.Values.All(value => value is null))
                    continue;

                hasData = true;

                for (var i = 0; i < rules.Count; i++)
                {
                    if (rules[i].IsBrokenBy(row))
                        brokenBy[i].Add(row.RowNumber);
                }
            }
        }
        catch (InvalidDataException exception)
        {
            return PackagingFileCheck.NotParsable(exception.Message);
        }

        if (!hasData)
            return PackagingFileCheck.NoDataRows;

        // One issue for each rule that was broken, naming every row that broke it.
        var issues = rules
            .Select((rule, i) => new PackagingFileIssue(rule.IssueType, rule.Code, rule.ColumnName, brokenBy[i]))
            .Where(issue => issue.RowNumbers.Count > 0)
            .ToList();

        return issues.Count == 0 ? PackagingFileCheck.Passed : new PackagingFileCheck(issues);
    }
}
