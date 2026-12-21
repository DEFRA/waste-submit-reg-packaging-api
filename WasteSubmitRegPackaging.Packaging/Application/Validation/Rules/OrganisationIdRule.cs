using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation.Rules;

/// <summary>
/// <c>organisation_id</c> must be given, and be exactly 6 digits. EPR's <c>ProducerIdValidator</c>, but stricter: EPR
/// also takes 6 characters that read as a number, such as <c>+12345</c> or a space and 5 digits.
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
