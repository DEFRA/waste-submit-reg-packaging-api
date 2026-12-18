using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// Validates a stored packaging file. This is the seam for validation: the workflow only needs the result, which is
/// recorded on the file row and decides the next step. Called by <c>ValidatePackagingFile</c> and nothing else.
/// </summary>
internal interface IPackagingFileValidator
{
    Task<PackagingFileCheck> CheckAsync(StoredFile file, CancellationToken cancellationToken);
}
