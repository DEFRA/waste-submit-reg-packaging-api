using System.Text;
using WasteSubmitRegPackaging.Packaging.Application;
using WasteSubmitRegPackaging.Packaging.Application.Validation;
using WasteSubmitRegPackaging.Packaging.Application.Validation.Rules;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

public sealed class PackagingValidationTest
{
    private static readonly PackagingRowsValidator s_validator = new(PackagingRules.RowRules);

    [Theory]
    [InlineData("100001")]
    [InlineData("000111")]
    public void An_organisation_id_of_6_digits_passes(string organisationId) =>
        Assert.False(new OrganisationIdRule().IsBrokenBy(Row(organisationId)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("      ")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    [InlineData("10000A")]
    [InlineData("12 456")]
    [InlineData(" 12345")]
    [InlineData("+12345")]
    [InlineData("-12345")]
    [InlineData("1234.5")]
    [InlineData("\u0661\u0662\u0663\u0664\u0665\u0666")] // Arabic-Indic digits
    public void An_organisation_id_that_is_not_6_digits_fails(string? organisationId) =>
        Assert.True(new OrganisationIdRule().IsBrokenBy(Row(organisationId)));

    [Fact]
    public async Task A_file_with_no_broken_rules_passes()
    {
        var check = await CheckAsync(s_validator, "organisation_id,packaging_material\n100001,PL\n100002,GL\n");

        Assert.Equal((0, 0), (check.ErrorCount, check.WarningCount));
        Assert.Empty(check.Issues);
    }

    [Fact]
    public async Task Each_row_that_breaks_a_rule_is_an_issue_naming_the_row_and_column()
    {
        var check = await CheckAsync(
            s_validator, "organisation_id,packaging_material\n100001,PL\n,PL\n100002,GL\nabc,GL\n");

        Assert.Equal((2, 0), (check.ErrorCount, check.WarningCount));
        Assert.Equal(
            [
                new PackagingFileIssue(PackagingIssueType.Error, "01", 2, "organisation_id"),
                new PackagingFileIssue(PackagingIssueType.Error, "01", 4, "organisation_id")
            ],
            check.Issues);
    }

    [Fact]
    public async Task A_file_with_no_organisation_id_column_fails_on_every_row()
    {
        var check = await CheckAsync(s_validator, "packaging_material\nPL\nGL\n");

        Assert.Equal(2, check.ErrorCount);
    }

    [Theory]
    [InlineData("", "82")]
    [InlineData("organisation_id,packaging_material\n", "82")]
    [InlineData("name,address\nA Producer,1 High Street\n", "80")]
    public async Task A_file_with_nothing_to_check_has_one_error_about_the_whole_file(string content, string code)
    {
        var check = await CheckAsync(s_validator, content);

        Assert.Equal((1, 0), (check.ErrorCount, check.WarningCount));
        Assert.Equal(new PackagingFileIssue(PackagingIssueType.Error, code, null, null), Assert.Single(check.Issues));
    }

    [Fact]
    public async Task Errors_and_warnings_are_each_listed_up_to_the_limit_and_counted_in_full()
    {
        const int rowCount = PackagingRowsValidator.MaxListed + 5;
        var validator = new PackagingRowsValidator([new OrganisationIdRule(), new AlwaysWarns()]);
        var content = new StringBuilder("organisation_id\n");
        for (var i = 0; i < rowCount; i++)
            content.Append("bad\n");

        var check = await CheckAsync(validator, content.ToString());

        Assert.Equal((rowCount, rowCount), (check.ErrorCount, check.WarningCount));
        Assert.Equal(PackagingRowsValidator.MaxListed, check.Issues.Count(issue => issue.IssueType == PackagingIssueType.Error));
        Assert.Equal(PackagingRowsValidator.MaxListed, check.Issues.Count(issue => issue.IssueType == PackagingIssueType.Warning));
    }

    private static PackagingFileRow Row(string? organisationId)
    {
        var values = new string?[PackagingDataFile.Columns.Count];
        values[0] = organisationId;
        return new PackagingFileRow(1, values);
    }

    private static async Task<PackagingFileCheck> CheckAsync(PackagingRowsValidator validator, string content)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return await validator.CheckAsync(stream, TestContext.Current.CancellationToken);
    }

    private sealed class AlwaysWarns : IPackagingRowRule
    {
        public string Code => "W";
        public string ColumnName => "organisation_id";
        public PackagingIssueType IssueType => PackagingIssueType.Warning;
        public bool IsBrokenBy(PackagingFileRow row) => true;
    }
}
