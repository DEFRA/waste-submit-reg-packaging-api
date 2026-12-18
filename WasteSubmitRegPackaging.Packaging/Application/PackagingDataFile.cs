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

/// <param name="Name">The header name in the file, and the column name in <c>pkg_packaging_data_row</c>.</param>
internal sealed record PackagingDataColumn(string Name, PackagingDataColumnType Type);

/// <summary>
/// Reads a packaging data (POM) CSV file row by row, so a large file is never held in memory.
/// <see cref="ReadAsync"/> gives the values as the rows table holds them, so the only thing it checks about a value
/// is that a number column holds a whole number. <see cref="ReadTextAsync"/> gives every value as text and checks
/// none: <see cref="PackagingFileValidator"/> uses it to check that a file can be parsed.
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
    /// or a number column holds something that is not a whole number.
    /// </exception>
    public static async IAsyncEnumerable<PackagingDataRow> ReadAsync(
        Stream content, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in ReadTextAsync(content, cancellationToken))
        {
            var values = new object?[Columns.Count];
            for (var i = 0; i < Columns.Count; i++)
                values[i] = row.Values[i] is string value ? Typed(value, Columns[i], row.RowNumber) : null;

            yield return row with { Values = values };
        }
    }

    /// <summary>The rows with every value as text, whatever its column's type. No value is checked.</summary>
    /// <exception cref="InvalidDataException">
    /// The file has no header, its header has none of the columns, or a quotation mark is out of place or never closed.
    /// </exception>
    public static async IAsyncEnumerable<PackagingDataRow> ReadTextAsync(
        Stream content, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var configuration = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            PrepareHeaderForMatch = args => args.Header.Trim().ToLowerInvariant(),
            MissingFieldFound = null,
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
            var values = new object?[Columns.Count];
            for (var i = 0; i < Columns.Count; i++)
            {
                var value = present[i] ? csv.GetField(Columns[i].Name) : null;
                values[i] = string.IsNullOrWhiteSpace(value) ? null : value;
            }

            yield return new PackagingDataRow(rowNumber, values);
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
