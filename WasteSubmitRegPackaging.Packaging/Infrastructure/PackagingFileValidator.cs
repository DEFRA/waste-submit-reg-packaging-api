using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Infrastructure;

/// <summary>
/// Checks that the first line of a stored file has the required columns, in order, and that there is a row under it.
/// What is in the rows isn't checked yet.
/// </summary>
internal sealed class PackagingFileValidator(IStoredFileReader fileReader) : IPackagingFileValidator
{
    /// <summary>The columns of a packaging data file, in the order they must appear.</summary>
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

    // Far longer than the required header and a row. A large file is never read into memory whole.
    private const int MaxLengthRead = 4096;

    public async Task<PackagingFileCheck> CheckAsync(StoredFile file, CancellationToken cancellationToken)
    {
        var lines = await ReadFirstLinesAsync(file, cancellationToken);

        if (!HasRequiredColumns(lines[0]))
            return PackagingFileCheck.RequiredColumnsMissing;

        return HasData(lines) ? PackagingFileCheck.Passed : PackagingFileCheck.NoDataRows;
    }

    private static bool HasRequiredColumns(string firstLine) =>
        firstLine.Split(',').Select(column => column.Trim('"')).SequenceEqual(RequiredColumns);

    // Check for rows that are blank or that only have commas.
    private static bool HasData(string[] lines) =>
        lines.Skip(1).Any(line => !string.IsNullOrWhiteSpace(line.Replace(",", "")));

    private async Task<string[]> ReadFirstLinesAsync(StoredFile file, CancellationToken cancellationToken)
    {
        await using var stored = await fileReader.OpenAsync(file, cancellationToken);

        using var reader = new StreamReader(stored);

        var buffer = new char[MaxLengthRead];
        var length = await reader.ReadBlockAsync(buffer, cancellationToken);

        return new string(buffer, 0, length).Split('\r', '\n');
    }
}
