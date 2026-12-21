using System.Text;
using WasteSubmitRegPackaging.Packaging.Application;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

public sealed class PackagingDataFileTest
{
    private const string Header =
        "organisation_id,subsidiary_id,organisation_size,submission_period,packaging_activity,packaging_type," +
        "packaging_class,packaging_material,packaging_material_subtype,from_country,to_country," +
        "packaging_material_weight,packaging_material_units,transitional_packaging_units,ram_rag_rating";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_row_is_read_with_its_numbers_as_numbers_and_numbered_from_one()
    {
        var rows = await ReadAsync(
            Header + "\n" +
            "100001,,L,2026-H1,SO,HH,P1,PL,,,,2500,,,R\n" +
            "100001,SUB1,L,2026-H1,SO,HDC,,GL,,EN,SC,12,3400,,\n");

        Assert.Equal([1, 2], rows.Select(row => row.RowNumber));
        Assert.Equal(
            [100001, null, "L", "2026-H1", "SO", "HH", "P1", "PL", null, null, null, 2500L, null, null, "R"],
            rows[0].Values);
        Assert.Equal("SUB1", rows[1].Values[1]);
        Assert.Equal(3400L, rows[1].Values[12]);
    }

    [Fact]
    public async Task A_row_read_as_text_has_each_column_under_its_own_name_and_keeps_spaces()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Header + "\n1 ,2,3,4,5,6,7,8,9,10,11,12,13,14,15\n"));
        var rows = new List<PackagingFileRow>();
        await foreach (var read in PackagingDataFile.ReadRowsAsync(stream, Ct))
            rows.Add(read);

        var row = Assert.Single(rows);
        Assert.Equal(
            ["1 ", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13", "14", "15"],
            [
                row.OrganisationId, row.SubsidiaryId, row.OrganisationSize, row.SubmissionPeriod, row.PackagingActivity,
                row.PackagingType, row.PackagingClass, row.PackagingMaterial, row.PackagingMaterialSubtype, row.FromCountry,
                row.ToCountry, row.PackagingMaterialWeight, row.PackagingMaterialUnits, row.TransitionalPackagingUnits,
                row.RamRagRating
            ]);
    }

    [Fact]
    public async Task A_quoted_value_keeps_its_comma()
    {
        var rows = await ReadAsync(Header + "\n100001,,L,2026-H1,SO,HH,P1,OT,\"Cork, natural\",,,2500,,,\n");

        Assert.Equal("Cork, natural", Assert.Single(rows).Values[8]);
    }

    [Fact]
    public async Task A_weight_beyond_an_int_is_read()
    {
        var rows = await ReadAsync(Header + "\n100001,,L,2026-H1,SO,HH,P1,PL,,,,9000000000,,,\n");

        Assert.Equal(9_000_000_000L, Assert.Single(rows).Values[11]);
    }

    [Theory]
    [InlineData("abc,,L,2026-H1,SO,HH,P1,PL,,,,2500,,,", "organisation_id")]
    [InlineData("100001,,L,2026-H1,SO,HH,P1,PL,,,,12.5,,,", "packaging_material_weight")]
    [InlineData("100001,,L,2026-H1,SO,HH,P1,PL,,,,\"1,250\",,,", "packaging_material_weight")]
    [InlineData("100001,,L,2026-H1,SO,HH,P1,PL,,,,2500,many,,", "packaging_material_units")]
    [InlineData("100001,,L,2026-H1,SO,HH,P1,PL,,,,2500,,1e3,", "transitional_packaging_units")]
    public async Task A_number_column_that_does_not_hold_a_whole_number_cannot_be_read(string row, string column)
    {
        var refused = await Assert.ThrowsAsync<InvalidDataException>(
            () => ReadAsync(Header + "\n100001,,L,2026-H1,SO,HH,P1,PL,,,,2500,,,\n" + row + "\n"));

        Assert.Contains("Row 2", refused.Message);
        Assert.Contains(column, refused.Message);
    }

    [Fact]
    public async Task A_quotation_mark_that_is_out_of_place_or_never_closed_cannot_be_read()
    {
        const string row = "100001,,L,2026-H1,SO,HH,P1,OT,Cork,,,2500,,,\n";
        var rest = string.Concat(Enumerable.Repeat(row, 1_000));

        foreach (var value in new[] { "\"Cork", "6\" pot", "\"Cork\" natural" })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync($"{Header}\n{row.Replace("Cork", value)}"));
            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync($"{Header}\n{row.Replace("Cork", value)}{rest}"));
        }
    }

    [Fact]
    public async Task Columns_are_found_by_name_whatever_their_order_or_case_and_a_missing_one_is_null()
    {
        var rows = await ReadAsync("Packaging_Material , ORGANISATION_ID,something_else\nPL,100001,x\n");

        var values = Assert.Single(rows).Values;
        Assert.Equal(100001, values[0]);
        Assert.Equal("PL", values[7]);
        Assert.Equal(13, values.Count(value => value is null));
    }

    [Fact]
    public async Task A_file_with_only_a_header_has_no_rows()
    {
        Assert.Empty(await ReadAsync(Header + "\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("name,address\nA Producer,1 High Street\n")]
    public async Task A_file_that_is_not_packaging_data_cannot_be_read(string content)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(content));
    }

    private static async Task<List<PackagingDataRow>> ReadAsync(string content)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var rows = new List<PackagingDataRow>();
        await foreach (var row in PackagingDataFile.ReadAsync(stream, Ct))
            rows.Add(row);
        return rows;
    }
}
