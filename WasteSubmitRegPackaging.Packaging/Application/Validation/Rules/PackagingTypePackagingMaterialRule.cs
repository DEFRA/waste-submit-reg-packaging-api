using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation.Rules;

/// <summary>
/// A row of self-managed consumer waste (<c>packaging_type</c> <c>CW</c>) is unlikely to be paper or card, glass,
/// aluminium or steel (<c>packaging_material</c> <c>PC</c>, <c>GL</c>, <c>AL</c> or <c>ST</c>), so it warns.
///
/// This is EPR's <c>PackagingTypePackagingMaterialValidator</c>, with two differences:
///
/// The codes are matched whatever their case, so <c>cw</c> with <c>gl</c> warns. EPR's rule matches them exactly.
///
/// A <c>CW</c> row with no <c>packaging_material</c> doesn't warn. EPR's rule warns for it. That is left out for now.
/// </summary>
internal sealed class PackagingTypePackagingMaterialRule : IPackagingRowRule
{
    private const string SelfManagedConsumerWastePackagingType = "CW";

    private static readonly string[] s_unlikelyPackagingMaterialsForCW = ["PC", "GL", "AL", "ST"];

    public string Code => "63";

    public string ColumnName => "packaging_material";

    public PackagingIssueType IssueType => PackagingIssueType.Warning;

    public bool IsBrokenBy(PackagingFileRow row) =>
        string.Equals(row.PackagingType, SelfManagedConsumerWastePackagingType, StringComparison.OrdinalIgnoreCase)
        && row.PackagingMaterial is { } material
        && s_unlikelyPackagingMaterialsForCW.Contains(material, StringComparer.OrdinalIgnoreCase);
}
