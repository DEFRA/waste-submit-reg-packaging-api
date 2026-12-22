using System.Text;
using NSubstitute;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

public sealed class PackagingFileValidatorTest
{
    // Written out, not taken from the validator, so a change to its list fails here.
    private const string Header =
        "organisation_id,subsidiary_id,organisation_size,submission_period,packaging_activity,packaging_type," +
        "packaging_class,packaging_material,packaging_material_subtype,from_country,to_country," +
        "packaging_material_weight,packaging_material_units,transitional_packaging_units,ram_rag_rating";

    private const string Row = "110001,,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,,,G";

    // The first lines of real_pom_file_data.csv, a file EPR's own tests use (epr-pom-func-producer-validation).
    private const string EprFile =
        Header + "\r\n" +
        "107853,111055,L,2025-H1,IM,NH,P4,PC,,,,5986820,,,\r\n" +
        "107853,111055,L,2025-H1,IM,NH,P4,PL,,,,6233815,,,\r\n" +
        "107853,111055,L,2025-H1,IM,NH,P4,ST,,,,17513348,,,\r\n";

    public static TheoryData<string> MatchingFiles => new()
    {
        $"{Header}\n{Row}\n",
        $"{Header}\r\n{Row}\r\n",
        $"{Header}\n{Row}",
        $"\uFEFF{Header}\n{Row}\n",
        $"\"{Header.Replace(",", "\",\"")}\"\n{Row}\n",
        $"{Header}\n{Row.Replace("Rigid", "\"Cork, \"\"natural\"\"\"")}\n",
        $"{Header}\n{Row.Replace("110001", "\"110001\"")}\n",
        // A value no rule checks yet: the file passes.
        $"{Header}\n{Row}\n{Row.Replace("458", "12.5")}\n"
    };

    public static TheoryData<string> FilesWithOtherColumns => new()
    {
        "",
        $"{Row}\n",
        $"\n{Header}\n",
        $"{Header.Replace(",ram_rag_rating", "")}\n{Row}\n",
        $"{Header},another_column\n{Row}\n",
        $"{Header.Replace("organisation_id,subsidiary_id", "subsidiary_id,organisation_id")}\n{Row}\n",
        $"{Header.Replace("packaging_type", "packaging_kind")}\n{Row}\n",
        $"{Header.Replace("organisation_size,", "").Replace("packaging_class,", "")}\n{Row}\n",
        new string('x', 10_000),
        // The right columns, not written as they must be: in capitals, with a space after each comma, and with the
        // comma a spreadsheet leaves for an empty last column.
        $"{Header.ToUpperInvariant()}\n{Row}\n",
        $"{Header.Replace(",", ", ")}\n{Row}\n",
        $"{Header},\n{Row},\n",
        // Separated by something other than commas.
        $"{Header}\n{Row}\n".Replace(',', ';'),
        $"{Header}\n{Row}\n".Replace(',', '\t'),
        // How an Excel workbook starts, whatever it is named: it is a zip file.
        "PK\u0003\u0004\u0014[Content_Types].xml\n"
    };

    public static TheoryData<string> FilesWithNoData => new()
    {
        Header,
        $"{Header}\n",
        // Blank lines are not rows. A line of spaces is one, with too few values, and so is a row with no values in
        // it, which has no organisation id: see below.
        $"{Header}\r\n\r\n\r\n"
    };

    // The row that can't be parsed is the second, so the rows are read to the end.
    public static TheoryData<string> FilesThatCannotBeParsed => new()
    {
        $"{Header}\n{Row}\n{Row.Replace("Rigid", "\"Rigid")}\n{Row}\n",
        $"{Header}\n{Row}\n{Row.Replace("Rigid", "6\" pot")}\n{Row}\n"
    };

    [Theory]
    [MemberData(nameof(MatchingFiles))]
    public async Task A_file_with_the_required_columns_and_a_row_passes(string content) =>
        Assert.Equal(PackagingFileCheck.Passed, await CheckAsync(content));

    [Fact]
    public async Task A_file_that_EPR_accepts_passes() =>
        Assert.Equal(PackagingFileCheck.Passed, await CheckAsync(EprFile));

    [Theory]
    [MemberData(nameof(FilesWithOtherColumns))]
    public async Task A_file_whose_first_line_is_anything_else_has_one_error(string content) =>
        AssertFailed("80", await CheckAsync(content));

    [Theory]
    [MemberData(nameof(FilesWithNoData))]
    public async Task A_file_with_the_required_columns_and_no_data_has_one_error(string content) =>
        AssertFailed("82", await CheckAsync(content));

    [Theory]
    [MemberData(nameof(FilesThatCannotBeParsed))]
    public async Task A_file_with_a_quotation_mark_out_of_place_has_one_error(string content) =>
        AssertFailed("80", await CheckAsync(content));

    [Fact]
    public async Task A_file_with_a_row_that_breaks_a_rule_has_an_error_for_the_row_and_no_code_for_the_file()
    {
        var check = await CheckAsync($"{Header}\n{Row}\n{Row.Replace("110001", "abc")}\n");

        Assert.Equal((1, 0, null), (check.ErrorCount, check.WarningCount, check.RejectionCode));
        var issue = Assert.Single(check.Issues);
        Assert.Equal(("01", "organisation_id"), (issue.Code, issue.ColumnName));
        Assert.Equal([2], issue.RowNumbers);
    }

    // EPR fails the whole file when a row has fewer values than there are columns: its reader can't read the row. The
    // last is a line of spaces, which is one value.
    [Theory]
    [InlineData("110001,,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,,")]
    [InlineData("110001,,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,")]
    [InlineData("110001,,L")]
    [InlineData("  ")]
    public async Task A_file_with_a_row_that_has_too_few_values_has_one_error(string row)
    {
        AssertFailed("80", await CheckAsync($"{Header}\n{Row}\n{row}\n{Row}\n"));
        AssertFailed("80", await CheckAsync($"{Header}\n{Row}\n{row}"));
        AssertFailed("80", await CheckAsync($"{Header}\n{row}\n"));
    }

    [Fact]
    public async Task A_row_with_more_values_than_there_are_columns_is_read_without_them()
    {
        Assert.Equal(PackagingFileCheck.Passed, await CheckAsync($"{Header}\n{Row},extra,more\n"));
    }

    // EPR fails the whole file when a row has no organisation id, with its code for a file with no rows (82). Here it
    // is error 01 on the row, so the user is told which row. The first is a row with no values in it.
    [Theory]
    [InlineData(",,,,,,,,,,,,,,")]
    [InlineData(",,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,,,G")]
    [InlineData("   ,,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,,,G")]
    public async Task A_file_with_a_row_that_has_no_organisation_id_has_an_error_for_the_row(string row)
    {
        AssertOrganisationIdError([2], await CheckAsync($"{Header}\n{Row}\n{row}\n{Row}\n"));
        AssertOrganisationIdError([1, 2], await CheckAsync($"{Header}\n{row}\n{Row.Replace("110001", "abc")}\n"));
        AssertOrganisationIdError([1], await CheckAsync($"{Header}\n{row}\n"));
    }

    // As in EPR, which reads every row before it looks at any organisation id.
    [Fact]
    public async Task A_row_that_cannot_be_read_fails_the_whole_file_whatever_the_rows_before_it_have()
    {
        AssertFailed("80", await CheckAsync($"{Header}\n,,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,,,G\n110001,,L\n"));
    }

    // The file as a whole is not rejected: it has rule 01's error, naming the rows.
    private static void AssertOrganisationIdError(int[] rowNumbers, PackagingFileCheck check)
    {
        Assert.Equal((rowNumbers.Length, 0, null), (check.ErrorCount, check.WarningCount, check.RejectionCode));
        var issue = Assert.Single(check.Issues);
        Assert.Equal(("01", "organisation_id"), (issue.Code, issue.ColumnName));
        Assert.Equal(rowNumbers, issue.RowNumbers);
    }

    // The whole file failed: one error, with its code on the file and as the one issue, which names no row.
    private static void AssertFailed(string code, PackagingFileCheck check)
    {
        Assert.Equal((1, 0, code), (check.ErrorCount, check.WarningCount, check.RejectionCode));
        Assert.NotNull(check.RejectionReason);
        var issue = Assert.Single(check.Issues);
        Assert.Equal((code, 1), (issue.Code, issue.Count));
        Assert.Empty(issue.RowNumbers);
    }

    private static Task<PackagingFileCheck> CheckAsync(string content)
    {
        var file = new StoredFile("packaging.csv", "bucket", "key");
        var fileStore = Substitute.For<IPackagingFileStore>();
        fileStore.OpenReadAsync(file, Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream(Encoding.UTF8.GetBytes(content)));

        return new PackagingFileValidator(fileStore).CheckAsync(file, TestContext.Current.CancellationToken);
    }
}
