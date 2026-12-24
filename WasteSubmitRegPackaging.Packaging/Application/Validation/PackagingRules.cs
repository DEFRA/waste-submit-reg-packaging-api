using WasteSubmitRegPackaging.Packaging.Application.Validation.Rules;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation;

/// <summary>The business rules a packaging file is checked against, in the order they run.</summary>
internal static class PackagingRules
{
    public static readonly IReadOnlyList<IPackagingRowRule> RowRules =
    [
        new OrganisationIdRule(),
        new PackagingTypePackagingMaterialRule()
    ];
}
