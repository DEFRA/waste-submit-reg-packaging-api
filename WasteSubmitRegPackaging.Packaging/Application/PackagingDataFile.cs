using System.Globalization;
using System.Runtime.CompilerServices;
using CsvHelper;
using CsvHelper.Configuration;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// One data row of a packaging file.
/// </summary>
/// <param name="RowNumber">The row's place in the file: 1 is the first row after the header.</param>
/// <param name="Values">
/// One value per column of <see cref="PackagingDataFile.Columns"/>, in that order: a string, an int or a long, as
/// the column's type says. Null when the file has no such column or the value is empty.
/// </param>
internal sealed record PackagingDataRow(int RowNumber, IReadOnlyList<object?> Values);

/// <summary>What a column of a packaging file holds, which is also its column type in the database.</summary>
internal enum PackagingDataColumnType
{
    /// <summary>A code or free text: <c>text</c>.</summary>
    Text,

    /// <summary>A whole number that fits an int: <c>integer</c>.</summary>
    Integer,

    /// <summary>A whole number that can be large, such as a weight: <c>bigint</c>.</summary>
    BigInteger
}

/// <summary>One data row of a packaging file as it was written, before any value is checked.</summary>
/// <param name="RowNumber">The row's place in the file: 1 is the first row after the header.</param>
/// <param name="Values">
/// One value per column of <see cref="PackagingDataFile.Columns"/>, in that order. Null when the file has no such
/// column, or the value is empty or only spaces. Spaces around a value are kept.
/// </param>
internal sealed record PackagingFileRow(int RowNumber, IReadOnlyList<string?> Values)
{
    public string? OrganisationId => Values[0];
    public string? SubsidiaryId => Values[1];
    public string? OrganisationSize => Values[2];
    public string? SubmissionPeriod => Values[3];
    public string? PackagingActivity => Values[4];
    public string? PackagingType => Values[5];
    public string? PackagingClass => Values[6];
    public string? PackagingMaterial => Values[7];
    public string? PackagingMaterialSubtype => Values[8];
    public string? FromCountry => Values[9];
    public string? ToCountry => Values[10];
    public string? PackagingMaterialWeight => Values[11];
    public string? PackagingMaterialUnits => Values[12];
    public string? TransitionalPackagingUnits => Values[13];
    public string? RamRagRating => Values[14];
}

/// <param name="Name">The header name in the file, and the column name in <c>pkg_packaging_data_row</c>.</param>
internal sealed record PackagingDataColumn(string Name, PackagingDataColumnType Type);

/// <summary>
/// Reads a packaging data (POM) CSV file row by row, so a large file is never held in memory.
/// <see cref="ReadRowsAsync"/> gives every value as text and checks none: validation reads the rows with it.
/// <see cref="ReadAsync"/> gives the values as the rows table holds them, so the only thing it checks about a value
/// is that a number column holds a whole number.
/// </summary>
internal static class PackagingDataFile
{
    /// <summary>
    /// The file's columns, in EPR's order. They are also the columns of <c>pkg_packaging_data_row</c>. The number
    /// columns are the ones EPR's file rules require to be whole numbers.
    /// </summary>
    public static readonly IReadOnlyList<PackagingDataColumn> Columns =
    [
        new("organisation_id", PackagingDataColumnType.Integer),
        new("subsidiary_id", PackagingDataColumnType.Text),
        new("organisation_size", PackagingDataColumnType.Text),
        new("submission_period", PackagingDataColumnType.Text),
        new("packaging_activity", PackagingDataColumnType.Text),
        new("packaging_type", PackagingDataColumnType.Text),
        new("packaging_class", PackagingDataColumnType.Text),
        new("packaging_material", PackagingDataColumnType.Text),
        new("packaging_material_subtype", PackagingDataColumnType.Text),
        new("from_country", PackagingDataColumnType.Text),
        new("to_country", PackagingDataColumnType.Text),
        new("packaging_material_weight", PackagingDataColumnType.BigInteger),
        new("packaging_material_units", PackagingDataColumnType.BigInteger),
        new("transitional_packaging_units", PackagingDataColumnType.BigInteger),
        new("ram_rag_rating", PackagingDataColumnType.Text)
    ];

