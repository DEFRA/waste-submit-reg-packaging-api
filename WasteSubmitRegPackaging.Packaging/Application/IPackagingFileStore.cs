using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>
/// Reads a stored packaging file. The CDP uploader puts the files in S3; this API only reads them: to validate a
/// file, to give a producer the file they uploaded, and to write its rows once it is submitted.
/// </summary>
internal interface IPackagingFileStore
{
    /// <summary>The file's content, for the caller to read and dispose.</summary>
    Task<Stream> OpenReadAsync(StoredFile file, CancellationToken cancellationToken);
}
