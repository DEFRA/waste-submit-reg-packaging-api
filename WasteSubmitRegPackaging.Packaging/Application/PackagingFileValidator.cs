using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// Checks that a stored file has the required columns, in order, that all of its rows can be parsed, and that there is
/// data in them. It parses with <see cref="PackagingDataFile"/>, as writing the rows of a submitted file does, so a
/// file that passes can also be written. Whether the values are right (the codes, the period) isn't checked yet.
/// </summary>
internal sealed class PackagingFileValidator(IPackagingFileStore fileStore) : IPackagingFileValidator
{
    /// <summary>
    /// The columns a producer's file must have, in the order they must appear. Not all of
    /// <see cref="PackagingDataFile.Columns"/>: organisation_size and packaging_class aren't asked for.
    /// </summary>
    internal static readonly string[] RequiredColumns =
    [
        "organisation_id",
        "subsidiary_id",
        "submission_period",
        "packaging_activity",
        "packaging_type",
        "packaging_material",
        "packaging_material_subtype",
        "packaging_material_weight",
        "packaging_material_units",
        "transitional_packaging_units",
        "from_country",
        "to_country",
        "ram_rag_rating"
    ];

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
            await foreach (var row in PackagingDataFile.ReadAsync(content, cancellationToken))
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
