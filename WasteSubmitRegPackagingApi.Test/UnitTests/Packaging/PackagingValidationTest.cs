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
    [InlineData("1234.5")]
    // EPR's rule 01 takes these, but EPR fails the file earlier, with its code 56, which isn't checked here yet.
    [InlineData(" 12345")]
    [InlineData("12345 ")]
    [InlineData("+12345")]
    [InlineData("-12345")]
    [InlineData("\u0661\u0662\u0663\u0664\u0665\u0666")] // Arabic-Indic digits
    public void An_organisation_id_that_is_anything_else_fails(string? organisationId) =>
        Assert.True(new OrganisationIdRule().IsBrokenBy(Row(organisationId)));

    [Theory]
    [InlineData("CW", "PC")]
    [InlineData("CW", "GL")]
    [InlineData("CW", "AL")]
    [InlineData("CW", "ST")]
    // EPR's rule 63 matches the codes exactly. Here their case doesn't matter.
    [InlineData("cw", "gl")]
    [InlineData("Cw", "GL")]
    [InlineData("CW", "pC")]
    public void Self_managed_consumer_waste_of_an_unlikely_material_warns(string packagingType, string packagingMaterial)
    {
        var rule = new PackagingTypePackagingMaterialRule();

        Assert.True(rule.IsBrokenBy(Row("100001", packagingType, packagingMaterial)));
        Assert.Equal((PackagingIssueType.Warning, "63", "packaging_material"), (rule.IssueType, rule.Code, rule.ColumnName));
    }

    [Theory]
    [InlineData("CW", "PL")]
    [InlineData("CW", "WD")]
    [InlineData("CW", "FC")]
    [InlineData("CW", "OT")]
    [InlineData("HH", "GL")]
    [InlineData("OW", "PC")]
    [InlineData(null, "GL")]
    // EPR's rule 63 warns for a CW row with no material. That is left out for now.
    [InlineData("CW", null)]
    public void Any_other_packaging_type_and_material_does_not_warn(string? packagingType, string? packagingMaterial) =>
        Assert.False(new PackagingTypePackagingMaterialRule().IsBrokenBy(Row("100001", packagingType, packagingMaterial)));

    // A file's issues are stored one row per code, so two rules with one code couldn't both be saved.
    [Fact]
    public void No_two_rules_have_the_same_code() =>
        Assert.Equal(PackagingRules.RowRules.Count, PackagingRules.RowRules.Select(rule => rule.Code).Distinct().Count());

    [Fact]
    public async Task A_file_with_no_broken_rules_passes()
    {
        var check = await CheckAsync(s_validator, "organisation_id,packaging_material\n100001,PL\n100002,GL\n");

        Assert.Equal((0, 0), (check.ErrorCount, check.WarningCount));
        Assert.Empty(check.Issues);
    }

    [Fact]
    public async Task A_rule_that_rows_break_is_one_issue_naming_the_column_and_every_row()
    {
        var check = await CheckAsync(
            s_validator, "organisation_id,packaging_material\n100001,PL\n12345,PL\n100002,GL\nabc,GL\n");

        Assert.Equal((2, 0), (check.ErrorCount, check.WarningCount));
        var issue = Assert.Single(check.Issues);
        Assert.Equal((PackagingIssueType.Error, "01", "organisation_id", 2), (issue.IssueType, issue.Code, issue.ColumnName, issue.Count));
        Assert.Equal([2, 4], issue.RowNumbers);
    }

    // EPR fails the whole file for a row with no organisation id, with its code for an empty file. Here the row
    // breaks rule 01 like any other, and the rows after it are still checked.
    [Fact]
    public async Task A_row_with_no_organisation_id_breaks_rule_01_and_the_other_rows_are_still_checked()
    {
        // Row 2 has none, and row 3's is wrong.
        var check = await CheckAsync(s_validator, "organisation_id,packaging_material\n100001,PL\n,PL\nabc,GL\n");

        Assert.Equal((2, 0, null), (check.ErrorCount, check.WarningCount, check.RejectionCode));
        var issue = Assert.Single(check.Issues);
        Assert.Equal((PackagingIssueType.Error, "01", "organisation_id"), (issue.IssueType, issue.Code, issue.ColumnName));
        Assert.Equal([2, 3], issue.RowNumbers);
    }

    [Theory]
    [InlineData("organisation_id,packaging_material\n,\n")] // a row with no values in it
    [InlineData("organisation_id,packaging_material\n   ,PL\n")] // only spaces
    [InlineData("packaging_material\nPL\n")] // no organisation_id column
    public async Task A_file_whose_only_row_has_no_organisation_id_is_not_an_empty_file(string content)
    {
        var check = await CheckAsync(s_validator, content);

        Assert.Null(check.RejectionCode);
        var issue = Assert.Single(check.Issues);
        Assert.Equal("01", issue.Code);
        Assert.Equal([1], issue.RowNumbers);
    }

    [Theory]
    [InlineData("", "80")]
    [InlineData("organisation_id,packaging_material\n", "82")]
    [InlineData("name,address\nA Producer,1 High Street\n", "80")]
    public async Task A_file_with_nothing_to_check_has_one_error_about_the_whole_file(string content, string code)
    {
        var check = await CheckAsync(s_validator, content);

        // It counts once, and names no row or column.
        Assert.Equal((1, 0, code), (check.ErrorCount, check.WarningCount, check.RejectionCode));
        var issue = Assert.Single(check.Issues);
        Assert.Equal((PackagingIssueType.Error, code, null, 1), (issue.IssueType, issue.Code, issue.ColumnName, issue.Count));
        Assert.Empty(issue.RowNumbers);
    }

    [Fact]
    public async Task Every_row_that_breaks_a_rule_is_listed_however_many_there_are()
    {
        // More than EPR lists (1,000 errors and 1,000 warnings). Every third row is right, so the lists have gaps.
        const int rowCount = 3_500;
        var validator = new PackagingRowsValidator([new OrganisationIdRule(), new AlwaysWarns()]);
        var content = new StringBuilder("organisation_id\n");
        for (var row = 1; row <= rowCount; row++)
            content.Append(row % 3 == 0 ? "100001\n" : "bad\n");
        int[] rowsInError = [.. Enumerable.Range(1, rowCount).Where(row => row % 3 != 0)];

        var check = await CheckAsync(validator, content.ToString());

        Assert.Equal(2, check.Issues.Count);
        var error = Assert.Single(check.Issues, issue => issue.IssueType == PackagingIssueType.Error);
        var warning = Assert.Single(check.Issues, issue => issue.IssueType == PackagingIssueType.Warning);
        Assert.Equal(rowsInError, error.RowNumbers);
        Assert.Equal(Enumerable.Range(1, rowCount), warning.RowNumbers);
    }

    [Fact]
    public async Task The_counts_are_what_the_issues_add_up_to()
    {
        var validator = new PackagingRowsValidator([new OrganisationIdRule(), new AlwaysWarns(), new AlwaysWarns("W2")]);

        var check = await CheckAsync(validator, "organisation_id\n100001\nbad\n12\n100002\n");

        // Rows 2 and 3 break the error rule. Each warning rule is broken by all 4 rows, and each time counts.
        Assert.Equal(2, check.ErrorCount);
        Assert.Equal(8, check.WarningCount);
        Assert.Equal(check.ErrorCount, check.Issues.Where(issue => issue.IssueType == PackagingIssueType.Error).Sum(issue => issue.Count));
        Assert.Equal(check.WarningCount, check.Issues.Where(issue => issue.IssueType == PackagingIssueType.Warning).Sum(issue => issue.Count));
    }

    private static PackagingFileRow Row(string? organisationId, string? packagingType = null, string? packagingMaterial = null)
    {
        var values = new string?[PackagingDataFile.Columns.Count];
        values[0] = organisationId;
        values[5] = packagingType;
        values[7] = packagingMaterial;
        return new PackagingFileRow(1, values);
    }

    private static async Task<PackagingFileCheck> CheckAsync(PackagingRowsValidator validator, string content)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return await validator.CheckAsync(stream, TestContext.Current.CancellationToken);
    }

    private sealed class AlwaysWarns(string code = "W") : IPackagingRowRule
    {
        public string Code => code;
        public string ColumnName => "organisation_id";
        public PackagingIssueType IssueType => PackagingIssueType.Warning;
        public bool IsBrokenBy(PackagingFileRow row) => true;
    }
}