    // Far longer than any value. A quotation mark that is never closed makes the rest of the file one value.
    private const int MaxValueLength = 10_000;

    /// <exception cref="InvalidDataException">
    /// The file has no header, its header has none of the columns, a quotation mark is out of place or never closed,
    /// a row has fewer values than there are columns, or a number column holds something that is not a whole number.
    /// </exception>
    public static async IAsyncEnumerable<PackagingDataRow> ReadAsync(
        Stream content, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in ReadRowsAsync(content, cancellationToken))
        {
            var values = new object?[Columns.Count];
            for (var i = 0; i < Columns.Count; i++)
                values[i] = row.Values[i] is { } value ? Typed(value, Columns[i], row.RowNumber) : null;

            yield return new PackagingDataRow(row.RowNumber, values);
        }
    }

    /// <summary>The rows with every value as text, whatever its column's type. No value is checked.</summary>
    /// <exception cref="InvalidDataException">
    /// The file has no header, its header has none of the columns, a quotation mark is out of place or never closed,
    /// or a row has fewer values than there are columns.
    /// </exception>
    public static async IAsyncEnumerable<PackagingFileRow> ReadRowsAsync(
        Stream content, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var configuration = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            PrepareHeaderForMatch = args => args.Header.Trim().ToLowerInvariant(),
            BadDataFound = _ => throw BadQuotes(),
            MaxFieldSize = MaxValueLength
        };

        using var reader = new StreamReader(content);
        using var csv = new CsvReader(reader, configuration);

        if (!await ReadRowAsync(csv) || !csv.ReadHeader())
            throw new InvalidDataException("The packaging file is empty.");

        var header = csv.HeaderRecord!.Select(name => name.Trim().ToLowerInvariant()).ToHashSet();
        var present = Columns.Select(column => header.Contains(column.Name)).ToArray();
        if (!present.Contains(true))
            throw new InvalidDataException("The packaging file's header has none of the packaging data columns.");

        var rowNumber = 0;
        while (await ReadRowAsync(csv))
        {
            cancellationToken.ThrowIfCancellationRequested();

            rowNumber++;

            // EPR's reader refuses a row with fewer values than the header has columns, and with it the whole file.
            // More values than columns are ignored, there and here.
            if (csv.Parser.Count < csv.HeaderRecord!.Length)
                throw new InvalidDataException(
                    $"Row {rowNumber} of the packaging file has fewer values than there are columns.");

            var values = new string?[Columns.Count];
            for (var i = 0; i < Columns.Count; i++)
            {
                var value = present[i] ? csv.GetField(Columns[i].Name) : null;
                values[i] = string.IsNullOrWhiteSpace(value) ? null : value;
            }

            yield return new PackagingFileRow(rowNumber, values);
        }
    }

    private static async Task<bool> ReadRowAsync(CsvReader csv)
    {
        try
        {
            return await csv.ReadAsync();
        }
        catch (MaxFieldSizeException)
        {
            throw BadQuotes();
        }
    }

    private static InvalidDataException BadQuotes() =>
        new("The packaging file has a quotation mark that is out of place or never closed.");

    // Whole numbers as EPR's file rules read them: digits with an optional sign, so no decimals and no separators.
    private static object Typed(string value, PackagingDataColumn column, int rowNumber)
    {
        switch (column.Type)
        {
            case PackagingDataColumnType.Integer
                when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number):
                return number;
            case PackagingDataColumnType.BigInteger
                when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number):
                return number;
            case PackagingDataColumnType.Text:
                return value;
            default:
                throw new InvalidDataException(
                    $"Row {rowNumber} of the packaging file has a {column.Name} that is not a whole number.");
        }
    }
}
