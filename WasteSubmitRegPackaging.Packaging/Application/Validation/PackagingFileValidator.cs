using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application.Validation;

/// <summary>Reads the stored file and checks it against the rules in <see cref="PackagingRules"/>.</summary>
internal sealed class PackagingFileValidator(IPackagingFileStore fileStore) : IPackagingFileValidator
{
    private static readonly PackagingRowsValidator s_rows = new(PackagingRules.RowRules);

    public async Task<PackagingFileCheck> CheckAsync(StoredFile file, CancellationToken cancellationToken)
    {
        await using var content = await fileStore.OpenReadAsync(file, cancellationToken);
        return await s_rows.CheckAsync(content, cancellationToken);
    }
}
