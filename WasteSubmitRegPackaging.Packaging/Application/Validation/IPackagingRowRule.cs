using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation;

/// <summary>
/// One business rule about one row of a packaging file. A rule looks only at the row it is given and holds no state,
/// so one instance is used for every file. To add one, write the class in <c>Rules/</c> and list it in
/// <see cref="PackagingRules"/>.
/// </summary>
internal interface IPackagingRowRule
{
    /// <summary>EPR's code for the rule (<c>ErrorCode</c> in epr-pom-func-producer-validation), for example <c>01</c>.</summary>
    string Code { get; }

    /// <summary>The column the rule is about, by its name in the file.</summary>
    string ColumnName { get; }

    /// <summary>Whether breaking the rule blocks the file or only warns.</summary>
    PackagingIssueType IssueType { get; }

    bool IsBrokenBy(PackagingFileRow row);
}
