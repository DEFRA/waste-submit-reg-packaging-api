using System.Globalization;
using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation.Rules;

/// <summary>
/// <c>organisation_id</c> must be 6 characters that read as a whole number. This is EPR's <c>ProducerIdValidator</c>
/// exactly, so a file gets this error here on the rows it gets it on in EPR. It means 6 digits, and it also takes a
/// sign or a space in place of a digit, such as <c>+12345</c> or a space and 5 digits, because EPR does.
///
/// A row with no <c>organisation_id</c> at all never reaches this rule: it fails the whole file
/// (<see cref="PackagingRowsValidator"/>), as it does in EPR.
/// </summary>
internal sealed class OrganisationIdRule : IPackagingRowRule
{
    private const int Length = 6;

    public string Code => "01";

    public string ColumnName => "organisation_id";

    public PackagingIssueType IssueType => PackagingIssueType.Error;

    public bool IsBrokenBy(PackagingFileRow row) =>
        row.OrganisationId is not { Length: Length } organisationId
        || !int.TryParse(organisationId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
}
