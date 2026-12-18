using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// Checks that a stored file has the required columns, in order, that its CSV can be parsed, and that there is data
/// in its rows. These are EPR's whole-file checks, with EPR's error codes. The values are read as text and none is
/// checked: whether they are right (a whole number, the codes, the period) is for the row rules.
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

    public async Task<PackagingFileCheck> CheckAsync(StoredFile file, CancellationToken cancellationToken)
    {
        if (!await HasRequiredColumnsAsync(file, cancellationToken))
            return PackagingFileCheck.RequiredColumnsMissing;

        var hasData = false;
        try
        {
            await using var content = await fileStore.OpenReadAsync(file, cancellationToken);
            await foreach (var row in PackagingDataFile.ReadTextAsync(content, cancellationToken))
                hasData = hasData || row.Values.Any(value => value is not null);
        }
        catch (InvalidDataException exception)
        {
            return PackagingFileCheck.NotParsable(exception.Message);
        }

        return hasData ? PackagingFileCheck.Passed : PackagingFileCheck.NoDataRows;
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
