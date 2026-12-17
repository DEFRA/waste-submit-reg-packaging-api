using WasteSubmitRegPackaging.Packaging.Domain;

namespace WasteSubmitRegPackaging.Packaging.Application;

/// <summary>Reads the files the CDP uploader stored.</summary>
internal interface IStoredFileReader
{
    /// <summary>Opens a file for reading, without loading it into memory. The caller disposes the stream.</summary>
    Task<Stream> OpenAsync(StoredFile file, CancellationToken cancellationToken);
}
