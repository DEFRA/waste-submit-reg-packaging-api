using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation.Rules;

/// <summary>
/// <c>organisation_id</c> must be exactly 6 digits.
///
/// This is stricter than EPR's <c>ProducerIdValidator</c>, which also takes a sign or a space in place of a digit,
/// such as <c>+12345</c>. In EPR those files fail before that rule runs: the id has to be the organisation's own
/// reference number (its code 56), which isn't checked here yet. So they fail in EPR, and must fail here.
///
/// A row with no <c>organisation_id</c> at all breaks this rule too, including a row with no values in it. That
/// differs from EPR, where the row never reaches the rule: its splitter can't group a row without an id, and fails
/// the whole file with 82, "the file is empty". EPR's rule itself fails a missing id, as this one does.
/// </summary>
internal sealed class OrganisationIdRule : IPackagingRowRule
{
    private const int Length = 6;

    public string Code => "01";

    public string ColumnName => "organisation_id";

    public PackagingIssueType IssueType => PackagingIssueType.Error;

    public bool IsBrokenBy(PackagingFileRow row) =>
        row.OrganisationId is not { Length: Length } organisationId || !organisationId.All(char.IsAsciiDigit);
}
