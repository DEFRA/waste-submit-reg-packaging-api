using WasteSubmitRegPackaging.Packaging.Application.Validation;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// Validates a stored file. First come EPR's whole-file checks, with EPR's error codes: the file has the required
/// columns, in order, its CSV can be parsed, and there is data in its rows. A file that fails one of them has that one
/// error and its rows aren't checked. Then every row is checked against the rules in <see cref="PackagingRules"/>.
///
/// The values are read as text. Whether they are right (a whole number, the codes, the period) is for the row rules.
/// </summary>
internal sealed class PackagingFileValidator(IPackagingFileStore fileStore) : IPackagingFileValidator
{
    /// <summary>
    /// The columns a producer's file must have, in the order they must appear: EPR's 15, which are
    /// <see cref="PackagingDataFile.Columns"/>.
    /// </summary>
    internal static readonly string[] RequiredColumns =
        PackagingDataFile.Columns.Select(column => column.Name).ToArray();

    // Far longer than the required header. A large file with no line breaks is never read into memory whole.
    private const int MaxHeaderLength = 4096;

    private static readonly PackagingRowsValidator s_rows = new(PackagingRules.RowRules);

    public async Task<PackagingFileCheck> CheckAsync(StoredFile file, CancellationToken cancellationToken)
    {
        if (!await HasRequiredColumnsAsync(file, cancellationToken))
            return PackagingFileCheck.RequiredColumnsMissing;

        // The rows are read once: for the rules, and to find a CSV that can't be parsed or has no data.
        await using var content = await fileStore.OpenReadAsync(file, cancellationToken);
        return await s_rows.CheckAsync(content, cancellationToken);
    }

    private async Task<bool> HasRequiredColumnsAsync(StoredFile file, CancellationToken cancellationToken)
    {
        await using var content = await fileStore.OpenReadAsync(file, cancellationToken);
        using var reader = new StreamReader(content);

        var buffer = new char[MaxHeaderLength];
        var length = await reader.ReadBlockAsync(buffer, cancellationToken);
        var firstLine = new string(buffer, 0, length).Split('\r', '\n')[0];

        return firstLine.Split(',').Select(column => column.Trim('"')).SequenceEqual(RequiredColumns);
    }
}
