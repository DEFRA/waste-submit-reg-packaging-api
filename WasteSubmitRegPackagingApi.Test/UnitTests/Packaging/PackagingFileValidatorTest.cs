using System.Text;
using NSubstitute;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

public sealed class PackagingFileValidatorTest
{
    // Written out, not taken from the validator, so a change to its list fails here.
    private const string Header =
        "organisation_id,subsidiary_id,submission_period,packaging_activity,packaging_type,packaging_material," +
        "packaging_material_subtype,packaging_material_weight,packaging_material_units," +
        "transitional_packaging_units,from_country,to_country,ram_rag_rating";

    private const string Row = "110001,,2025-H1,SO,HH,PL,Rigid,458,,,,,G";

    public static TheoryData<string> MatchingFiles => new()
    {
        $"{Header}\n{Row}\n",
        $"{Header}\r\n{Row}\r\n",
        $"{Header}\n{Row}",
        $"{Header}\n,,,,,,,,,,,,\n{Row}\n  \n",
        $"\uFEFF{Header}\n{Row}\n",
        $"\"{Header.Replace(",", "\",\"")}\"\n{Row}\n",
        $"{Header}\n{Row.Replace("Rigid", "\"Cork, \"\"natural\"\"\"")}\n"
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
        new string('x', 10_000)
    };

    public static TheoryData<string> FilesWithNoData => new()
    {
        Header,
        $"{Header}\n",
        $"{Header}\r\n\r\n  \r\n",
        $"{Header}\n,,,,,,,,,,,,\n, ,,,,,,,,,,,\n"
    };

    // The row that can't be parsed is the second, so the rows are read to the end.
    public static TheoryData<string> FilesThatCannotBeParsed => new()
    {
        $"{Header}\n{Row}\n{Row.Replace("458", "12.5")}\n",
        $"{Header}\n{Row}\n{Row.Replace("110001", "abc")}\n",
        $"{Header}\n{Row}\n{Row.Replace("Rigid", "\"Rigid")}\n{Row}\n"
    };

    [Theory]
    [MemberData(nameof(MatchingFiles))]
    public async Task A_file_with_the_required_columns_and_a_row_passes(string content) =>
        Assert.Equal(PackagingFileCheck.Passed, await CheckAsync(content));

    [Theory]
    [MemberData(nameof(FilesWithOtherColumns))]
    public async Task A_file_whose_first_line_is_anything_else_has_one_error(string content) =>
        AssertFailed("REQUIRED_COLUMNS_MISSING", await CheckAsync(content));

    [Theory]
    [MemberData(nameof(FilesWithNoData))]
    public async Task A_file_with_the_required_columns_and_no_data_has_one_error(string content) =>
        AssertFailed("NO_DATA_ROWS", await CheckAsync(content));

    [Theory]
    [MemberData(nameof(FilesThatCannotBeParsed))]
    public async Task A_file_with_a_row_that_cannot_be_parsed_has_one_error(string content) =>
        AssertFailed("FILE_NOT_PARSABLE", await CheckAsync(content));

    private static void AssertFailed(string code, PackagingFileCheck check)
    {
        Assert.Equal((1, 0, code), (check.ErrorCount, check.WarningCount, check.RejectionCode));
        Assert.NotNull(check.RejectionReason);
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
